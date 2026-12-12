using System;
using System.Collections.Generic;
using System.Linq;
using Candide.CandideUI;
using Candide.CandideUI.Components;
using Candide.CandideUI.Components.Buttons;
using Candide.CandideUI.Input;
using CandideCreator.Shared.Graphics;
using RomesteadCompanion;

namespace RomesteadPanel;

internal sealed partial class NativeAiWindow
{
    const int PickupColumns = 13;
    const int PickupPageSize = PickupColumns * 4;
    readonly CompanionPickupList _pickupList = new();
    readonly CandideIconButton[] _slots = new CandideIconButton[PickupPageSize];
    CompanionPickupList.Entry[] _matches = [];
    CandideTextInputBox _search;
    CandideLabelButton _pickAll, _pickNone, _pickPrev, _pickNext;
    TranslationCenteredTextLayout _pickCount;
    int _pickupPage;

    CandideTextInputBox _resource, _buildTile;
    CandideLabelButton _gather, _build, _blueprints, _cancelWork;
    string _blueprintId;

    readonly List<CandideUiElement> _taskSetup = [], _taskManual = [];
    CandideTextInputBox _x, _y;
    CandideLabelButton _beginManual, _stopTask, _refreshManual, _actions, _targets, _execute, _inventory;
#if !ROMESTEAD_PUBLIC_MOD
    CandideTextInputBox _goal, _minutes, _rounds;
    CandideLabelButton _adventure, _harvest;
#endif
    TranslationCenteredTextLayout _manualStatus;
    PanelTasks.ActionChoice _action = PanelTasks.Choices[0];
    string _targetId;
    bool _hasManualView;

    void BuildPickupPage()
    {
        _search = Input("", "搜索物品名称或 ID", 128, 20, 145, 294);
        _search.TextChanged += (_, _) => { _pickupPage = 0; RefreshPickup(); };
        _pickAll = Button("全选搜索结果", () => SetPickup(_matches, true), 324, 144, 98);
        _pickNone = Button("清空搜索结果", () => SetPickup(_matches, false), 428, 144, 98);
        for (int i = 0; i < _slots.Length; ++i)
        {
            int slot = i;
            _slots[i] = Put(new PickupSlot()
            {
                Width = 36, Height = 34,
                OnClickAction = () =>
                {
                    if (PickupEntry(slot) is { } item) SetPickup([item], !_pickupList.Allows(item.Id));
                },
                GetTooltipContent = () => PickupEntry(slot) is { } item
                    ? [new TranslationCenteredTextLayout(236, 22) { Text = item.Name, TextColor = Gold },
                       new TranslationCenteredTextLayout(236, 21) { Text = item.Id, TextColor = Cream }]
                    : []
            }, 20 + 39 * (i % PickupColumns), 177 + 38 * (i / PickupColumns));
        }
        _pickPrev = Button("上一页", () => { _pickupPage--; RefreshPickup(); }, 20, 333, 82);
        _pickCount = Label("", 108, 337, 330, 18, Cream, center: true);
        _pickNext = Button("下一页", () => { _pickupPage++; RefreshPickup(); }, 444, 333, 82);
    }

    sealed class PickupSlot() : CandideIconButton("sam", IconFlag.Small)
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

    CompanionPickupList.Entry PickupEntry(int offset)
    {
        int index = _pickupPage * PickupPageSize + offset;
        return index < _matches.Length ? _matches[index] : null;
    }

    void SetPickup(IEnumerable<CompanionPickupList.Entry> entries, bool allow)
    {
        _pickupList.Set(entries, allow);
        RefreshPickup();
        Refresh();
    }

