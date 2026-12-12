using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Candide.CandideUI;
using Candide.CandideUI.Components;
using Candide.CandideUI.Components.Buttons;
using Candide.CandideUI.Components.Holder;
using Candide.CandideUI.Containers;
using Candide.CandideUI.UiInput;
using Candide.CandideUI.UserControls;
using Candide.CandideUI.Windows;
using Candide.GameModels.Managers;
using Candide.GameModels.Models.Items;
using Candide.UserSettings;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared.Data;
using Shared.Models.Items;
using Shared.Text;

namespace RomesteadPanel;

internal sealed class NativeCompanionInventory
{
    static readonly FieldInfo AcceptsDrop = typeof(CandideHolderBase)
        .GetField("AcceptsDrop", BindingFlags.Instance | BindingFlags.NonPublic);
    readonly CandideDesktop _desktop;
    readonly CompanionPackWindow _packWindow;
    readonly EquipmentWindow _equipmentWindow;
    readonly InventoryCraftingWindow _craftingWindow;
    readonly CompanionPackControl _packControl;
    readonly CompanionEquipmentControl _equipmentControl;
    readonly CompanionCraftingControl _craftingControl;
    readonly CandideIconButton _sort;
    readonly WeaponSwitchButton _switchWeapons;
    readonly Action _onClose;
    readonly SimpleInventory _pack;
    readonly SimpleInventory _equipment;
    readonly SimpleInventory _secondary;
    readonly SimpleInventory _trash;
    readonly CandideWindow[] _windows;
    Rectangle[] _dockedObstacles;
    Point _dockedDesktopSize, _dockedPackSize, _dockedEquipmentSize;
    Point _soloPack, _soloEquipment;
    bool _soloPackMoved, _soloEquipmentMoved;
    BagSnapshot _snapshot;
    Guid _selectedItem;
    bool _closed;

    internal NativeCompanionInventory(CandideDesktop desktop, BagSnapshot snapshot, Action onClose)
    {
        _desktop = desktop;
        _onClose = onClose;
        _pack = PreviewInventory(InventoryType.Default, snapshot.Capacity, snapshot.Money);
        _equipment = PreviewInventory(InventoryType.Equipment, 15);
        _secondary = PreviewInventory(InventoryType.SecondaryEquipment, 2);
        _trash = PreviewInventory(InventoryType.Trash, Math.Max(1, snapshot.TrashCapacity));

        _equipmentWindow = GameUserSettings.MouseUiAutoSettings.ApplySettings(
            new EquipmentWindow { MouseSettingsId = "RomesteadCompanionEquipment" }, CandideWindowDefaultPositioning.Equipment);
        var originalEquipment = _equipmentWindow.EquipmentControl;
        var equipmentPanel = (CandidePanel)originalEquipment.Parent;
        equipmentPanel.ChildrenEnumerable.OfType<TranslationCenteredTextLayout>().Single().Text = "随从装备";
        _equipmentControl = new CompanionEquipmentControl
        {
            Width = originalEquipment.Width,
            Height = originalEquipment.Height,
            Top = originalEquipment.Top,
            Left = originalEquipment.Left
        };
        equipmentPanel.RemoveChild(originalEquipment);
        equipmentPanel.AddChild(_equipmentControl);
        _switchWeapons = equipmentPanel.ChildrenEnumerable.OfType<WeaponSwitchButton>().Single();
        _switchWeapons.OnClickAction = () => CompanionBagWindow.Submit(BagAction.SwitchWeapons);

        _packWindow = GameUserSettings.MouseUiAutoSettings.ApplySettings(
            new CompanionPackWindow { MouseSettingsId = "RomesteadCompanionInventory" }, CandideWindowDefaultPositioning.Inventory);
        var panel = (CandidePanel)_packWindow.Child;
        var original = panel.ChildrenEnumerable.OfType<PlayerInventoryUserControl>().Single();
        _packControl = new CompanionPackControl
        {
            Margin = original.Margin,
            Padding = original.Padding,
            Inventory = _pack,
            TrashInventory = _trash
        };
        panel.RemoveChild(original);
        panel.AddChild(_packControl, putFirst: true);
        var title = panel.ChildrenEnumerable.OfType<TranslationCenteredTextLayout>().Single();
        title.Text = snapshot.Role + " · " + StringDefinitions.GetString("Ui_INVENTORY");
        _sort = panel.ChildrenEnumerable.OfType<CandideIconButton>().Single();
        _sort.OnClickAction = () => CompanionBagWindow.Submit(BagAction.Sort);
        _packControl.OnCraftingBtnClicked += (_, _) => ToggleCrafting();

        _craftingControl = new CompanionCraftingControl(_pack) { HorizontalAlignment = HorizontalAlignment.Stretch };
        _craftingWindow = new InventoryCraftingWindow();
        _craftingWindow.SetChild(_craftingControl);
        _craftingWindow.Visible = false;
        _windows = [_packWindow, _equipmentWindow, _craftingWindow];
        _packWindow.Closed += (_, _) => ClosedByGame();
        _equipmentWindow.Closed += (_, _) => ClosedByGame();

        BindSlots(_packControl.InventoryControl.Grid, BagSection.Pack);
        foreach (var trash in _packControl.ChildrenEnumerable.OfType<InventoryControl>().Where(control => control != _packControl.InventoryControl))
            BindSlots(trash.Grid, BagSection.Trash);
        foreach (var coin in Descendants(_packControl.InventoryControl.MoneyDisplay).OfType<CandideHolderBase>())
            DisableDrag(coin);
    }

