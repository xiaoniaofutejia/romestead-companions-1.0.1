using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide.GameModels;
using Candide.Multiplayer.Services;
using Candide.Save;
using RomesteadCompanion;

namespace RomesteadPanel;

internal sealed record CompanionRoom(Guid Game, int Port, int Leader, string Character);

internal static class CompanionControls
{
    static GuardProcess _session;
    static CompanionBehavior _selected;
    static CompanionActivity _activity;
    static string _roleFile;
    static string _notice = "";
    static string _lastLog;
    static Guid _gameId;
    static int _leader;
    static int _port;
    static bool _stopping;
    static long _nextPoll;

    internal static bool CanSelectRole(bool pregame) =>
        _session == null && !PanelTasks.Busy && (pregame || TryGetRoom(out _, out _, out _, out _));

    internal static string[] AvailableRoles(bool pregame)
    {
        TryGetRoom(out _, out _, out _, out string hostRole);
        return RoleFiles(pregame ? null : hostRole);
    }

    internal static void SelectRole(bool pregame, string file)
    {
        if (CanSelectRole(pregame) && File.Exists(file)) _roleFile = file;
    }

    internal static bool CanChangeBehavior => !_stopping && !PanelTasks.Busy && TryGetBinding(out _);

    internal static void ToggleBehavior(CompanionBehavior behavior)
    {
        if (!CanChangeBehavior || !TryGetBinding(out var room)) return;
        var desired = _selected ^ behavior;
        if (desired != _selected) Apply(desired, room.Game, room.Port, room.Leader);
    }

    internal static string DescribeActivity()
    {
        if (PanelTasks.Busy) return "任务正在使用随从角色。";
        if (_session == null) return "随从待命";
        bool automaticFollow = _selected.HasFlag(CompanionBehavior.Combat) &&
            (_selected & (CompanionBehavior.Follow | CompanionBehavior.CloseFollow)) == 0;
        return ActivityText(_activity) + (automaticFollow ? " · 战斗已启用跟随" : "");
    }

    static bool Apply(CompanionBehavior desired, Guid room, int port, int leader)
    {
        try
        {
            if (_session == null)
            {
                string gameDir = AppContext.BaseDirectory;
                string role = Path.GetFileNameWithoutExtension(_roleFile);
                string bundledGuard = Path.Combine(gameDir, "RomesteadAI", "RomesteadGuard.dll");
                string guard = File.Exists(bundledGuard) ? bundledGuard : Path.Combine(gameDir, "RomesteadGuard.dll");
                _session = GuardProcess.Start(gameDir, guard,
                    _roleFile, role, port, leader, room, desired);
                _lastLog = _session.LogPath;
                _gameId = room;
                _leader = leader;
                _port = port;
                _activity = CompanionActivity.Joining;
                StartupHook.Log("随从进程已启动，日志 " + _lastLog);
            }
            else if (desired == CompanionBehavior.None)
            {
                Stop();
            }
            else
            {
                _session.SetBehavior(desired);
            }
            _notice = "";
            _selected = desired;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            _notice = "随从设置未应用。 " + error.Message;
            StartupHook.Log(error.ToString());
            return false;
        }
    }

    public static void Tick()
    {
        long now = Environment.TickCount64;
        if (_session == null || now < _nextPoll) return;
        _nextPoll = now + 250;
        try
        {
            if (!_session.Active)
            {
                if (!_stopping) _notice = "随从已退出。";
                CompanionWorkPanel.SessionEnded(_session, _stopping);
                _session.Dispose();
                _session = null;
                _stopping = false;
                _selected = CompanionBehavior.None;
                return;
            }
            if (_stopping) return;

            if (!TryGetRoom(out var room, out var port, out var leader, out _) ||
                room != _gameId || port != _port || leader != _leader)
            {
                Stop();
                return;
            }
            if (CompanionControl.ReadActivity(_session.StatusPath) is { } activity) _activity = activity;
            CompanionWorkPanel.Tick(_session);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (_notice.Length == 0) StartupHook.Log(error.ToString());
            _notice = "读取随从状态失败。 " + error.Message;
        }
    }

    public static void Stop()
    {
        if (_session == null || _stopping) return;
        _session.RequestStop();
        _stopping = true;
        _activity = CompanionActivity.Stopping;
        _selected = CompanionBehavior.None;
    }

    static bool TryGetRoom(out Guid room, out int port, out int leader, out string hostRole)
    {
        var connection = ConnectService.State;
        room = GameState.GameDescription?.GameId ?? Guid.Empty;
        port = connection.Port;
        leader = GameState.LocalPlayerId;
        hostRole = GameState.LocalPlayer?.Character?.Character?.Name;
        return connection.Step == ConnectionStep.Playing && connection.IsClientHosting &&
            connection.Config is { Offline: false } config && config.NetworkLib.UsingLiteNetLib &&
            room != Guid.Empty && port is > 0 and <= 65535 && leader >= 0 && !string.IsNullOrEmpty(hostRole);
    }

    public static bool HasGuard => _session != null;
    internal static string CharacterName => Path.GetFileNameWithoutExtension(_roleFile);

    internal static bool HasRole(string name) => RoleFiles(null).Any(file =>
        string.Equals(Path.GetFileNameWithoutExtension(file), name, StringComparison.OrdinalIgnoreCase));

    internal static void SelectCreatedRole(string file) => _roleFile = file;
    internal static CompanionActivity Activity => _activity;
    internal static CompanionBehavior Behavior => _selected;
    internal static string Notice => _notice;