    void RefreshPickup()
    {
        _matches = _pickupList.Search(_search.Text);
        int pages = Math.Max(1, (_matches.Length + PickupPageSize - 1) / PickupPageSize);
        _pickupPage = Math.Clamp(_pickupPage, 0, pages - 1);
        for (int i = 0; i < _slots.Length; ++i)
        {
            var slot = _slots[i];
            var entry = PickupEntry(i);
            slot.Visible = _page == Page.Pickup && entry != null;
            if (entry == null) continue;
            slot.Icon = entry.Icon;
            slot.ButtonStyle = _pickupList.Allows(entry.Id) ? CandideButtonStyle.DarkRed : CandideButtonStyle.Blue;
        }
        _pickPrev.Enabled = _pickupPage > 0;
        _pickNext.Enabled = _pickupPage + 1 < pages;
        _pickAll.Enabled = _pickNone.Enabled = _matches.Length != 0;
        _pickCount.Text = _matches.Length == 0 ? "没有匹配的物品" :
            $"已选 {_pickupList.AllowedCount} 项   ·   搜索结果 {_matches.Length} 项   ·   {_pickupPage + 1}/{pages}";
    }

    void BuildWorkPage()
    {
        Label("资源名称", 20, 150, 101, 25, Gold);
        _resource = Input("木材", "木材、石料或其他资源", 100, 127, 150, 291);
        _gather = Button("开始采集", () => CompanionWorkPanel.Gather(_resource.Text), 428, 149, 98);
        Put(new CandideHorizontalSeparator { Width = W - 40 }, 20, 189);
        Label("建造蓝图", 20, 206, 101, 25, Gold);
        _blueprints = Button("选择蓝图", ChooseBlueprint, 127, 203, 291);
        _build = Button("开始建造", () => CompanionWorkPanel.Build(_blueprintId, _buildTile.Text), 428, 203, 98);
        Label("建造地格", 20, 246, 101, 25, Gold);
        _buildTile = Input("", "地格 X,Y", 40, 127, 245, 291);
        Label("地格留空时，随从会在你附近选址。", 127, 282, 390, 24, Muted);
        _cancelWork = Button("停止当前委托", () => CompanionWorkPanel.Cancel(), 20, 328, 137);
        _cancelWork.ButtonStyle = CandideButtonStyle.DarkRed;
    }

    void ChooseBlueprint() => Pick("选择建造蓝图", CompanionWorkPanel.Blueprints()
        .Select(blueprint => new Choice(blueprint.Name, () =>
        {
            _blueprintId = blueprint.Id;
            _blueprints.Text = blueprint.Name;
        })), "尚无可用建造蓝图。");

    void RefreshWork(bool bound)
    {
        bool ready = bound && !CompanionWorkPanel.Busy && !PanelTasks.Busy;
        _resource.Enabled = _buildTile.Enabled = _blueprints.Enabled = ready;
        _gather.Enabled = ready && !string.IsNullOrWhiteSpace(_resource.Text);
        _build.Enabled = ready && _blueprintId != null;
        _cancelWork.Visible = CompanionWorkPanel.Busy;
        _cancelWork.Enabled = CompanionWorkPanel.CanCancel;
        _notice.Text = bound && CompanionControls.TryGetBinding(out var room) ? CompanionWorkPanel.NoticeFor(room) : "";
    }

    void BuildTasksPage()
    {
        int start = _buildingPage.Count;
        Label("手动指挥", 20, 151, 168, 24, Gold);
        _beginManual = Button("进入手动任务", () => PanelTasks.Start(PanelTaskMode.Manual, null, 0), 386, 149, 140);
        Put(new CandideHorizontalSeparator { Width = W - 40 }, 20, 187);
#if ROMESTEAD_PUBLIC_MOD
        Label("可逐项选择移动、采收或拾取等动作。", 20, 202, W - 40, 24, Cream);
#else
        Label("游玩目标", 20, 207, 94, 24, Gold);
        _goal = Input("", "留空采用默认目标", 1000, 121, 206, 405);
        Label("游玩分钟", 20, 256, 94, 24, Cream);
        _minutes = Input("15", "", 4, 121, 254, 110);
        _adventure = Button("开始自主游玩", () => PanelTasks.Start(PanelTaskMode.Adventure, _goal.Text, Limit(_minutes, 1, 240)),
            386, 253, 140);
        Label("采收轮数", 20, 300, 94, 24, Cream);
        _rounds = Input("12", "", 4, 121, 298, 110);
        _harvest = Button("开始模型采收", () => PanelTasks.Start(PanelTaskMode.Harvest, _goal.Text, Limit(_rounds, 1, 100)),
            386, 297, 140);
#endif
        _taskSetup.AddRange(_buildingPage.Skip(start));

        start = _buildingPage.Count;
        _manualStatus = Label("", 20, 150, 355, 25, Gold);
        _refreshManual = Button("刷新游戏状态", PanelTasks.RefreshManual, 386, 149, 140);
        Label("动作", 20, 195, 88, 24, Cream);
        _actions = Button("", ChooseAction, 116, 193, 289);
        _targets = Button("选择目标", ChooseTarget, 116, 231, 289);
        Label("地格 X / Y", 20, 271, 90, 24, Cream);
        _x = Input("0", "", 12, 116, 269, 92);
        _y = Input("0", "", 12, 219, 269, 92);
        _execute = Button("执行动作", () =>
        {
            if (Coordinates(out int x, out int y)) PanelTasks.Perform(_action, _targetId, x, y);
        }, 386, 269, 140);
        _inventory = Button("背包和主装备", ShowTaskInventory, 20, 325, 140);
        _taskManual.AddRange(_buildingPage.Skip(start));
        _stopTask = Button("结束任务", () => PanelTasks.Stop(restoreGuard: true), 386, 325, 140);
        _stopTask.ButtonStyle = CandideButtonStyle.DarkRed;
    }

#if !ROMESTEAD_PUBLIC_MOD
    static int Limit(CandideTextInputBox input, int min, int max) => Math.Clamp(
        int.TryParse(input.Text, out int value) ? value : min, min, max);
#endif