    internal void Show(BagSnapshot snapshot)
    {
        _packWindow.Show(_desktop);
        _equipmentWindow.Show(_desktop);
        _equipmentControl.Inventory = _equipment;
        _equipmentControl.SecondaryInventory = _secondary;
        foreach (var slot in Descendants(_equipmentControl).OfType<CandideEquipmentSlot>())
            BindSlot(slot, slot.Inventory == _secondary ? BagSection.Secondary : BagSection.Equipment);
        ToggleCrafting();
        Update(snapshot);
    }

    internal bool HasInventoryInput => UiInputSystem.IsCursorActive
        ? UiInputSystem.HoveredElements.Any(Contains)
        : Contains(UiInputSystem.NavigationFocusedElement);

    bool Contains(CandideUiElement element)
    {
        while (element != null)
        {
            if (_windows.Contains(element)) return true;
            element = element.Parent;
        }
        return false;
    }

    internal void TogglePlayerInventory()
    {
        // Keep our windows out of the native inventory toggle's CloseAllNonOverlay call.
        var overlays = PlayerUi.OverlayWindows;
        overlays.AddRange(_windows);
        try
        {
            if (PlayerUi.InventoryWindow is { Visible: true } player && player.Desktop == _desktop)
                PlayerUi.CloseAllNonOverlay(_desktop);
            else
                PlayerUi.OpenInventory(_desktop, openInventoryPressed: true);
        }
        finally
        {
            foreach (var window in _windows) overlays.Remove(window);
        }
    }

