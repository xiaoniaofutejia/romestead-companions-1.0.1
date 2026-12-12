using System;
using System.Linq;
using Candide;
using Candide.CandideUI;
using Candide.CandideUI.Components.Buttons;
using Candide.CandideUI.Containers;
using Candide.CandideUI.PauseMenuUi;
using Candide.CandideUI.UiInput;
using Candide.CandideUI.Windows;
using Candide.Input;
using Candide.PlayerMode;
using Candide.Scene;
using Microsoft.Xna.Framework.Input;

namespace RomesteadPanel;

public static class Panel
{
    const string InputBlocker = "RomesteadAI.Panel";
    static NativeAiWindow _window;
    static CandideLabelButton _pauseEntry;
    static KeyboardState _previousKeys;
    static bool _openFromPause;

    internal static bool IsOpen => _window != null;

    internal static void OpenMenu(CandideDesktop desktop, Action createRole, Action onClose) =>
        Show(desktop, createRole, onClose);

    internal static void Open(CandideEngine engine)
    {
        if (engine?.ModeManager is StandardModeManager mode && mode.CandideDesktop is { } desktop)
            Show(desktop, null, null);
    }

    static void Show(CandideDesktop desktop, Action createRole, Action onClose)
    {
        if (IsOpen) return;
        try
        {
            var window = new NativeAiWindow(createRole);
            _window = window;
            window.Closed += (_, _) =>
            {
                if (_window != window) return;
                _window = null;
                PlayerControllerKeyBinds.InputBlockers.Remove(InputBlocker);
                onClose?.Invoke();
            };
            if (createRole == null) PlayerControllerKeyBinds.InputBlockers.Add(InputBlocker);
            window.Show(desktop);
            window.Refresh();
        }
        catch (Exception error)
        {
            Close();
            onClose?.Invoke();
            StartupHook.Log("AI 随从窗口打开失败：" + error.GetBaseException());
            CandideModalWindow.ShowErrorModal(desktop, "无法打开 AI 随从窗口。");
        }
    }

    internal static void Close()
    {
        if (_window is not { } window) return;
        window.Close();
        if (_window == window)
        {
            _window = null;
            PlayerControllerKeyBinds.InputBlockers.Remove(InputBlocker);
        }
    }

    internal static void Update(CandideEngine engine)
    {
        var keyboard = Keyboard.GetState();
        bool escape = keyboard.IsKeyDown(Keys.Escape) && !_previousKeys.IsKeyDown(Keys.Escape);
        bool toggle = keyboard.IsKeyDown(Keys.E) && !_previousKeys.IsKeyDown(Keys.E) &&
            (keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl));
        _previousKeys = keyboard;

        if (_window is { } current)
        {
            if ((current.InWorld && current.Desktop != (engine?.ModeManager as StandardModeManager)?.CandideDesktop) ||
                (Globals.IsGameFocused && (escape || current.InWorld && toggle) && !current.PickerOpen))
                Close();
            else current.Refresh();
            toggle = false;
        }

        if (engine?.ModeManager is PauseModeManager pauseMode)
        {
            if (pauseMode.CandideDesktop.ChildrenEnumerable.OfType<PauseMenuWindow>().FirstOrDefault() is { } pause)
                AttachPauseEntry(pause);
            return;
        }
        var desktop = (engine?.ModeManager as StandardModeManager)?.CandideDesktop;
        if (desktop == null)
        {
            _openFromPause = false;
            _pauseEntry = null;
            return;
        }
        if (_openFromPause)
        {
            _openFromPause = false;
            Open(engine);
        }
        if (!IsOpen && Globals.IsGameFocused && toggle && engine.WorldCanSeeInput &&
            engine.Terminal?.Active != true && !UiInputSystem.IsInputFocusingTextField &&
            !PlayerControllerKeyBinds.StopReadingInput && !CompanionBagWindow.Open &&
            !PlayerUi.AnyNonOverlayOpen(desktop, skipTopBar: true, skipInventory: false))
            Open(engine);
    }

    static void AttachPauseEntry(PauseMenuWindow pause)
    {
        if (pause.Child is not CandidePanel frame ||
            frame.ChildrenEnumerable.OfType<CandidePanel>().SelectMany(panel => panel.ChildrenEnumerable)
                .OfType<CandideGrid>().SelectMany(grid => grid.ChildrenEnumerable)
                .OfType<CandideListView>().FirstOrDefault() is not { Child: CandideGrid list } choices ||
            _pauseEntry?.Parent == list) return;
        _pauseEntry = new CandideLabelButton(93)
        {
            Text = "AI 随从",
            Width = 105,
            Height = 24,
            Margin = new CandideThickness(1, 3),
            OnClickAction = () =>
            {
                _openFromPause = true;
                pause.Close();
            }
        };
        foreach (var existing in list.ChildrenEnumerable) existing.GridRow++;
        choices.AddNonItem(_pauseEntry);
        _pauseEntry.GridRow = 0;
    }
}