    bool Coordinates(out int x, out int y)
    {
        x = y = 0;
        return !_action.Coordinates || (int.TryParse(_x.Text, out x) && int.TryParse(_y.Text, out y));
    }

    void ChooseAction() => Pick("选择动作", PanelTasks.Choices.Select(action => new Choice(action.Label, () =>
    {
        _action = action;
        _targetId = null;
    })), "没有可用动作。");

    IEnumerable<PanelTaskTarget> Targets(PanelTaskView view) => view.Targets.Where(target => target.Action == _action.Id);

    void ChooseTarget()
    {
        if (PanelTasks.ManualView is not { } view) return;
        Pick("选择目标", Targets(view).Select(target => new Choice(
            target.Label + (target.Available ? "" : " · 条件不足"), () => _targetId = target.Id, target.Available)), "当前无可用目标。");
    }

    void ShowTaskInventory()
    {
        if (PanelTasks.ManualView is not { } view) return;
        var entries = view.Inventory.Concat(view.Equipment);
        Pick("背包和主装备", entries.Select(text => new Choice(text, () => { }, Enabled: false)), "背包与装备栏均为空。");
    }

    void RefreshTasks(bool bound)
    {
        bool busy = PanelTasks.Busy;
        bool canStart = bound && !busy && !CompanionWorkPanel.Busy;
        foreach (var item in _taskSetup) item.Visible = !busy;
        var view = PanelTasks.ManualView;
        foreach (var item in _taskManual) item.Visible = view != null;
        _beginManual.Enabled = canStart;
#if !ROMESTEAD_PUBLIC_MOD
        _adventure.Enabled = _harvest.Enabled = canStart;
        _goal.Enabled = _minutes.Enabled = _rounds.Enabled = canStart;
#endif
        _stopTask.Visible = busy;
        _stopTask.Enabled = PanelTasks.CanStop;
        if (view != null)
        {
            if (!_hasManualView)
            {
                _x.Text = view.X.ToString();
                _y.Text = view.Y.ToString();
                _targetId = null;
            }
            _manualStatus.Text = $"地格 ({view.X}, {view.Y})   生命 {view.Health:0.#}   空位 {view.FreeSlots}";
            bool ready = PanelTasks.ManualReady;
            _actions.Text = _action.Label;
            _actions.Enabled = _refreshManual.Enabled = ready;
            _targets.Visible = _action.Target;
            _targets.Enabled = ready;
            _targets.Text = Targets(view).FirstOrDefault(target => target.Id == _targetId)?.Label ?? "选择目标";
            _x.Enabled = _y.Enabled = ready && _action.Coordinates;
            _execute.Enabled = Coordinates(out _, out _) && PanelTasks.CanPerform(_action, _targetId);
        }
        _hasManualView = view != null;
        _notice.Text = PanelTasks.Notice;
    }
}
