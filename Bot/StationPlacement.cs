using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels.Constructions;
using CandideServer.MessageModels.Chunks;
using CandideServer.Entities;
using Microsoft.Xna.Framework;
using Shared.Combat.Spells.Parameters;
using Shared.Data;
using Shared.Models;
using Shared.Models.Construction;
using Shared.Models.Items;

namespace RomesteadBot;

/// <summary>Places a carried station through the game's normal item placement.</summary>
sealed class StationPlacement(BotClient client, CandideReflection reflection, Looter looter, Navigator navigator,
    CharacterController character, Guid inventoryId, Guid worldId, Point worldSize)
{
    static readonly string[] StationItems = ["placeable:campfire", "placeable:workbench"];
    static readonly Lazy<Dictionary<Guid, string>> StationIds = new(() => StationItems
        .Select(item => (Item: item, Station: Find(item))).Where(entry => entry.Station != null)
        .ToDictionary(entry => entry.Station!.BaseId, entry => entry.Item));

    sealed record Station(ConstructionModel Construction, Guid BaseId, int Range);

    static Station? Find(string item)
    {
        if (!StationItems.Contains(item)) return null;
        var data = ItemDataBase.GetItemDataOrNull(item);
        if (data?.Usable?.SpellTypeArgs is not PlaceConstructionSpellArgs args) return null;

        var construction = ConstructionDataBase.GetConstructionOrNull(args.ConstructionId);
        if (construction?.Type != ConstructionType.Entity || construction.RequiresTown
            || construction.ConstructionSpaceInfo.Areas.Length != 1 || !Guid.TryParse(construction.SpawnedId, out var baseId))
            return null;
        return new Station(construction, baseId, args.MaxPlacementDistance);
    }

    public static string? Identify(ServerEntityModel entity)
        => StationIds.Value.GetValueOrDefault(entity.BaseId);

    public static bool IsStationItem(string item) => StationItems.Contains(item, StringComparer.Ordinal);

    public static PlayPlaceable[] Read(SharedInventoryModel? inventory)
    {
        if (inventory?.InventorySlots == null) return [];
        return StationItems.Select(item => (item, station: Find(item), count: Count(inventory, item)))
            .Where(entry => entry.station != null && entry.count > 0)
            .Select(entry =>
            {
                var station = entry.station!;
                var area = station.Construction.ConstructionSpaceInfo.GetMainArea.TileBounds;
                return new PlayPlaceable(entry.item, station.Construction.Id, entry.count, area.Width, area.Height, station.Range);
            }).ToArray();
    }

    public bool Confirm(PlayFacility facility, CancellationToken cancellation)
    {
        if (facility.Id == Guid.Empty || Find(facility.Item) is not Station station) return false;
        if (facility.X < 0 || facility.Y < 0 || facility.X >= worldSize.X || facility.Y >= worldSize.Y)
            return false;
        var bounds = station.Construction.ConstructionSpaceInfo.GetMainArea.TileBounds;
        bounds.Offset(facility.X, facility.Y);
        if (bounds.Left < 0 || bounds.Top < 0 || bounds.Right > worldSize.X || bounds.Bottom > worldSize.Y)
            return false;
        var fresh = navigator.RefreshChunks(AreaChunks(bounds), 2500, cancellation);
        return ContainsFacility(fresh, facility.Id, station.BaseId, bounds);
    }

    public PlayOutcome Place(PlayState state, string itemId, int x, int y, CancellationToken cancellation)
    {
        if (!state.Placeables.Any(entry => entry.Item == itemId) || Find(itemId) is not Station station)
            return PlayOutcome.Reject("当前背包未观测到可放置的工作台或篝火。");
        if (state.Map.At(x, y) != '.') return PlayOutcome.Reject("放置位置必须是本次观测中的空地。");

        var bounds = station.Construction.ConstructionSpaceInfo.GetMainArea.TileBounds;
        bounds.Offset(x, y);
        if (bounds.Left < 0 || bounds.Top < 0 || bounds.Right > worldSize.X || bounds.Bottom > worldSize.Y)
            return PlayOutcome.Reject("设施超出地图边界。");
        int size = navigator.Terrain.TileSize;
        var pixels = new Rectangle(bounds.X * size, bounds.Y * size, bounds.Width * size, bounds.Height * size);
        var player = new Vector2(character.Position.X, character.Position.Y);
        if (Vector2.DistanceSquared(player, new Vector2(pixels.Center.X, pixels.Center.Y)) > Math.Pow(station.Range * size, 2))
            return PlayOutcome.Reject("先移动到设施的放置范围内。");

        int chunkSize = navigator.ChunkSize;
        var tiles = AreaChunks(bounds).ToArray();
        var fresh = navigator.RefreshChunks(tiles, 2500, cancellation);
        if (fresh.Count != tiles.Length) return PlayOutcome.Reject("放置区域的地块刷新不完整。");
        var terrain = new Terrain(chunkSize, worldSize);
        foreach (var chunk in fresh) terrain.Store(chunk);
        for (int row = bounds.Top; row < bounds.Bottom; row++)
        for (int column = bounds.Left; column < bounds.Right; column++)
        {
            if (terrain.GetTile(column, row)?.Structure != WorldTile.StructureType.None)
                return PlayOutcome.Reject("设施占地已有地形或结构。");
        }

        pixels.Inflate(8, 8);
        if (Occupied(fresh, pixels, player))
            return PlayOutcome.Reject("设施占地有角色、实体、掉落物或种植物。");

        var inventory = looter.GetInventory(inventoryId, cancellation: cancellation);
        var item = inventory?.InventorySlots?.FirstOrDefault(slot => slot?.BaseDataId == itemId && slot.StackCount > 0);
        if (inventory == null || item == null || (item.InventoryId is Guid ownerInventory && ownerInventory != inventoryId))
            return PlayOutcome.Reject("背包刷新后未确认此设施物品。");

        cancellation.ThrowIfCancellationRequested();
        Guid entityId = Guid.NewGuid();
        var request = new GetPlaceConstructionRequest
        {
            ItemInstanceId = item.Id,
            TilePosition = new Point(x, y),
            EntityId = entityId,
            TownId = null,
        };
        bool responseSeen = false;
        ushort requestId = client.ReserveRequestId();
        void HandleReply(ushort id, byte[] payload, bool compressed)
        {
            if (id == requestId) responseSeen = true;
        }

        client.OnResponse += HandleReply;
        try
        {
            client.Send(MessageCodec.BuildGetRequest(reflection, requestId, "get-place-construction", request));
            client.PumpUntil(() => responseSeen, 1500, cancellation);
        }
        finally
        {
            client.OnResponse -= HandleReply;
        }

        var afterChunks = navigator.RefreshChunks(tiles, 2500, cancellation);
        var after = looter.GetInventory(inventoryId, cancellation: cancellation);
        bool placed = ContainsFacility(afterChunks, entityId, station.BaseId);
        if (placed && after?.InventorySlots != null && Count(after, itemId) == Count(inventory, itemId) - 1)
            return PlayOutcome.Complete($"已确认放置 {station.Construction.Id}，消耗一件设施物品。", itemId, entityId);

        return PlayOutcome.Unknown("未同时确认设施出现和库存扣除。");
    }

    IEnumerable<(int x, int y)> AreaChunks(Rectangle bounds)
    {
        int size = navigator.ChunkSize;
        // 邻接地块也可能有靠近设施边缘的实体。
        for (int y = Math.Max(0, bounds.Top - 1) / size; y <= Math.Min(worldSize.Y - 1, bounds.Bottom) / size; y++)
        for (int x = Math.Max(0, bounds.Left - 1) / size; x <= Math.Min(worldSize.X - 1, bounds.Right) / size; x++)
            yield return (x, y);
    }

    bool ContainsFacility(IEnumerable<ChunkDataMessage> chunks, Guid id, Guid baseId, Rectangle? site = null)
        => chunks.Any(chunk => chunk.Entities?.Any(entity => entity?.Id == id && entity.WorldId == worldId
            && entity.BaseId == baseId && (site is not Rectangle bounds || InBounds(entity.Position, bounds))) == true);

    bool InBounds(Vector3 position, Rectangle bounds)
    {
        var (x, y) = navigator.Terrain.PixelToTile(position.X, position.Y);
        return bounds.Contains(x, y);
    }

    static int Count(SharedInventoryModel inventory, string itemId)
        => inventory.InventorySlots?.Where(slot => slot?.BaseDataId == itemId).Sum(slot => slot!.StackCount) ?? 0;

    static bool Occupied(IEnumerable<ChunkDataMessage> chunks, Rectangle bounds, Vector2 player)
    {
        if (bounds.Contains(player)) return true;
        return chunks.Any(chunk =>
            chunk.Entities?.Any(entity => entity != null && bounds.Contains(entity.Position.X, entity.Position.Y)) == true
            || chunk.WorldItems?.Any(item => item != null && bounds.Contains(item.Position.X, item.Position.Y)) == true
            || chunk.Crops?.Any(crop => crop != null && bounds.Contains(crop.TilePosition.X * 16 + 8, crop.TilePosition.Y * 16 + 8)) == true);
    }
}

