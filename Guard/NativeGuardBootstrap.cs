using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Candide;
using Candide.GameModels;
using Candide.MainMenu;
using Candide.MainMenu.Ui;
using Candide.Multiplayer.Services;
using Candide.Save;
using Candide.Scene;
using Candide.Steam;
using Candide.UserSettings;
using Candide.World;
using CandideServer.EventBus;
using CandideServer.MessageModels.Players;
using Microsoft.Xna.Framework;
using RomesteadGuard;
using RomesteadCompanion;
using FormsControl = System.Windows.Forms.Control;

// The .NET host looks for this type in the global namespace at process startup.
public static class StartupHook
{
    public static void Initialize()
    {
        var role = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_ROLE");
        if (string.IsNullOrWhiteSpace(role)) return;
        try
        {
            var charPath = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_CHARACTER");
            var stopPath = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_STOP");
            if (charPath == null || !Path.IsPathFullyQualified(charPath) || !File.Exists(charPath) ||
                !string.Equals(Path.GetFileName(charPath), role + ".char", StringComparison.OrdinalIgnoreCase) ||
                stopPath == null || !Path.IsPathFullyQualified(stopPath) ||
                !ushort.TryParse(Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_PORT"), out var port) || port == 0 ||
                !int.TryParse(Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_LEADER"), out var leader) || leader < 0 ||
                !int.TryParse(Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_PARENT"), out var parentId) || parentId <= 0)
                throw new InvalidDataException("随从启动参数或角色路径无效。");
            var controlPath = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_CONTROL");
            var gameValue = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_GAME");
            if ((controlPath != null && !Path.IsPathFullyQualified(controlPath)) ||
                (gameValue != null && !Guid.TryParse(gameValue, out _)))
                throw new InvalidDataException("随从控制参数无效。");
            Guid? expectedGame = gameValue == null ? null : Guid.Parse(gameValue);
            var path = Path.GetFullPath(charPath);
            GameUserSettings.Profile = CompanionProfile.Number(path);
            var config = new GuardSession(role, path, port, leader, stopPath, Process.GetProcessById(parentId),
                controlPath, expectedGame);
            config.SetActivity(CompanionActivity.Joining);
            GuardLog.Write($"启动原版随从 {role}，独立 profile {GameUserSettings.Profile}，房间 127.0.0.1:{port}。");
            var worker = new Thread(() => RegisterWhenReady(config)) { IsBackground = true, Name = "RomesteadGuard.Start" };
            worker.Start();
        }
        catch (Exception ex)
        {
            GuardLog.Write($"启动失败 {ex}");
            throw;
        }
    }

    static void RegisterWhenReady(GuardSession config)
    {
        try
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(120))
            {
                var game = GameSceneManager.GameSceneGame;
                if (game?.Window?.Handle is { } handle && handle != IntPtr.Zero &&
                    FormsControl.FromHandle(handle) is { IsDisposed: false, IsHandleCreated: true } window)
                {
                    window.BeginInvoke((Action)(() =>
                    {
                        if (config.ShouldStop) { game.Exit(); return; }
                        var component = new GuardComponent(game, config);
                        game.Components.Add(component);
                        GuardLog.Write("已在随从客户端主线程注册护卫组件。");
                    }));
                    return;
                }
                if (config.ShouldStop) { Environment.Exit(0); return; }
                Thread.Sleep(75);
            }
            throw new TimeoutException("未找到已启动的随从游戏窗口。");
        }
        catch (Exception ex)
        {
            GuardLog.Write($"随从启动终止 {ex}");
            Environment.Exit(1);
        }
    }
}

namespace RomesteadGuard
{
    public static class GuardLog
    {
        static readonly object Sync = new();
        static readonly string? LogPath = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_LOG");

        public static void Write(string message)
        {
            lock (Sync)
            {
                var line = $"[{DateTimeOffset.Now:O}] {message}";
                if (!string.IsNullOrWhiteSpace(LogPath))
                {
                    try { File.AppendAllText(LogPath, line + Environment.NewLine); return; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                Console.WriteLine(line);
            }
        }
    }

    sealed record GuardSession(string Role, string CharacterPath, int Port, int Leader, string StopPath,
        Process Parent, string? ControlPath, Guid? ExpectedGame)
    {
        CompanionActivity? _activity;
        public bool ShouldStop => File.Exists(StopPath) || Parent.HasExited;

        public CompanionBehavior ReadBehavior() => ControlPath == null
            ? CompanionBehavior.Combat | CompanionBehavior.Follow
            : CompanionControl.ReadBehavior(ControlPath) ?? CompanionBehavior.None;

        public void SetActivity(CompanionActivity activity)
        {
            if (ControlPath == null || activity == _activity) return;
            try { CompanionControl.PublishActivity(Path.ChangeExtension(ControlPath, ".status"), activity); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            _activity = activity;
            GuardLog.Write($"GUARD_ACTIVITY {activity}");
        }
    }

    sealed class GuardComponent : GameComponent
    {
        readonly GameSceneGame _game;
        readonly GuardSession _config;
        readonly CombatGuard _combat = new();
#if !ROMESTEAD_PUBLIC_MOD
        readonly RomesteadWeapons.LongSpear _longSpear = new();
#endif
        readonly NativeWorkService _work;
        readonly DungeonFollow _dungeonFollow = new();
        readonly CompanionBagService _bag = new();
        readonly Stopwatch _startupTime = Stopwatch.StartNew();
        NativeCombatInput? _input;
        Guid _gameId;
        bool _requestedJoin;
        bool _ready;
        bool _hasLeader;
        bool _hasLeaderEntity;
        EventBusManager? _networkEvents;
        long _leaderHeardAt;
        Guid _leaderWorld;
        bool _stopping;
        double _nextParentCheck;
        CompanionBehavior _behavior;

        public GuardComponent(GameSceneGame game, GuardSession config) : base(game)
        {
            _game = game;
            _config = config;
            _work = new NativeWorkService(config.StopPath);
            game.Exiting += OnExiting;
        }

        public override void Update(GameTime time)
        {
            if (_stopping) return;
            try
            {
#if !ROMESTEAD_PUBLIC_MOD
                _longSpear.Update(_game, GuardLog.Write);
#endif
                if (time.TotalGameTime.TotalSeconds >= _nextParentCheck)
                {
                    _nextParentCheck = time.TotalGameTime.TotalSeconds + 0.25;
                    if (_config.ShouldStop) { End("收到停止信号。"); return; }
                    var selected = _config.ReadBehavior();
                    if (_behavior != selected) GuardLog.Write($"GUARD_BEHAVIOR {(int)selected}");
                    _behavior = selected;
                }
                if (!_ready && _startupTime.Elapsed > TimeSpan.FromMinutes(2))
                    throw new TimeoutException($"等待原版游戏进入房间超时，连接状态 {ConnectService.State.Step}。");
                if (!_requestedJoin)
                {
                    if (GameSceneManager.HasLoadedContent && _game.CurrentScene is MainMenu &&
                        MainMenuUi.Controller.State == MainMenuPanelState.Default)
                        Join();
                    return;
                }
                var connection = ConnectService.State;
                if (connection.Step is ConnectionStep.LoginFailed or ConnectionStep.ConnectionError or ConnectionStep.Disconnected)
                    throw new InvalidOperationException($"{connection.Step} {connection.ErrorMessage}");
                if (connection.Step != ConnectionStep.Playing || _game.CurrentScene is not CandideEngine)
                {
                    if (_ready) End("已离开随从所在房间。");
                    return;
                }
                var self = GameState.LocalPlayer.Character;
                if (self?.Character == null || GameState.GameDescription == null) return;
                if (!connection.ConnectedToLocalhost || connection.IsClientHosting || connection.Port != _config.Port ||
                    connection.Address != "127.0.0.1" || !string.Equals(self.Character.Name, _config.Role, StringComparison.Ordinal) ||
                    GameState.LocalPlayerId == _config.Leader)
                    throw new InvalidOperationException("房间、随从身份或队友绑定校验失败。");
                if (!_ready)
                {
                    _gameId = GameState.GameDescription.GameId;
                    if (_config.ExpectedGame is { } expected && expected != _gameId)
                        throw new InvalidOperationException("随从加入的世界与面板绑定不一致。");
                    _input = new NativeCombatInput();
                    _input.Install();
                    _networkEvents = Globals.Game.NetworkEventBusManager;
                    _networkEvents.SubscribeUnsubscribable<PlayerUpdatesMessage>("player-updates", HeardPlayers);
                    _ready = true;
                    GuardLog.Write($"GUARD_READY role={_config.Role} player={GameState.LocalPlayerId} leader={_config.Leader} game={_gameId}");
                }
                if (GameState.GameDescription.GameId != _gameId) throw new InvalidOperationException("房间实例已变更。");
                var input = _input ?? throw new InvalidOperationException("随从输入设备已释放。");
                _work.Poll(input);

                GameState.PlayerCharacters.TryGetValue(_config.Leader, out var leader);
                if (WorldTransitionHandler.Transitioning || GameState.CurrentWorld == null ||
                    WorldHandler.Mode == WorldHandler.WorldMode.Interior && !InteriorWorldHandler.IsFullyLoaded())
                {
                    _work.LoseContext(input);
                    _combat.Suspend(input);
                    _bag.Clear();
                    _dungeonFollow.Reset();
                    _hasLeader = false;
                    _config.SetActivity(CompanionActivity.WaitingForLeader);
                    return;
                }
                _bag.Tick(_gameId, _config.Leader);
                if (leader != null && !leader.IsLocalPlayer && !leader.Dead && !self.Dead &&
                    self.Entity is { Removed: false } actor && actor.WorldId == GameState.CurrentWorld.Id &&
                    leader.Character.WorldId != actor.WorldId &&
                    (_behavior & (CompanionBehavior.Follow | CompanionBehavior.Combat | CompanionBehavior.CloseFollow)) != 0)
                {
                    _work.LoseContext(input);
                    _combat.Suspend(input);
                    GuardPortals.AllowCrossing();
                    bool advancing = _dungeonFollow.Tick(actor, leader.Character.WorldId, leader.LastKnownWorldId, input);
                    _config.SetActivity(advancing ? CompanionActivity.ChangingArea : CompanionActivity.WaitingForLeader);
                    _hasLeader = false;
                    return;
                }
                _dungeonFollow.Reset();
                var leaderEntity = leader?.Entity;
                bool visible = leaderEntity is { Removed: false };
                // A replicated entity remains valid when the host stands still and has no new position packet.
                bool freshPosition = _leaderHeardAt != 0 && Stopwatch.GetElapsedTime(_leaderHeardAt).TotalSeconds <= 3 &&
                    _leaderWorld == GameState.CurrentWorld.Id;
                if (leader == null || leader.IsLocalPlayer || leader.Dead || self.Dead ||
                    self.Entity is not { Removed: false } || leader.Character.WorldId != GameState.CurrentWorld.Id ||
                    (visible ? leaderEntity!.Health <= 0 : !freshPosition || leader.CurrentHealth <= 0 ||
                        !float.IsFinite(leader.Character.Position.X) || !float.IsFinite(leader.Character.Position.Y)))
                {
                    _work.LoseContext(input);
                    _combat.Suspend(input);
                    _config.SetActivity(CompanionActivity.WaitingForLeader);
                    if (_hasLeader) GuardLog.Write("指定队友的位置已过期、区域已改变或角色已倒下，暂停随从行为。");
                    _hasLeader = false;
                    return;
                }
                if (!_hasLeader || visible != _hasLeaderEntity)
                    GuardLog.Write($"GUARD_LEADER player={_config.Leader} visible={visible}");
                _hasLeader = true;
                _hasLeaderEntity = visible;
                if (_behavior != CompanionBehavior.None && GuardPortals.StayInWorld(self.Entity!) is { } outward)
                {
                    _work.LoseContext(input);
                    _combat.Suspend(input);
                    input.Set(outward, outward, false, false);
                    _config.SetActivity(outward == Vector2.Zero ? CompanionActivity.Holding : CompanionActivity.Following);
                    return;
                }
                if (_work.Pending && visible)
                {
                    if ((_behavior & CompanionBehavior.Combat) != 0 && CombatGuard.WorkThreat(self.Entity!, leaderEntity!))
                        _work.Fail(input, "附近出现敌人，随从已结束作业并恢复护卫。");
                    else if (_work.Tick(self.Entity!, leaderEntity!, input, _combat))
                    {
                        _config.SetActivity(_work.Activity);
                        return;
                    }
                }
                else if (!visible) _work.LoseContext(input);
                _config.SetActivity(_combat.Tick(input, _config.Leader, _behavior,
                    (float)time.ElapsedGameTime.TotalSeconds));
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                End($"随从停止 {ex}", CompanionActivity.Failed);
            }
        }

        void HeardPlayers(PlayerUpdatesMessage update)
        {
            if (update.Messages == null || !GameState.PlayerCharacters.TryGetValue(_config.Leader, out var leader)) return;
            foreach (var sample in update.Messages)
            {
                if (sample?.PlayerId != _config.Leader) continue;
                _leaderWorld = leader.Character.WorldId;
                _leaderHeardAt = Stopwatch.GetTimestamp();
                break;
            }
        }

        void Join()
        {
            _requestedJoin = true;
            GameUserSettings.TutorialUserSettings.ShowTutorial = false;
            var save = CharacterSaveManager.GetCharacterSavePath(_config.Role).Main;
            // A native-client session continues its own character save on subsequent runs.
            if (!File.Exists(save)) File.Copy(_config.CharacterPath, save, overwrite: false);
            var character = CharacterSaveManager.TryLoadCharacter(_config.Role) ??
                throw new InvalidDataException("原版游戏无法读取随从角色。");
            if (character.Broken || character.CharacterModel.Name != _config.Role)
                throw new InvalidDataException("随从角色档名称与绑定的角色不一致。");
            // Use the same address selection and character confirmation as the LAN join menu.
            SteamIntegration.JoinGame($"i127.0.0.1:{_config.Port}");
            var menu = MainMenuUi.Controller;
            if (menu.State != MainMenuPanelState.SelectingCharacter)
                throw new InvalidOperationException($"原版未进入角色选择页 {menu.State}。");
            menu.JoinGameState.SelectedCharacter = character;
            GuardLog.Write($"以原版角色 {_config.Role} 进入 127.0.0.1:{_config.Port}。");
            menu.Next();
        }

        void End(string reason, CompanionActivity activity = CompanionActivity.Stopping)
        {
            _stopping = true;
            GuardLog.Write(reason);
            _config.SetActivity(activity);
            try { ReleaseInput(); }
            finally
            {
                if (_ready && ConnectService.State.Step == ConnectionStep.Playing)
                    ConnectService.Disconnect(PostGameBehaviour.SaveAndExit);
                else
                    _game.Exit();
            }
        }

        void ReleaseInput()
        {
            _bag.Clear();
            _networkEvents?.Unsubscribe<PlayerUpdatesMessage>("player-updates", HeardPlayers);
            _networkEvents = null;
            var input = _input;
            _input = null;
            if (input == null) return;
            _work.Fail(input, "随从已离开房间。");
            try { input.Clear(); }
            finally { input.Dispose(); }
        }

        void OnExiting(object? sender, EventArgs args) => ReleaseInput();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _game.Exiting -= OnExiting;
                ReleaseInput();
                _config.Parent.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