    internal void Update(BagSnapshot snapshot)
    {
        if (_closed) return;
        if (_snapshot?.Revision != snapshot.Revision)
        {
            var previous = _snapshot;
            _snapshot = snapshot;
            CopySlots(snapshot, BagSection.Pack, _pack);
            CopySlots(snapshot, BagSection.Equipment, _equipment);
            CopySlots(snapshot, BagSection.Secondary, _secondary);
            CopySlots(snapshot, BagSection.Trash, _trash);
            _packControl.InventoryControl.UpdateSlots();
            foreach (var trash in _packControl.ChildrenEnumerable.OfType<InventoryControl>().Where(control => control != _packControl.InventoryControl))
                trash.UpdateSlots();
            _equipmentControl.UpdateSlots();
            _equipmentControl.UpdateSecondarySlots();

            if (snapshot.Money is { } money)
            {
                _pack.Model.Money = money;
                _packControl.InventoryControl.MoneyDisplay.SetMoney(money, skipAnimation: true);
            }
            if (!snapshot.Slots.Any(slot => slot.Section == BagSection.Pack && slot.Item == _selectedItem))
                _selectedItem = Guid.Empty;
            HighlightSelection();
            _craftingControl.Refresh(snapshot.Recipes ?? [], previous?.Recipes);
            _sort.Enabled = _switchWeapons.Enabled = snapshot.Recipes != null;
        }
        UpdateDocking();
        if (_craftingWindow.Desktop != null) PositionCrafting();
    }

    void UpdateDocking()
    {
        var playerPack = PlayerUi.InventoryWindow;
        if (playerPack?.Desktop != _desktop || !playerPack.Visible)
        {
            RestoreSoloPositions();
            return;
        }

        var screen = _desktop.Bounds.Size;
        var playerPackBounds = WindowBounds(playerPack);
        var obstacles = _desktop.ChildrenEnumerable.OfType<CandideWindow>()
            .Where(window => window.Visible && !Contains(window) &&
                (window == playerPack || window == PlayerUi.EquipmentWindow || window == PlayerUi.TopBarWindow ||
                    window is InventoryCraftingWindow or RomanyItemsWindow))
            .Select(WindowBounds).ToArray();
        var pack = WindowBounds(_packWindow).Size;
        if (_craftingWindow.Desktop != null)
        {
            var craft = WindowBounds(_craftingWindow).Size;
            pack = new Point(Math.Max(pack.X, craft.X), pack.Y + craft.Y);
        }
        var equipment = WindowBounds(_equipmentWindow).Size;
        if (screen.X == 0 || screen.Y == 0 || pack.X == 0 || equipment.X == 0) return;
        if (_dockedObstacles == null)
        {
            _soloPack = new Point(_packWindow.Left, _packWindow.Top);
            _soloEquipment = new Point(_equipmentWindow.Left, _equipmentWindow.Top);
            _soloPackMoved = _packWindow.UserHasMovedWindowPosition;
            _soloEquipmentMoved = _equipmentWindow.UserHasMovedWindowPosition;
        }
        else if (_dockedDesktopSize == screen && _dockedPackSize == pack && _dockedEquipmentSize == equipment &&
            _dockedObstacles.SequenceEqual(obstacles)) return;

        _dockedObstacles = obstacles;
        _dockedDesktopSize = screen;
        _dockedPackSize = pack;
        _dockedEquipmentSize = equipment;
        int gap = CandideUiSystem.Scale * 6;
        var packTarget = new Point(playerPackBounds.Right + gap, playerPackBounds.Top);
        var packPosition = FindPlacement(packTarget, pack, screen, obstacles, gap);
        var gearTarget = new Point(packPosition.X + pack.X + gap,
            PlayerUi.EquipmentWindow?.Top ?? _soloEquipment.Y);
        var gearPosition = FindPlacement(gearTarget, equipment, screen,
            obstacles.Append(new Rectangle(packPosition, pack)), gap);
        SetPosition(_packWindow, packPosition);
        SetPosition(_equipmentWindow, gearPosition);
    }

    Rectangle WindowBounds(CandideWindow window)
    {
        var position = window.CalculateScreenPosition().ToPoint();
        var size = window.Bounds.Size;
        if (size.X == 0 || size.Y == 0)
            size = window.Measure(_desktop.Bounds.Size.ToVector2()).ToPoint();
        return new Rectangle(position, size);
    }

