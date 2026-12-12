using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide.CandideUI;
using Candide.CandideUI.Components;
using Candide.CandideUI.Components.Buttons;
using Candide.CandideUI.Containers;
using Candide.CandideUI.Input;
using Candide.CandideUI.Windows;
using Candide.MainMenu;
using Candide.MainMenu.Ui;
using Candide.MainMenu.Ui.Steps;
using Candide.Multiplayer.Services;
using Candide.Save;
using CandideServer.Saving;

namespace RomesteadPanel;

internal sealed class AiCharacterCreation
{
    SelectCharacterWindow _selection;
    CreateCharacterWindow _editor;
    CandideGrid _characterList;
    CharacterListItem _firstListedCharacter;
    bool _creatingAi;

    internal void Update(CandideDesktop desktop)
    {
        if (MainMenuUi.Controller.State == MainMenuPanelState.CreatingCharacter)
        {
            if (_creatingAi && desktop?.ChildrenEnumerable.OfType<CreateCharacterWindow>().FirstOrDefault() is { } editor
                && editor != _editor)
            {
                _editor = editor;
                ConfigureEditor(editor);
            }
            return;
        }

        _editor = null;
        _creatingAi = false;
        var selection = desktop?.ChildrenEnumerable.OfType<SelectCharacterWindow>().FirstOrDefault();
        if (selection != _selection)
        {
            _selection = selection;
            _characterList = null;
            _firstListedCharacter = null;
            if (selection != null) ConfigureSelection(selection);
        }
        LabelAiCharacters();
    }

    internal void OpenFromPanel()
    {
        _creatingAi = true;
        MainMenuUi.Controller.StartJoinProcess(new JoinGameState(), [MainMenuPanelState.CreatingCharacter]);
    }

    void ConfigureSelection(SelectCharacterWindow window)
    {
        var panel = window.MainPanel;
        _characterList = panel.ChildrenEnumerable.OfType<CandideVerticalScrollViewer>().FirstOrDefault()?.Child as CandideGrid;
        var create = panel.ChildrenEnumerable.OfType<CandideLabelButton>().FirstOrDefault();
        var back = panel.ChildrenEnumerable.OfType<CandideIconLabelButton>().FirstOrDefault();
        if (create == null || back == null) return;

        var createAi = new CandideLabelButton(120)
        {
            Text = "创建 AI 角色",
            Padding = create.Padding,
            Margin = new CandideThickness(8, 0, 0, 0),
            OnClickedSoundEvent = create.OnClickedSoundEvent,
            OnClickAction = () =>
            {
                _creatingAi = true;
                MainMenuUi.Controller.InsertTemporaryState(MainMenuPanelState.CreatingCharacter);
            }
        };
        var actions = new CandideHorizontalStackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        panel.RemoveChild(create);
        panel.RemoveChild(back);
        create.GridRow = 0;
        actions.AddChild(create);
        actions.AddChild(createAi);
        panel.AddChild(actions);
        panel.AddChild(back);
    }

    void LabelAiCharacters()
    {
        if (_characterList == null) return;
        var entries = _characterList.ChildrenEnumerable.OfType<CharacterListItem>();
        var first = entries.FirstOrDefault();
        if (first == _firstListedCharacter) return;
        _firstListedCharacter = first;
        foreach (var entry in entries)
        {
            var name = Descendants(entry).OfType<CandideTextLabel>()
                .FirstOrDefault(label => label.TextStyle == CandideTextStyle.MainBold);
            if (name == null || GameSaveManager.CheckIsInvalidWorldName(name.Text)) continue;
            try
            {
                string path = CharacterSaveManager.GetCharacterSavePath(name.Text).Main;
                string marker = MarkerPath(path);
                if (File.Exists(marker) && Guid.TryParse(File.ReadAllText(marker), out var id) &&
                    CharacterSaveManager.TryLoadCharacter(name.Text)?.CharacterModel.EntityId == id)
                    name.Text += "  [AI 随从]";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                StartupHook.Log("读取 AI 随从标记失败：" + error.Message);
            }
        }
    }

    void ConfigureEditor(CreateCharacterWindow editor)
    {
        var controls = Descendants(editor.MainPanel).ToArray();
        var input = controls.OfType<CandideTextInputBox>().FirstOrDefault();
        var save = controls.OfType<CandideIconLabelButton>()
            .FirstOrDefault(button => button.OnClickAction?.Method.Name == "SaveNewCharacter");
        if (input == null || save?.OnClickAction is not { } saveOriginal)
        {
            var desktop = editor.Desktop;
            MainMenuUi.Controller.Back();
            if (desktop != null) CandideModalWindow.ShowErrorModal(desktop, "当前游戏版本无法打开 AI 角色创建。");
            return;
        }

        editor.StepsTitle = "创建 AI 角色";
        save.OnClickAction = () => SaveAi(editor.Desktop, input.Text, saveOriginal);
    }

    static void SaveAi(CandideDesktop desktop, string name, Action saveOriginal)
    {
        if (GameSaveManager.CheckIsInvalidWorldName(name))
        {
            CandideModalWindow.ShowErrorModal(desktop, "请输入有效的角色名称。");
            return;
        }

        string savedPath = null;
        try
        {
            var (main, backup, temp) = CharacterSaveManager.GetCharacterSavePath(name);
            if (File.Exists(main) || File.Exists(backup) || File.Exists(temp) || CompanionControls.HasRole(name))
            {
                CandideModalWindow.ShowErrorModal(desktop, "已有同名角色，请换一个名字。");
                return;
            }

            saveOriginal();
            if (MainMenuUi.Controller.State == MainMenuPanelState.CreatingCharacter) return;

            var character = CharacterSaveManager.TryLoadCharacter(name);
            if (character?.CharacterModel == null || !File.Exists(main))
                throw new IOException("新角色存档回读失败。");

            savedPath = main;
            CompanionControls.SelectCreatedRole(main);
            string marker = MarkerPath(main);
            string markerTemp = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(markerTemp, character.CharacterModel.EntityId.ToString("D"));
                File.Move(markerTemp, marker, overwrite: true);
            }
            finally { if (File.Exists(markerTemp)) File.Delete(markerTemp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupHook.Log("创建 AI 随从：" + error.Message);
            CandideModalWindow.ShowErrorModal(desktop, savedPath == null
                ? "保存 AI 角色失败，请检查存档目录后重试。"
                : "角色已保存并可作为随从使用，但未能写入 AI 标记。");
        }
    }

    static string MarkerPath(string savePath) => Path.ChangeExtension(savePath, ".ai-companion");

    static IEnumerable<CandideUiElement> Descendants(CandideUiElement parent)
    {
        var children = parent switch
        {
            CandideUiContainerMultipleItems multiple => multiple.ChildrenEnumerable,
            CandideUiContainerSingleItem { Child: { } child } => new[] { child },
            _ => Array.Empty<CandideUiElement>()
        };
        foreach (var child in children)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
