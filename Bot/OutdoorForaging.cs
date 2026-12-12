using CandideServer.Entities;
using Microsoft.Xna.Framework;

namespace RomesteadBot;

sealed class OutdoorForaging(Harvester harvester, Navigator navigator, CharacterController character)
{
    const float Range = 24f;
    static readonly Dictionary<Guid, string> Resources = new()
    {
        [new("da6343e0-4bf0-417d-967b-115546d746c7")] = "wild_berries",
        [new("d8d94a2f-99f9-4fc3-8cb1-3ee6cccabffc")] = "wild_berries",
        [new("4fc6934f-b70b-4612-94eb-8c96d7620764")] = "grape_vine",
        [new("b853ded0-ba88-4ec5-9531-e64654c5a9f4")] = "axe_in_stump",
    };

    public static string? AvailableResource(ServerEntityModel entity)
        => entity.ControllerState is null or 0 && (entity.MaxHealth <= 0f || entity.Health > 0f)
            ? Resources.GetValueOrDefault(entity.BaseId)
            : null;

    public PlayOutcome Collect(PlayState state, ServerEntityModel target, CancellationToken cancellation)
    {
        string? resource = AvailableResource(target);
        if (resource == null) return PlayOutcome.Reject("当前目标没有可采集资源。");
        var (x, y) = navigator.Terrain.PixelToTile(target.Position.X, target.Position.Y);
        var center = new Vector2(target.Position.X, target.Position.Y);
        var currentPosition = new Vector2(character.Position.X, character.Position.Y);
        var options = new List<Vector2>();
        int tileSize = navigator.Terrain.TileSize;
        for (int row = y - 1; row <= y + 1; row++)
        for (int column = x - 1; column <= x + 1; column++)
        {
            var point = new Vector2((column + 0.5f) * tileSize, (row + 0.5f) * tileSize);
            if (state.Map.At(column, row) == '.' && Vector2.DistanceSquared(point, center) <= Range * Range)
                options.Add(point);
        }
        if (Vector2.DistanceSquared(currentPosition, center) > Range * Range
            && !options.OrderBy(point => Vector2.DistanceSquared(point, currentPosition))
                .Any(point => navigator.MoveTo(point.X, point.Y, maxIterations: 1, cancellation: cancellation)))
            return new PlayOutcome("unreachable", "未找到能接近采集目标的地格。");

        var position = character.Position;
        if (Vector2.DistanceSquared(new Vector2(position.X, position.Y), center) > Range * Range
            || !character.ConfirmPosition(position.X, position.Y, 4f, 1500, cancellation))
            return PlayOutcome.Unknown("未确认角色已靠近采集目标。");

        var (cx, cy) = navigator.Terrain.PixelToChunk(target.Position.X, target.Position.Y);
        var fresh = navigator.RefreshChunk(cx, cy, cancellation: cancellation);
        var entity = fresh?.Entities?.FirstOrDefault(entry => entry?.Id == target.Id && entry.WorldId == state.WorldId);
        if (entity == null || entity.BaseId != target.BaseId || AvailableResource(entity) != resource
            || Vector2.DistanceSquared(new Vector2(position.X, position.Y), new Vector2(entity.Position.X, entity.Position.Y)) > Range * Range
            || MathF.Abs(position.Z - entity.Position.Z) > 16f)
            return PlayOutcome.Reject("刷新地块后未确认目标仍可采且处于交互范围内。");

        harvester.Interact(entity, cancellation: cancellation);
        var after = navigator.RefreshChunk(cx, cy, cancellation: cancellation);
        return after?.Entities?.Any(entry => entry?.Id == entity.Id && entry.WorldId == state.WorldId
                && entry.BaseId == target.BaseId && entry.ControllerState == 1) == true
            ? PlayOutcome.Complete($"已确认采集 {resource}。请检查背包和地面掉落物。")
            : PlayOutcome.Unknown("已交互，尚未确认目标状态变化。");
    }
}