    static Point FindPlacement(Point preferred, Point size, Point screen, IEnumerable<Rectangle> obstacles, int gap)
    {
        var blocked = obstacles.Select(rectangle =>
        {
            rectangle.Inflate(gap, gap);
            return rectangle;
        }).ToArray();
        int maxX = Math.Max(0, screen.X - size.X);
        int maxY = Math.Max(0, screen.Y - size.Y);
        var columns = blocked.SelectMany(rectangle => new[] { rectangle.Left - size.X, rectangle.Right })
            .Concat([preferred.X, 0, maxX]).Select(value => Math.Clamp(value, 0, maxX)).Distinct();
        var rows = blocked.SelectMany(rectangle => new[] { rectangle.Top - size.Y, rectangle.Bottom })
            .Concat([preferred.Y, 0, maxY]).Select(value => Math.Clamp(value, 0, maxY)).Distinct();
        return (from x in columns
                from y in rows
                let position = new Point(x, y)
                let candidate = new Rectangle(position, size)
                orderby blocked.Sum(obstacle =>
                {
                    var overlap = Rectangle.Intersect(candidate, obstacle);
                    return overlap.Width * overlap.Height;
                }), Math.Abs(x - preferred.X) + Math.Abs(y - preferred.Y)
                select position).First();
    }

    static void SetPosition(CandideWindow window, Point location)
    {
        window.Left = location.X;
        window.Top = location.Y;
    }

    void RestoreSoloPositions()
    {
        if (_dockedObstacles == null) return;
        _dockedObstacles = null;
        SetPosition(_packWindow, _soloPack);
        SetPosition(_equipmentWindow, _soloEquipment);
        _packWindow.UserHasMovedWindowPosition = _soloPackMoved;
        _equipmentWindow.UserHasMovedWindowPosition = _soloEquipmentMoved;
    }

    void ToggleCrafting()
    {
        if (_craftingWindow.Desktop != null) _craftingWindow.Close();
        else
        {
            PositionCrafting();
            _craftingWindow.ShowAndSkipFirstVisibleFrame(_desktop);
        }
    }

    void PositionCrafting()
    {
        var position = _packWindow.CalculateScreenPosition();
        _craftingWindow.Left = (int)position.X;
        _craftingWindow.Top = (int)position.Y + _packWindow.Bounds.Height;
    }

    void BindSlots(CandideGrid grid, BagSection section)
    {
        foreach (var slot in grid.ChildrenEnumerable.OfType<CandideInventorySlot>()) BindSlot(slot, section);
    }

    void BindSlot(CandideInventorySlot slot, BagSection section)
    {
        DisableDrag(slot);
        slot.OnMouseRightClickFunc = _ => Activate(section, slot.SlotIndex, quick: true);
        slot.Clicked += (_, _) => Activate(section, slot.SlotIndex, quick: false);
    }

    static void DisableDrag(CandideHolderBase holder)
    {
        holder.AcceptsPickup = false;
        AcceptsDrop.SetValue(holder, false);
    }

    bool Activate(BagSection section, int index, bool quick)
    {
        if (_snapshot == null || section == BagSection.Trash) return false;
        var found = _snapshot.Slots.FirstOrDefault(slot => slot.Section == section && slot.Index == index);
        if (found == null || found.EquipmentType == 0) return false;
        if (section == BagSection.Pack)
        {
            if (quick)
            {
                var candidates = _snapshot.Slots.Where(slot => slot.Section == BagSection.Equipment &&
                    slot.EquipmentType == found.EquipmentType);
                var target = candidates.FirstOrDefault(slot => slot.Item == Guid.Empty) ?? candidates.FirstOrDefault();
                return target != null && CompanionBagWindow.Submit(found, target);
            }
            _selectedItem = _selectedItem == found.Item ? Guid.Empty : found.Item;
            HighlightSelection();
            return true;
        }

        var source = _snapshot.Slots.FirstOrDefault(slot => slot.Section == BagSection.Pack && slot.Item == _selectedItem);
        if (quick || source == null) return found.Item != Guid.Empty && CompanionBagWindow.Submit(found, null);
        return source.EquipmentType == found.EquipmentType && CompanionBagWindow.Submit(source, found);
    }

