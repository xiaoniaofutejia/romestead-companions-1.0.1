using CandideServer.Entities;
using Microsoft.Xna.Framework;
using Shared;

namespace RomesteadBot;

sealed class TimberPlacement(BotClient client, Navigator navigator, CharacterController character, EntityCarrying carrying)
{
    const float LiftRange = 20f;
    const float StumpRadius = 8f;
    static readonly Vector2[] Directions = [Vector2.UnitX, Vector2.UnitY, -Vector2.UnitX, -Vector2.UnitY];
    static readonly Lazy<Vector2> DropOffset = new(ReadDropOffset);

    public static bool EmptyStump(ServerEntityModel entity) => entity.BaseId == EntityIds.TreeEntityGuid
        && entity.ControllerState == 2;

    public static bool AvailableLog(ServerEntityModel entity) => entity.BaseId == EntityIds.LumberResourceEntityGuid
        && !entity.CarrierEntityId.HasValue && !entity.IsThrown;

    public static Guid? LoadOnStump(ServerEntityModel entity) => entity.BaseId == EntityIds.TreeEntityGuid
        && entity.ControllerState == 3 && Guid.TryParse(entity.Parameters?.GetValueOrDefault("eos"), out var id) ? id : null;

    public PlayOutcome Stage(PlayState state, ServerEntityModel stump, ServerEntityModel log, CancellationToken cancellation)
    {
        Vector2 dropOffset;
        try { dropOffset = DropOffset.Value; }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return PlayOutcome.Reject("无法确认原版角色和原木的摆放尺寸。");
        }
        Vector2 logPoint = new(log.Position.X, log.Position.Y);
        Vector2 stumpPoint = new(stump.Position.X, stump.Position.Y);
        var liftSite = Directions.Select(direction => logPoint + direction * 12f)
            .Where(site => Walkable(state.Map, site))
            .OrderBy(site => Vector2.DistanceSquared(site, new Vector2(character.Position.X, character.Position.Y)))
            .Select(site => (Vector2?)site).FirstOrDefault();
        var release = Directions.Select(direction =>
            {
                var offset = direction * dropOffset;
                var landing = stumpPoint - direction * StumpRadius;
                return (site: landing - offset, offset, direction);
            })
            .Where(candidate => Walkable(state.Map, candidate.site))
            .OrderBy(candidate => Vector2.DistanceSquared(candidate.site, logPoint)).FirstOrDefault();
        if (liftSite == null || release.direction == Vector2.Zero)
            return PlayOutcome.Reject("原木或树桩旁没有可走到的搬运位置。");
        if (!navigator.MoveTo(liftSite.Value.X, liftSite.Value.Y, maxIterations: 1, cancellation: cancellation))
            return new PlayOutcome("unreachable", "无法走到原木旁。");
        if (!ConfirmPosition(cancellation)) return PlayOutcome.Unknown("尚未确认抵达原木旁。");

        var chunks = new[] { Chunk(stump.Position), Chunk(log.Position), Chunk(character.Position) }.Distinct().ToArray();
        var fresh = ReadEntities();
        var realLog = fresh.FirstOrDefault(entity => entity.Id == log.Id && AvailableLog(entity));
        if (realLog == null || Vector3.DistanceSquared(realLog.Position, character.Position) > LiftRange * LiftRange
            || fresh.Any(entity => LoadOnStump(entity) == log.Id)
            || !fresh.Any(entity => entity.Id == stump.Id && EmptyStump(entity)))
            return PlayOutcome.Reject("靠近后未确认可搬运的原木和空树桩。");

        bool released = false;
        try
        {
            if (carrying.Lift(realLog.Id, cancellation)?.Fail != false)
                return PlayOutcome.Unknown("未收到拿起原木的确认。");
            client.Pump(450, cancellation);
            if (!ReadEntities().Any(entity => carrying.Owns(entity, realLog.Id, state.WorldId)))
                return PlayOutcome.Unknown("地块未确认由本角色搬运原木。");

            if (!carrying.CarryTo(release.site, cancellation))
                return new PlayOutcome("unreachable", "搬起原木后无法抵达树桩旁。");
            character.Direction = MathF.Atan2(release.direction.Y, release.direction.X);
            if (!ConfirmPosition(cancellation)) return PlayOutcome.Unknown("未确认抵达树桩旁。");

            var position = character.Position;
            var landing = position + new Vector3(release.offset, 0);
            fresh = ReadEntities(Chunk(position));
            var realStump = fresh.FirstOrDefault(entity => entity.Id == stump.Id && EmptyStump(entity));
            if (realStump == null || MathF.Abs(landing.Z - realStump.Position.Z) > 4f
                || Vector3.DistanceSquared(landing, realStump.Position) > (StumpRadius + 2f) * (StumpRadius + 2f)
                || !fresh.Any(entity => carrying.Owns(entity, realLog.Id, state.WorldId)))
                return PlayOutcome.Reject("放下前未确认原木和树桩在正常交互距离内。");

            cancellation.ThrowIfCancellationRequested();
            carrying.Release(landing);
            released = true;
            client.Pump(750, cancellation);
            var updated = ReadEntities(Chunk(position));
            bool matched = updated.Any(entity => entity.Id == stump.Id && LoadOnStump(entity) == realLog.Id);
            return matched ? PlayOutcome.Complete("游戏确认本次搬运的原木已放上树桩。")
                : PlayOutcome.Unknown("已放下原木，游戏尚未确认原木在树桩上。");
        }
        finally
        {
            if (!released) carrying.Release();
        }

        ServerEntityModel[] ReadEntities(params (int, int)[] extra) => navigator.RefreshChunks(chunks.Concat(extra).Distinct(), 2500, cancellation)
            .SelectMany(chunk => chunk.Entities ?? []).Where(entity => entity != null && entity.WorldId == state.WorldId).ToArray();
    }

    bool ConfirmPosition(CancellationToken cancellation)
        => character.ConfirmPosition(character.Position.X, character.Position.Y, 3f, 1500, cancellation);

    bool Walkable(PlayMap map, Vector2 point)
    {
        var (x, y) = navigator.Terrain.PixelToTile(point.X, point.Y);
        return map.At(x, y) == '.';
    }

    (int, int) Chunk(Vector3 point) => navigator.Terrain.PixelToChunk(point.X, point.Y);

    static Vector2 ReadDropOffset()
    {
        var player = MaterialThrowing.ReadStockEntity("player/player.cdx", EntityIds.PlayerBaseEntityGuid).CollisionComponent[0].Shape;
        var log = MaterialThrowing.ReadStockEntity("resources/resource_lumber.cdx", EntityIds.LumberResourceEntityGuid);
        var trunk = log.CollisionComponent[0].Shape;
        if (player == null || trunk == null || !log.Movable[0].Carriable)
            throw new InvalidDataException("原版资产未提供可搬运原木所需的碰撞参数。");
        return new Vector2(player.BoundingBox.Width + trunk.BoundingBox.Width,
            player.BoundingBox.Height + trunk.BoundingBox.Height) / 2f;
    }
}
