using System;
using System.Linq;
using Candide.CandideUI.Containers;
using Candide.MainMenu;
using Candide.MainMenu.Ui;
using Candide.Scene;
using MainMenuScene = Candide.MainMenu.MainMenu;

namespace RomesteadPanel;

internal sealed class MainMenuAiEntry
{
    readonly AiCharacterCreation _characterCreation = new();
    MainMenuWindow _window;
    bool _createRoleRequested;
    bool _returnToPanel;

    internal bool IsOpen { get; private set; }

    internal void Update(GameScene scene)
    {
        var desktop = (scene as MainMenuScene)?.Desktop;
        _characterCreation.Update(desktop);
        var window = MainMenuUi.Controller.State == MainMenuPanelState.Default
            ? desktop?.ChildrenEnumerable.OfType<MainMenuWindow>().FirstOrDefault()
            : null;
        if (!ReferenceEquals(window, _window))
        {
            Close();
            _window = window;
            if (window?.Child is CandideVerticalStackPanel buttons)
            {
                var entry = MainMenuWindow.CreateMenuButton("AI 随从", null, onClick: Open);
                buttons.AddChild(entry, putFirst: true);
            }
        }

        if (_returnToPanel && window != null)
        {
            _returnToPanel = false;
            Open();
        }

        if (_createRoleRequested)
        {
            _createRoleRequested = false;
            if (IsOpen)
            {
                Close();
                _returnToPanel = true;
                _characterCreation.OpenFromPanel();
                return;
            }
        }

    }

    void Open()
    {
        if (_window is not { Visible: true, Desktop: not null }) return;
        _window.Visible = false;
        IsOpen = true;
        Panel.OpenMenu(_window.Desktop, () => _createRoleRequested = true, RestoreMenu);
    }

    internal void Close()
    {
        if (!IsOpen) return;
        Panel.Close();
        RestoreMenu();
    }

    void RestoreMenu()
    {
        IsOpen = false;
        if (_window?.Desktop != null) _window.Visible = true;
    }
}