    void HighlightSelection()
    {
        foreach (var slot in _packControl.InventoryControl.Grid.ChildrenEnumerable.OfType<CandideInventorySlot>())
            slot.SpecialActive = _selectedItem != Guid.Empty && _pack.Model.InventorySlots[slot.SlotIndex]?.Id == _selectedItem;
    }

    void ClosedByGame()
    {
        if (!_closed) _onClose();
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        RestoreSoloPositions();
        if (_craftingWindow.Desktop != null) _craftingWindow.Close();
        if (_packWindow.Desktop != null) _packWindow.Close();
        if (_equipmentWindow.Desktop != null) _equipmentWindow.Close();
    }

    static SimpleInventory PreviewInventory(InventoryType type, int size, ulong? money = null) => new()
    {
        Model = new SharedInventoryModel
        {
            Id = Guid.NewGuid(),
            InventorySlots = new ItemInstanceModel[size],
            SlotsFilter = null,
            InventoryType = type,
            Money = money,
            Temporary = true,
            OwnerEntityId = null,
            AccessedFromEntityId = null
        }
    };

    static void CopySlots(BagSnapshot snapshot, BagSection section, SimpleInventory inventory)
    {
        var items = inventory.Model.InventorySlots;
        Array.Clear(items);
        var slots = section == BagSection.Trash ? snapshot.Trash ?? [] : snapshot.Slots;
        foreach (var slot in slots)
        {
            if (slot.Section != section || slot.Item == Guid.Empty || string.IsNullOrEmpty(slot.BaseItem) ||
                (uint)slot.Index >= (uint)items.Length) continue;
            var item = new ItemInstanceModel(slot.BaseItem) { Id = slot.Item, StackCount = slot.Count };
            if (slot.Tier.HasValue) item.Data.Tier = slot.Tier;
            if (slot.UsesLeft.HasValue && item.UsableInfo != null) item.UsableInfo.UsesLeft = slot.UsesLeft.Value;
            items[slot.Index] = item;
        }
    }

