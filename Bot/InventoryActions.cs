using CandideCreator.Shared.Serialization;
using CandideServer.ServerServices;
using CandideServer.MessageModels.Inventories;
using Shared.Data;
using Shared.Inventory.DeltaModels;
using Shared.Models.Items;

namespace RomesteadBot;

/// <summary>Verified inventory operations for the signed-in test character.</summary>
sealed class InventoryActions(BotClient client, CandideReflection reflection, Looter looter,
    Navigator navigator, CharacterController character, Guid inventoryId)
{
    public static bool ResolveEquipmentData(SharedInventoryModel? gear)
    {
        if (gear?.InventorySlots == null || gear.SlotsFilter?.Length != gear.InventorySlots.Length
            || gear.InventoryType is not (InventoryType.Equipment or InventoryType.SecondaryEquipment))
            return false;
        return gear.InventorySlots.All(item => item == null || ResolveItemData(item) != null);
    }

    static ItemData? ResolveItemData(ItemInstanceModel item)
    {
        if (item.Data != null) return item.Data;
        if (ItemDataBase.GetItemDataOrNull(item.BaseDataId) == null) return null;

        // The game omits derived stats from inventory snapshots. Preserve persisted usage when rebuilding them.
        var usage = item.UsableInfo;
        try
        {
            item.CalculateStats();
            return item.Data;
        }
        finally
        {
            item.UsableInfo = usage;
        }
    }

    public PlayOutcome Equip(string itemId, Guid equipmentId, CancellationToken cancellation)
    {
        var bag = looter.GetInventory(inventoryId, cancellation: cancellation);
        var gear = looter.GetInventory(equipmentId, cancellation: cancellation);
        if (bag?.InventorySlots == null || !ResolveEquipmentData(gear))
            return PlayOutcome.Unknown("当前背包或装备栏不可读。");

        int source = Array.FindIndex(bag.InventorySlots, slot => slot?.BaseDataId == itemId && slot.StackCount > 0);
        if (source < 0) return PlayOutcome.Reject("背包刷新后未发现该物品。");
        var item = bag.InventorySlots[source]!;
        var data = ResolveItemData(item);
        if (data?.Equippable == null) return PlayOutcome.Reject("该物品没有装备属性。");
        if (item.InventoryId is Guid owner && owner != inventoryId)
            return PlayOutcome.Reject("无法确认该物品属于角色背包。");

        int destination = Enumerable.Range(0, gear.InventorySlots.Length)
            .Where(slot => gear.SlotsFilter![slot] != SlotsFilter.None && gear.SlotAcceptsItemData(data, slot))
            .OrderBy(slot => gear.InventorySlots[slot] != null)
            .FirstOrDefault(-1);
        if (destination < 0) return PlayOutcome.Reject("没有兼容的装备槽。");

        var previous = gear.InventorySlots[destination];
        if (previous?.BaseDataId == itemId) return PlayOutcome.Reject("该类物品已装备。");

        cancellation.ThrowIfCancellationRequested();
        var swap = new InventoryApplyDeltaMessage
        {
            Action = DeltaAction.SwapItemPositions(bag, source, gear, destination),
        };
        client.Send(MessageCodec.BuildEvent(reflection, "inventory-apply-delta", swap));
        client.Pump(300, cancellation);

        var updatedBag = looter.GetInventory(inventoryId, cancellation: cancellation)?.InventorySlots;
        var updatedGear = looter.GetInventory(equipmentId, cancellation: cancellation)?.InventorySlots;
        if (updatedBag == null || updatedGear == null || source >= updatedBag.Length || destination >= updatedGear.Length
            || updatedGear[destination]?.Id != item.Id || updatedBag[source]?.Id != previous?.Id)
            return PlayOutcome.Unknown("未同时确认装备槽与背包的交换结果。");

        return PlayOutcome.Complete($"已确认装备 {itemId}。", itemId);
    }

    public PlayOutcome DropStack(string itemId, CancellationToken cancellation)
    {
        if (!SaveIo.IsIsolatedRoot) return PlayOutcome.Reject("放下物品需要独立测试档。");
        var before = looter.GetInventory(inventoryId, cancellation: cancellation);
        var stack = before?.InventorySlots?.Where(slot => slot?.BaseDataId == itemId && slot.StackCount > 0)
            .OrderBy(slot => slot!.StackCount).FirstOrDefault();
        if (stack == null || (stack.InventoryId is Guid owner && owner != inventoryId))
            return PlayOutcome.Reject("没有确认属于当前角色的物品堆叠。");

        var position = character.Position;
        if (!character.ConfirmPosition(position.X, position.Y, 4f, 1500, cancellation))
            return PlayOutcome.Unknown("放下物品前未确认角色位置。");

        cancellation.ThrowIfCancellationRequested();
        var request = new DropItemMessage
        {
            InventoryId = inventoryId,
            ItemInstanceId = stack.Id,
            DropAmount = stack.StackCount,
            Direction = MathF.Round(character.Direction / (MathF.PI / 4f)) * (MathF.PI / 4f),
        };
        client.Send(MessageCodec.BuildEvent(reflection, "inventory-drop-item", request));
        client.Pump(350, cancellation);

        var after = looter.GetInventory(inventoryId, cancellation: cancellation);
        if (after?.InventorySlots == null || after.InventorySlots.Any(slot => slot?.Id == stack.Id))
            return PlayOutcome.Unknown("未确认所选堆叠从背包移出。");

        var (cx, cy) = navigator.Terrain.PixelToChunk(position.X, position.Y);
        var surrounding = from y in Enumerable.Range(cy - 1, 3)
                          from x in Enumerable.Range(cx - 1, 3)
                          select (x, y);
        var chunks = navigator.RefreshChunks(surrounding, 2500, cancellation);
        if (!chunks.Any(chunk => chunk.WorldItems?.Any(item => item?.ItemInstanceId == stack.Id
            && item.DataId == itemId && item.StackCount == stack.StackCount) == true))
            return PlayOutcome.Unknown("背包已更新，尚未在地面确认所选堆叠。");

        return PlayOutcome.Complete($"已确认放下 {itemId} × {stack.StackCount}。");
    }
}