    internal static string GetWorkSession(CompanionRoom room, out GuardProcess guard)
    {
        guard = null;
        if (!Matches(room)) return "请在自己主持的 IP / LAN 世界内选择随从。";
        if (_stopping || PanelTasks.Busy) return "随从正在切换任务，请稍后再试。";
        if (_session == null)
        {
            if (IsRoleOnline(CharacterName)) return "这个角色已经在线，无法启动同名随从。";
            if (!Apply(CompanionBehavior.Follow, room.Game, room.Port, room.Leader)) return _notice;
        }
        if (!_session.Active || _gameId != room.Game || _leader != room.Leader || _port != room.Port)
            return "随从正在离开上一场会话，请稍后再试。";
        guard = _session;
        return null;
    }

    internal static bool TryBindChat(string message, out CompanionRoom room, out string name,
        out string instruction, out string error)
    {
        room = null;
        instruction = null;
        error = null;
        name = CharacterName;
        bool host = TryGetRoom(out var game, out var port, out var leader, out var hostRole);
        bool selected = !string.IsNullOrEmpty(name) && CompanionChat.TryAddress(message, name, out instruction);
        if (!selected)
        {
            if (!host || HasGuard || PanelTasks.Busy) return false;
            string match = RoleFiles(hostRole).OrderByDescending(file => Path.GetFileNameWithoutExtension(file).Length)
                .FirstOrDefault(file => CompanionChat.TryAddress(message, Path.GetFileNameWithoutExtension(file), out _));
            if (match == null) return false;

            name = Path.GetFileNameWithoutExtension(match);
            CompanionChat.TryAddress(message, name, out instruction);
            if (IsRoleOnline(name))
            {
                error = "这个角色已经在线，无法启动同名随从。";
                return true;
            }
            _roleFile = match;
        }
        if (!host || !File.Exists(_roleFile) || string.Equals(hostRole, name, StringComparison.OrdinalIgnoreCase))
            error = "请在自己主持的 IP / LAN 世界里使用可用的随从角色。";
        else if (!HasGuard && !PanelTasks.Busy && IsRoleOnline(name))
            error = "这个角色已经在线，无法启动同名随从。";
        else room = new(game, port, leader, _roleFile);
        return true;
    }

    static bool IsRoleOnline(string name) => GameState.PlayerCharacters.Values.Any(player =>
        player.Controller != null && string.Equals(player.Character.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static string SetBehaviorFromChat(CompanionRoom room, CompanionBehavior behavior, bool enabled)
    {
        if (!Matches(room)) return "当前房间或随从已变更。";
        if (PanelTasks.Busy || _stopping) return "随从正在切换任务，请稍后再试。";
        var desired = behavior == CompanionBehavior.None
            ? CompanionBehavior.None
            : enabled ? _selected | behavior : _selected & ~behavior;
        return desired == _selected || Apply(desired, room.Game, room.Port, room.Leader) ? null : _notice;
    }

    public static bool TryGetBinding(out CompanionRoom binding)
    {
        binding = null;
        if (!TryGetRoom(out var room, out var port, out var leader, out var hostRole) ||
            _roleFile == null || !File.Exists(_roleFile) ||
            string.Equals(Path.GetFileNameWithoutExtension(_roleFile), hostRole, StringComparison.OrdinalIgnoreCase))
            return false;
        binding = new(room, port, leader, _roleFile);
        return true;
    }

    public static bool Matches(CompanionRoom room) =>
        TryGetBinding(out var current) && current == room;

    public static CompanionBehavior PauseForTask()
    {
        var restore = _selected;
        Stop();
        return restore;
    }

    public static void ResumeAfterTask(CompanionRoom room, CompanionBehavior behavior)
    {
        if (_session == null && Matches(room))
            Apply(behavior, room.Game, room.Port, room.Leader);
    }

    static string[] RoleFiles(string hostRole)
    {
        string configured = Environment.GetEnvironmentVariable("ROMESTEAD_BOT_SAVE_ROOT");
        string native = Path.GetDirectoryName(CharacterSaveManager.GetCharacterSavePath("companion").Main);
        var folders = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) folders.Add(Path.Combine(configured, "characters"));
        folders.Add(native);
        return folders.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.char"))
            .Where(file => !string.Equals(Path.GetFileNameWithoutExtension(file), hostRole, StringComparison.OrdinalIgnoreCase))
            .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(Path.GetFileNameWithoutExtension, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    static string ActivityText(CompanionActivity activity) => activity switch
    {
        CompanionActivity.Joining => "随从正在入房",
        CompanionActivity.WaitingForLeader => "等待队友进入同一区域或复活",
        CompanionActivity.Holding => "随从待命",
        CompanionActivity.ChangingArea => "随从正在前往副本出入口",
        CompanionActivity.Following => "随从正在跟随",
        CompanionActivity.Fighting => "随从正在交战",
        CompanionActivity.Dodging => "随从正在闪避",
        CompanionActivity.PickingUp => "随从正在靠近白名单掉落物",
        CompanionActivity.Gathering => "随从正在采集",
        CompanionActivity.Building => "随从正在建造",
        CompanionActivity.NeedMeleeWeapon => "当前武器无法用于近战",
        CompanionActivity.Stopping => "随从正在退出",
        CompanionActivity.Failed => "随从运行失败",
        _ => "随从状态未知"
    };
}

