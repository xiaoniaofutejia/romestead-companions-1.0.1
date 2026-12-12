using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using Candide;
using Candide.GameModels;
using Candide.Multiplayer.Services;
using Candide.Scene;
using Microsoft.Xna.Framework;

[assembly: SupportedOSPlatform("windows7.0")]

public static class StartupHook
{
    static int _started;
    static Guid _openRequestedForRoom;

    internal static Guid HostedGameId
    {
        get
        {
            var connection = ConnectService.State;
            return connection.Step == ConnectionStep.Playing && connection.IsClientHosting &&
                connection.Config is { Offline: false } &&
                GameSceneManager.GameSceneGame?.CurrentScene is CandideEngine
                ? GameState.GameDescription?.GameId ?? Guid.Empty
                : Guid.Empty;
        }
    }

    internal static void RequestOpen(Guid room)
    {
        _openRequestedForRoom = room;
        Initialize();
    }

    public static void Initialize()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        Log("StartupHook.Initialize 进入");
        RomesteadPanel.GameThreadStartup.Install("RomesteadPanel.Installer",
            game => game.Components.Add(new PanelUpdate(game)), Log);
    }

    sealed class PanelUpdate : DrawableGameComponent
    {
        readonly RomesteadPanel.MainMenuAiEntry _menu = new();
#if !ROMESTEAD_PUBLIC_MOD
        readonly RomesteadPanel.HorseMount _horse = new(
            externalPanelOpen: () => RomesteadPanel.CompanionBagWindow.Open || RomesteadPanel.Panel.IsOpen);
        readonly RomesteadWeapons.LongSpear _longSpear = new();
        readonly RomesteadPanel.HorseStaminaHud _horseHud;
#endif
        Guid _hostedRoom;

        public PanelUpdate(Game game) : base(game)
        {
#if !ROMESTEAD_PUBLIC_MOD
            _horseHud = new RomesteadPanel.HorseStaminaHud(_horse);
            RomesteadPanel.SelfShot.Init();
#endif
            game.Exiting += OnExiting;
        }

        public override void Update(GameTime time)
        {
            if (!GameSceneManager.HasLoadedContent) return;
            CandideEngine engine = null;
            if (Game is GameSceneGame game)
            {
#if !ROMESTEAD_PUBLIC_MOD
                _longSpear.Update(game, Log);
#endif
                _menu.Update(game.CurrentScene);
                engine = game.CurrentScene as CandideEngine;
#if !ROMESTEAD_PUBLIC_MOD
                _horse.Tick(time, engine);
#endif
            }
            UpdateHostedRoom();
            bool hosting = _hostedRoom != Guid.Empty;

            RomesteadPanel.CompanionControls.Tick();
            RomesteadPanel.PanelTasks.Tick();
            RomesteadPanel.Panel.Update(engine);
            if (hosting)
            {
                if (_openRequestedForRoom == _hostedRoom)
                {
                    _openRequestedForRoom = Guid.Empty;
                    RomesteadPanel.Panel.Open(engine);
                }
                RomesteadPanel.CompanionChat.Tick();
                RomesteadPanel.CompanionBagWindow.Tick();
            }

        }

        void UpdateHostedRoom()
        {
            var room = HostedGameId;
            if (room == _hostedRoom) return;

            if (_hostedRoom != Guid.Empty)
            {
                RomesteadPanel.CompanionChat.Unsubscribe();
                RomesteadPanel.CompanionBagWindow.Reset();
                RomesteadPanel.Panel.Close();
            }
            if (_openRequestedForRoom != room)
                _openRequestedForRoom = Guid.Empty;
            _hostedRoom = room;
            if (room != Guid.Empty) RomesteadPanel.CompanionChat.Subscribe();
        }

#if !ROMESTEAD_PUBLIC_MOD
        public override void Draw(GameTime time)
        {
            if (Game is not GameSceneGame game) return;
            if (game.CurrentScene is CandideEngine mountedScene) _horseHud.Register(mountedScene);
            if (RomesteadPanel.Panel.IsOpen) RomesteadPanel.SelfShot.Tick(game);
        }
#endif

        void OnExiting(object sender, EventArgs args)
        {
            try
            {
#if !ROMESTEAD_PUBLIC_MOD
                _horse.Dispose();
#endif
                _menu.Close();
                RomesteadPanel.Panel.Close();
                RomesteadPanel.CompanionBagWindow.Reset();
                RomesteadPanel.PanelTasks.Stop(restoreGuard: false);
                RomesteadPanel.CompanionControls.Stop();
            }
            catch (Exception error) { Log(error.ToString()); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Game.Exiting -= OnExiting;
#if !ROMESTEAD_PUBLIC_MOD
                _horse.Dispose();
#endif
                _menu.Close();
                RomesteadPanel.Panel.Close();
                RomesteadPanel.NativeAiWindow.ReleaseArt();
                if (_hostedRoom != Guid.Empty) RomesteadPanel.CompanionChat.Unsubscribe();
            }
            base.Dispose(disposing);
        }
    }

    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "panel.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

