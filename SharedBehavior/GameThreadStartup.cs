using System;
using System.Diagnostics;
using System.Threading;
using Candide.Scene;

namespace RomesteadPanel;

internal static class GameThreadStartup
{
    internal static void Install(string name, Action<GameSceneGame> attach, Action<string> log)
    {
        new Thread(() => AttachWhenReady(attach, log)) { IsBackground = true, Name = name }.Start();
    }

    static void AttachWhenReady(Action<GameSceneGame> attach, Action<string> log)
    {
        try
        {
            var controlType = Type.GetType("System.Windows.Forms.Control, System.Windows.Forms", throwOnError: true);
            var fromHandle = controlType.GetMethod("FromHandle", new[] { typeof(IntPtr) });
            var beginInvoke = controlType.GetMethod("BeginInvoke", new[] { typeof(Delegate) });
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromMinutes(2))
            {
                var game = GameSceneManager.GameSceneGame;
                if (game?.Window?.Handle is { } handle && handle != IntPtr.Zero &&
                    fromHandle.Invoke(null, new object[] { handle }) is { } window)
                {
                    beginInvoke.Invoke(window, new object[] { (Action)(() =>
                    {
                        try { attach(game); }
                        catch (Exception error) { log(error.GetBaseException().ToString()); }
                    }) });
                    return;
                }
                Thread.Sleep(75);
            }
            log("等待游戏窗口超时，组件未加载。");
        }
        catch (Exception error) { log(error.GetBaseException().ToString()); }
    }
}