    static IEnumerable<CandideUiElement> Descendants(CandideUiElement root)
    {
        var children = root switch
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

    sealed class CompanionPackWindow() : PlayerInventoryWindow(showExtensions: false)
    {
        protected override void OnWindowShown() { }
        protected override void OnWindowClosed() { }
    }

    sealed class CompanionPackControl() : PlayerInventoryUserControl(true, false, null, null)
    {
        protected override void OnMount() { }
        protected override void OnDismount() { }
    }

    sealed class CompanionEquipmentControl : EquipmentControl
    {
        protected override void OnMount() { }
        protected override void OnDismount() { }
    }

    sealed class CompanionCraftingControl : InventoryCraftingControl
    {
        readonly Action<object, ItemRecipe> _selectRecipe;
        readonly Action<ItemRecipe> _createRequirements;
        readonly Action _refreshRequirements;
        readonly CandideLabelButton _craftButton;
        readonly CandideLabelButton _nativeCraftButton;
        readonly TranslationCenteredIconLabel _recipeName;
        readonly SimpleInventory _items;

        internal CompanionCraftingControl(SimpleInventory items) : base("RomesteadCompanionCrafting")
        {
            _items = items;
            // Bind the detached preview inventory without querying the host's recipes.
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(InventoryCraftingControl);
            type.GetField("_inventory", privateInstance).SetValue(this, items);
            _selectRecipe = type.GetMethod("OnRecipeGridOnSelectedRecipeChanged", privateInstance)
                .CreateDelegate<Action<object, ItemRecipe>>(this);
            _refreshRequirements = type.GetMethod("UpdateRequirementsGrid", privateInstance, null, Type.EmptyTypes, null)
                .CreateDelegate<Action>(this);
            _createRequirements = type.GetMethod("UpdateRequirementsGrid", privateInstance, null, [typeof(ItemRecipe)], null)
                .CreateDelegate<Action<ItemRecipe>>(this);

            _nativeCraftButton = Descendants(this).OfType<ItemRecipeButton>().Single();
            _recipeName = Descendants(this).OfType<TranslationCenteredIconLabel>().Single();
            var actions = (CandideGrid)_nativeCraftButton.Parent;
            var quick = actions.ChildrenEnumerable.OfType<CandideLabelButton>().Single(button => button != _nativeCraftButton);
            quick.OnClickAction = CraftSelected;
            _craftButton = new CandideLabelButton(_nativeCraftButton.Width ?? 76)
            {
                StringId = _nativeCraftButton.StringId,
                Padding = _nativeCraftButton.Padding,
                Margin = _nativeCraftButton.Margin,
                ButtonStyle = _nativeCraftButton.ButtonStyle,
                OnClickedSoundEvent = _nativeCraftButton.OnClickedSoundEvent,
                OnClickAction = CraftSelected
            };
            actions.RemoveChild(_nativeCraftButton);
            actions.AddChild(_craftButton, putFirst: true);
        }

        internal void Refresh(string[] recipes, string[] previous)
        {
            if (previous == null || !recipes.SequenceEqual(previous))
            {
                string selectedId = SelectedRecipe?.Id;
                SelectedRecipe = null;
                RecipeGrid.Grid.ClearChildren();
                RecipeGrid.SetRecipes(new HashSet<string>(recipes, StringComparer.Ordinal), _items, null);
                var standard = RecipeGrid.Grid.ChildrenEnumerable.OfType<CandideItemRecipe>().ToArray();
                RecipeGrid.Grid.ClearChildren();
                foreach (var template in standard)
                {
                    var slot = new CompanionRecipeSlot
                    {
                        ItemRecipe = template.ItemRecipe,
                        SourceInventory = _items,
                        GridColumn = template.GridColumn,
                        GridRow = template.GridRow,
                        Margin = template.Margin,
                        AcceptsPickup = false
                    };
                    slot.Clicked += (_, _) => Select(slot);
                    RecipeGrid.Grid.AddChild(slot);
                }
                var slots = RecipeGrid.Grid.ChildrenEnumerable.OfType<CompanionRecipeSlot>();
                var selected = slots.FirstOrDefault(slot => slot.ItemRecipe.Id == selectedId) ?? slots.FirstOrDefault();
                if (selected != null) Select(selected);
                else
                {
                    _createRequirements(null);
                    _recipeName.Visible = false;
                }
            }
            else
            {
                foreach (var slot in RecipeGrid.Grid.ChildrenEnumerable.OfType<CompanionRecipeSlot>()) slot.Update();
            }
            _refreshRequirements();
            _craftButton.Enabled = _nativeCraftButton.Enabled;
        }

        void Select(CompanionRecipeSlot slot)
        {
            _selectRecipe(slot, slot.ItemRecipe);
            foreach (var recipe in RecipeGrid.Grid.ChildrenEnumerable.OfType<CompanionRecipeSlot>()) recipe.AcceptsPickup = false;
            _craftButton.Enabled = _nativeCraftButton.Enabled;
        }

        void CraftSelected()
        {
            if (SelectedRecipe != null) CompanionBagWindow.Submit(BagAction.Craft, SelectedRecipe.Id);
        }

        protected override void OnMount() { }
        protected override void OnDismount() { }
    }

    sealed class CompanionRecipeSlot : CandideItemRecipe
    {
        public override void OnActionPrimaryPressed() { }
        public override void OnActionSecondaryPressed()
        {
            if (Enabled && ItemRecipe != null) CompanionBagWindow.Submit(BagAction.Craft, ItemRecipe.Id);
        }
    }
}
