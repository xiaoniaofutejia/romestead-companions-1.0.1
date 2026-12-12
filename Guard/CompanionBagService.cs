#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide.GameModels;
using Candide.Multiplayer.Services;
using Candide.GameModels.Managers;
using Candide.GameModels.Models.Items;
using CandideServer.Helpers;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared.Data;
using Shared.Models.Items;
using Shared.Text;

namespace RomesteadGuard;

internal sealed class CompanionBagService
{
    BagSnapshot? last;
    string? address;
    long nextPoll;
    BagCommand? crafting;
    int craftOutputCount;
    readonly HashSet<string> recipes = new(StringComparer.Ordinal);

    public void Tick(Guid game, int leaderId)
    {
        long now = CompanionBag.Now;
        if (now < nextPoll) return;
        nextPoll = now + 150;
        var self = GameState.LocalPlayer.Character;
        if (self?.Entity is not { Removed: false } me || self.Dead || me.Health <= 0 ||
            !GameState.PlayerCharacters.TryGetValue(leaderId, out var leader) || leader.IsLocalPlayer ||
            leader.Dead || leader.Entity is not { Removed: false } owner || owner.Health <= 0 ||
            owner.WorldId != me.WorldId || leader.Character.WorldId != me.WorldId ||
            self.Character.WorldId != me.WorldId || me.WorldId != GameState.CurrentWorld.Id ||
            Vector2.DistanceSquared(me.Position2, owner.Position2) > CompanionBag.Reach * CompanionBag.Reach)
        {
            Clear();
            return;
        }
        var ids = GameState.LocalPlayer.Inventory;
        if (!GameState.TryGetActiveInventory(ids.InventoryId, out var pack) ||
            !GameState.TryGetActiveInventory(ids.EquipmentInventoryId, out var gear))
        {
            Clear();
            return;
        }
        GameState.TryGetActiveInventory(ids.SecondaryEquipmentInventoryId, out var secondary);
        GameState.TryGetActiveInventory(ids.TrashId, out var trash);
        int port = ConnectService.State.Port;
        string path = CompanionBag.Address(game, port, leaderId, GameState.LocalPlayerId, me.Id);
        if (address != path || last?.World != me.WorldId)
        {
            Clear();
            address = path;
        }

        try
        {
            recipes.Clear();
            ItemRecipeManager.GetLocalPlayerRecipesForStation(recipes);
            var availableRecipes = recipes.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            var slots = ReadSlots(pack, gear, secondary);
            var trashSlots = new List<BagSlot>();
            if (trash != null) AppendSlots(trashSlots, trash, BagSection.Trash, null);
            var money = pack.Model.Money;
            int trashCapacity = trash?.Model.InventorySlots.Length ?? 0;
            bool changed = last == null || !slots.SequenceEqual(last.Slots) || last.Money != money ||
                last.TrashCapacity != trashCapacity || !trashSlots.SequenceEqual(last.Trash ?? []) ||
                !availableRecipes.SequenceEqual(last.Recipes ?? []);
            int revision = (last?.Revision ?? 0) + (changed ? 1 : 0);
            var snapshot = new BagSnapshot(last?.Session ?? Guid.NewGuid(), game, me.WorldId, port, leaderId,
                GameState.LocalPlayerId, me.Id, self.Character.Name, now, revision, slots,
                pack.Model.InventorySlots.Length, last?.Reply ?? Guid.Empty, last?.Message ?? "")
            { Money = money, TrashCapacity = trashCapacity, Trash = trashSlots.ToArray(), Recipes = availableRecipes };
            var request = CompanionBag.Read<BagCommand>(path + ".command");
            bool answered = crafting == null && request != null && request.Id != Guid.Empty && request.Id != snapshot.Reply &&
                request.Session == snapshot.Session && request.World == snapshot.World;
            if (answered)
            {
                bool valid = CompanionBag.IsFresh(request!.Created, now) && request.Revision == revision;
                string message = "背包已变化，请重试。";
                if (valid)
                    message = ApplyCommand(request, slots, pack, gear, secondary, ref snapshot);
                if (crafting == null) snapshot = snapshot with { Reply = request.Id, Message = message };
            }
            if (crafting is { } work)
            {
                var recipe = ItemRecipeDataBase.GetItemRecipeOrMissing(work.Recipe!);
                bool confirmed = pack.Model.GetItemCount(recipe.CraftedItemId) > craftOutputCount;
                if (confirmed || now - work.Created >= 2400)
                {
                    snapshot = snapshot with { Reply = work.Id, Message = confirmed ? "制作完成" : "未确认制作结果，请检查背包。" };
                    crafting = null;
                    answered = true;
                }
            }
            if (changed || answered || now - last!.Updated >= 700)
            {
                // Retain the processed command ID even if publishing the response fails transiently.
                var oldPublished = last?.Updated ?? 0;
                last = snapshot with { Updated = oldPublished };
                CompanionBag.Write(path + ".json", snapshot);
                last = snapshot;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    string ApplyCommand(BagCommand request, BagSlot[] slots, SimpleInventory pack, SimpleInventory gear,
        SimpleInventory? secondary, ref BagSnapshot snapshot)
    {
        switch (request.Action)
        {
            case BagAction.Sort:
                SimpleInventoryManager.SortInventory(pack.Model.Id);
                return "已发送整理指令";
            case BagAction.Craft:
                if (request.Recipe == null || !recipes.Contains(request.Recipe)) return "随从尚未解锁这个配方。";
                var recipe = ItemRecipeDataBase.GetItemRecipeOrMissing(request.Recipe);
                craftOutputCount = pack.Model.GetItemCount(recipe.CraftedItemId);
                if (!ItemRecipeManager.TryCraftItem(pack, recipe, null)) return "制作失败，请检查材料和背包空间。";
                crafting = request;
                return "";
            case BagAction.SwitchWeapons:
                EquipmentManager.SwitchWeapons();
                break;
            case BagAction.Equipment:
                if (!Apply(request, slots, pack, gear, secondary))
                    return "装备未更改，请检查装备槽和背包空间。";
                break;
            default:
                return "随从不支持这个操作。";
        }
        var after = ReadSlots(pack, gear, secondary);
        bool changed = !slots.SequenceEqual(after);
        snapshot = snapshot with { Slots = after, Revision = snapshot.Revision + (changed ? 1 : 0) };
        if (request.Action == BagAction.SwitchWeapons) return changed ? "装备已切换" : "没有可切换的装备。";
        return ChangedAsRequested(request, slots, after) ? "装备已更新" : "装备未更改，请检查装备槽和背包空间。";
    }

    static BagSlot[] ReadSlots(SimpleInventory pack, SimpleInventory equipment, SimpleInventory? secondary)
    {
        var slots = new List<BagSlot>();
        AppendSlots(slots, pack, BagSection.Pack, null);
        AppendSlots(slots, equipment, BagSection.Equipment, EquipmentSimpleInventoryHelper.EquipmentSlotType);
        if (secondary != null)
            AppendSlots(slots, secondary, BagSection.Secondary, SecondaryEquipmentSimpleInventoryHelper.EquipmentSlotType);
        return slots.ToArray();
    }

    static void AppendSlots(List<BagSlot> slots, SimpleInventory inventory, BagSection section, EquipmentType[]? types)
    {
        var items = inventory.Model.InventorySlots;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (types == null && item == null) continue;
            int type = types == null ? (int)(item?.Data.Equippable?.EquipmentType ?? EquipmentType.Invalid)
                : i < types.Length ? (int)types[i] : 0;
            slots.Add(new BagSlot(section, i, item?.Id ?? Guid.Empty,
                item?.Data.Name.GetTranslation() ?? "", item?.StackCount ?? 0, type)
            { BaseItem = item?.BaseDataId ?? "", Tier = item?.Data.Tier, UsesLeft = item?.UsableInfo?.UsesLeft });
        }
    }

    static bool ChangedAsRequested(BagCommand command, BagSlot[] before, BagSlot[] after)
    {
        var source = Array.Find(before, s => s.Section == command.From && s.Index == command.Slot);
        if (source == null || source.Item != command.Item) return false;
        if (command.To == BagSection.Pack)
        {
            if (after.Any(s => s.Section == command.From && s.Index == command.Slot && s.Item == command.Item)) return false;
            if (after.Any(s => s.Section == BagSection.Pack && s.Item == command.Item)) return true;
            // LootItem may merge ammunition into several existing stacks, retiring its original instance id.
            if (source.BaseItem.Length == 0) return false;
            long PackCount(BagSlot[] slots) => slots.Where(s => s.Section == BagSection.Pack && s.BaseItem == source.BaseItem).Sum(s => (long)s.Count);
            return PackCount(after) - PackCount(before) == source.Count;
        }
        var target = Array.Find(after, s => s.Section == command.To && s.Index == command.Destination);
        if (target == null || target.Item == Guid.Empty) return false;
        if (target.Item == command.Item) return true;
        // Native stacking can preserve the destination stack's identity.
        var former = Array.Find(before, s => s.Section == target.Section && s.Index == target.Index);
        return former != null && former.Item == target.Item && target.Count > former.Count &&
            !after.Any(s => s.Section == source.Section && s.Index == source.Index &&
                s.Item == source.Item && s.Count >= source.Count);
    }

    static bool Apply(BagCommand request, BagSlot[] slots, SimpleInventory pack, SimpleInventory gear, SimpleInventory? secondary)
    {
        var from = Array.Find(slots, s => s.Section == request.From && s.Index == request.Slot && s.Item == request.Item);
        if (from == null || from.Item == Guid.Empty || from.EquipmentType == 0 || from.Section == BagSection.Trash) return false;
        if (from.Section == BagSection.Pack)
        {
            var to = Array.Find(slots, s => s.Section == request.To && s.Index == request.Destination);
            if (to == null || to.Section is not (BagSection.Equipment or BagSection.Secondary) ||
                to.EquipmentType != from.EquipmentType) return false;
            var equipment = to.Section == BagSection.Equipment ? gear : secondary;
            return equipment != null && EquipmentManager.TryEquipAndSwapAction(pack.Model.Id, from.Index, equipment.Model.Id, to.Index);
        }
        if (request.To != BagSection.Pack || request.Destination != -1) return false;
        var source = from.Section == BagSection.Equipment ? gear : secondary;
        return source != null && EquipmentManager.TryUnequipItem(source, pack, from.Index);
    }

    public void Clear()
    {
        if (address != null)
        {
            try
            {
                if (last != null && CompanionBag.Read<BagSnapshot>(address + ".json")?.Session == last.Session)
                {
                    File.Delete(address + ".json");
                    File.Delete(address + ".command");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        address = null;
        last = null;
        crafting = null;
    }
}
