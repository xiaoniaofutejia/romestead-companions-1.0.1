using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide;
using Candide.CandideUI;
using Candide.CandideUI.Components;
using Candide.CandideUI.Components.Buttons;
using Candide.CandideUI.Containers;
using Candide.CandideUI.Input;
using Candide.CandideUI.UiInput;
using Candide.CandideUI.Windows;
using Candide.Graphics.Fonts;
using Candide.Scene;
using CandideCreator.Shared;
using CandideCreator.Shared.Graphics;
using FontStashSharp.RichText;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RomesteadCompanion;

namespace RomesteadPanel;

internal sealed partial class NativeAiWindow : CandideWindow
{
    const int W = 546;
    const int H = 418;
    static readonly Color Gold = new(247, 209, 136);
    static readonly Color Cream = new(246, 234, 211);
    static readonly Color Muted = new(214, 188, 160);
    static readonly Color WellColor = new(37, 22, 25, 215);
    static SpriteSheet _badge;

    enum Page { Companion, Pickup, Work, Tasks }
    static readonly string[] Tabs = ["随从", "拾取名单", "采集与建造", "任务"];
    readonly CandidePanel _content = new() { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    readonly List<(CandideUiElement Element, int X, int Y, int? Width, int? Height)> _placements = [];
    readonly List<CandideUiElement>[] _pages = Tabs.Select(_ => new List<CandideUiElement>()).ToArray();
    readonly CandideLabelButton[] _tabs = new CandideLabelButton[Tabs.Length];
    readonly List<(CandideLabelButton Button, CompanionBehavior Behavior, string Name)> _behaviors = [];
    readonly TranslationCenteredTextLayout _heading, _summary, _notice;
    readonly CandideLabelButton _roles;
    readonly Action _createRole;
    CandideModalWindow _picker;
    List<CandideUiElement> _buildingPage;
    Page _page;
    Point _lastSize;
    float _scale;

    internal bool InWorld => _createRole == null;
    internal bool PickerOpen => _picker?.Desktop != null;

    internal NativeAiWindow(Action createRole)
    {
        _createRole = createRole;
        Width = W;
        Height = H;
        MaxHeight = null;
        Padding = new CandideThickness(0);
        SetChild(_content);

        var plaque = Content.SpriteSheet("media/interface/new_ui_parts/inventory_title_bar");
        Put(new CandideImage { SpriteSheet = plaque }, (W - plaque.SpriteWidth) / 2, 4);
        Label("AI 随从", (W - 145) / 2, 4, 145, 20, Gold, center: true, title: true);
        int grip = plaque.SpriteWidth - 12;
        Put(new CandideWindowAnchorDrag(this, new Rectangle(0, 0, grip, 14)) { Width = grip, Height = 14 }, (W - grip) / 2, 7);
        Put(new CandideIconButton("ui:no", IconFlag.Small) { Width = 21, Height = 20, OnClickAction = Close }, W - 34, 7);
        for (int i = 0; i < Tabs.Length; i++)
        {
            var page = (Page)i;
            _tabs[i] = Button(Tabs[i], () => ShowPage(page), 19 + 128 * i, 35, 122);
        }

        Put(new CandidePanel { Width = W - 38, Height = 64, Background = WellColor }, 19, 70);
        var badge = GetBadge();
        Put(new CandideImage { SpriteSheet = badge, Scale = new Vector2(54f / badge.SpriteWidth) }, 30, 75);
        _heading = Label("", 96, 77, 410, 23, Gold, title: true);
        _summary = Label("", 96, 103, 419, 22, Cream);

        Put(new CandideHorizontalSeparator { Width = W - 40 }, 20, 367);
        _notice = Label("", 20, 372, W - 40, 36, Muted);
        _notice.Wrap = true;

        _buildingPage = _pages[(int)Page.Companion];
        Label("随从角色", 20, 153, 106, 24, Gold);
        _roles = Button("选择角色", ChooseRole, 133, 151, 226);
        if (!InWorld) Button("创建 AI 角色", () => _createRole(), 379, 151, 146);
        Label("行为", 20, 200, 94, 24, Gold);
        AddBehavior("跟随", CompanionBehavior.Follow, 20);
        AddBehavior("贴身护卫", CompanionBehavior.CloseFollow, 148);
        AddBehavior("战斗", CompanionBehavior.Combat, 276);
        AddBehavior("白名单拾取", CompanionBehavior.Pickup, 404);
        Label("跟随会进出已开放的副本。贴身护卫会尽量站到你前方。", 20, 269, W - 40, 23, Cream);
        Label("随从在附近时，按 E 可打开背包并调整装备。", 20, 300, W - 40, 23, Muted);

        _buildingPage = _pages[(int)Page.Pickup];
        BuildPickupPage();
        _buildingPage = _pages[(int)Page.Work];
        BuildWorkPage();
        _buildingPage = _pages[(int)Page.Tasks];
        BuildTasksPage();
        _buildingPage = null;

        Closed += (_, _) => _picker?.Close();
        ShowPage(Page.Companion);
    }

    static SpriteSheet GetBadge()
    {
        if (_badge?.Texture is { IsDisposed: false }) return _badge;
        using var source = typeof(NativeAiWindow).Assembly.GetManifestResourceStream("RomesteadPanel.CompanionBadge.png");
        var texture = Texture2D.FromStream(GameSceneManager.GameSceneGame.GraphicsDevice, source);
        return _badge = new SpriteSheet(texture, null, null, texture.Width, texture.Height);
    }

    public override bool OnUiClosePressed()
    {
        if (base.OnUiClosePressed()) return true;
        Close();
        return true;
    }

    internal static void ReleaseArt()
    {
        _badge?.Texture.Dispose();
        _badge = null;
    }

    T Put<T>(T element, int x, int y) where T : CandideUiElement
    {
        element.HorizontalAlignment = HorizontalAlignment.Left;
        element.VerticalAlignment = VerticalAlignment.Top;
        element.Left_Pixels = x;
        element.Top_Pixels = y;
        _placements.Add((element, x, y, element.Width, element.Height));
        _buildingPage?.Add(element);
        _content.AddChild(element);
        return element;
    }

    TranslationCenteredTextLayout Label(string text, int x, int y, int width, int height, Color color,
        bool center = false, bool title = false) =>
        Put(new TranslationCenteredTextLayout(width, height)
        {
            Text = text, TextColor = color, TextStyle = title ? CandideTextStyle.TitleOutline : CandideTextStyle.MainOutline,
            TextAlign = center ? TextHorizontalAlignment.Center : TextHorizontalAlignment.Left
        }, x, y);

    CandideLabelButton Button(string text, Action click, int x, int y, int width) =>
        Put(CreateButton(text, click, width), x, y);

    static CandideLabelButton CreateButton(string text, Action click, int width)
    {
        var button = new ClickButton(width - 8) { Text = text, Width = width, Height = 25, OnClickAction = click };
        button.Label.TextStyle = CandideTextStyle.MainOutline;
        return button;
    }

    // The native UI can forward the same release more than once through its input layers.
    sealed class ClickButton(int labelWidth) : CandideLabelButton(labelWidth, 18)
    {
        bool _pressed;

        public override void OnActionPrimaryPressed()
        {
            _pressed = true;
            base.OnActionPrimaryPressed();
        }

        public override void OnPrimaryFullClick()
        {
            if (!_pressed) return;
            _pressed = false;
            base.OnPrimaryFullClick();
        }
    }

    CandideTextInputBox Input(string text, string hint, int limit, int x, int y, int width) =>
        Put(new CandideTextInputBox
        {
            Text = text, HintText = hint, HintTextEnabled = true, MaxLength = limit,
            Width = width, Height = 24, Background = WellColor, TextColor = Cream,
            Padding = new CandideThickness(5, 2), TextVerticalAlignment = VerticalAlignment.Center
        }, x, y);

    void AddBehavior(string name, CompanionBehavior behavior, int x) =>
        _behaviors.Add((Button(name, () => CompanionControls.ToggleBehavior(behavior), x, 229, 122), behavior, name));

    void ShowPage(Page page)
    {
        _page = page;
        for (int i = 0; i < _pages.Length; ++i)
        {
            bool selected = i == (int)page;
            _tabs[i].ButtonStyle = selected ? CandideButtonStyle.DarkRed : CandideButtonStyle.Blue;
            _tabs[i].Label.TextColor = selected ? Gold : Cream;
            foreach (var item in _pages[i]) item.Visible = selected;
        }
        if (page == Page.Pickup) RefreshPickup();
        if (Desktop != null) Refresh();
    }

    internal void Refresh()
    {
        if (Desktop is not { } desktop) return;
        Fit(desktop.Bounds.Size);
        _heading.Text = _page switch
        {
            Page.Companion => CompanionControls.CharacterName ?? "选择你的随从",
            Page.Pickup => "允许随从主动拾取的物品",
            Page.Work => "给随从下达委托",
#if ROMESTEAD_PUBLIC_MOD
            _ => "手动任务"
#else
            _ => "手动指挥与模型任务"
#endif
        };
        bool bound = InWorld && CompanionControls.TryGetBinding(out _);
        string hostHint = InWorld && StartupHook.HostedGameId != Guid.Empty
            ? "请选择随从角色。" : "在自己主持的 IP / LAN 房间中可下达指令。";
        switch (_page)
        {
            case Page.Companion:
                _roles.Text = CompanionControls.CharacterName ?? "选择角色";
                _roles.Enabled = CompanionControls.CanSelectRole(!InWorld);
                foreach (var (button, behavior, name) in _behaviors)
                {
                    bool active = CompanionControls.Behavior.HasFlag(behavior);
                    button.Text = active ? name + " · 开" : name;
                    button.ButtonStyle = active ? CandideButtonStyle.DarkRed : CandideButtonStyle.Blue;
                    button.Label.TextColor = active ? Gold : Cream;
                    button.Enabled = bound && CompanionControls.CanChangeBehavior;
                }
                _summary.Text = bound ? CompanionControls.DescribeActivity() : hostHint;
                _notice.Text = CompanionControls.Notice;
                break;
            case Page.Pickup:
                _summary.Text = "点亮的物品会被主动拾取，改动即时保存。";
                _notice.Text = _pickupList.Notice;
                break;
            case Page.Work:
                _summary.Text = bound ? CompanionControls.DescribeActivity() : hostHint;
                RefreshWork(bound);
                break;
            case Page.Tasks:
                _summary.Text = bound && CompanionControls.HasGuard && !PanelTasks.Busy
                    ? "任务期间会暂时暂停护卫，结束后恢复。" : bound ? CompanionControls.DescribeActivity() : hostHint;
                RefreshTasks(bound);
                break;
        }
    }

    void ChooseRole()
    {
        try
        {
            Pick("选择随从角色", CompanionControls.AvailableRoles(!InWorld)
                .Select(file => new Choice(Path.GetFileNameWithoutExtension(file), () => CompanionControls.SelectRole(!InWorld, file))),
                "没有可用的随从角色。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupHook.Log(error.ToString());
            CandideModalWindow.ShowErrorModal(Desktop, "无法读取随从角色。");
        }
    }

    sealed record Choice(string Label, Action Select, bool Enabled = true);

    void Pick(string title, IEnumerable<Choice> items, string empty)
    {
        if (PickerOpen || Desktop is not { } desktop) return;
        var options = items.ToArray();
        _picker = CandideModalWindow.ShowCustomModal(desktop, showExitButton: true, (modal, stack) =>
        {
            stack.AddChild(new TranslationCenteredTextLayout(280, 26) { Text = title, TextColor = Gold, TextStyle = CandideTextStyle.TitleOutline });
            if (options.Length == 0)
            {
                stack.AddChild(new TranslationCenteredTextLayout(280, 25) { Text = empty, TextColor = Muted });
                return;
            }
            int availableHeight = desktop.Bounds.Height / Math.Max(1, CandideUiSystem.Scale);
            var scroll = new CandideVerticalScrollViewer
            {
                Width = 294, Height = Math.Min(options.Length * 28 + 2, Math.Clamp(availableHeight - 84, 80, 260)),
                ShowVerticalScrollBar = true
            };
            var choices = new CandideVerticalStackPanel();
            foreach (var option in options)
            {
                var button = CreateButton(option.Label, () => { option.Select(); modal.Close(); Refresh(); }, 273);
                button.Enabled = option.Enabled;
                button.Margin = new CandideThickness(0, 0, 0, 3);
                choices.AddChild(button);
            }
            scroll.SetChild(choices);
            stack.AddChild(scroll);
        });
    }

    void Fit(Point size)
    {
        int native = Math.Max(1, CandideUiSystem.Scale);
        float preferred = Math.Max(1f, 1f / Math.Max(.1f, native * Globals.InterfaceOutputScale));
        float scale = Math.Min(preferred, Math.Min((size.X - 8f) / (W * native), (size.Y - 8f) / (H * native)));
        if (scale <= 0f) return;
        bool changed = size != _lastSize || _scale != scale;
        if (_scale != scale)
        {
            int Pixels(int n) => (int)MathF.Round(n * scale);
            Width = Pixels(W);
            Height = Pixels(H);
            foreach (var (element, x, y, w, h) in _placements)
            {
                element.Left_Pixels = Pixels(x);
                element.Top_Pixels = Pixels(y);
                if (element is TranslationCenteredTextLayout or CandideImage)
                {
                    element.TransformScale = new Vector2(scale);
                    continue;
                }
                if (w.HasValue) element.Width = Pixels(w.Value);
                if (h.HasValue) element.Height = Pixels(h.Value);
                if (element is CandideTextInputBox input)
                    input.Font = FontManager.Oculi.FontProvider.GetRenderFont(FontManager.FontScale * scale);
                else if (element is CandideWindowAnchorDrag anchor)
                {
                    anchor.HighlightElement.Width = element.Width;
                    anchor.HighlightElement.Height = element.Height;
                }
                else if (element is CandideButtonBase { Child: { } child })
                {
                    child.HorizontalAlignment = HorizontalAlignment.Center;
                    child.VerticalAlignment = VerticalAlignment.Center;
                    child.TransformOrigin = new Vector2(.5f);
                    child.TransformScale = new Vector2(scale);
                }
            }
        }
        float maxX = Math.Max(0, size.X - W * native * scale);
        float maxY = Math.Max(0, size.Y - H * native * scale);
        Left = (int)(changed && !UserHasMovedWindowPosition ? maxX / 2 : Math.Clamp(Left, 0, maxX));
        Top = (int)(changed && !UserHasMovedWindowPosition ? maxY / 2 : Math.Clamp(Top, 0, maxY));
        _scale = scale;
        _lastSize = size;
    }
}
