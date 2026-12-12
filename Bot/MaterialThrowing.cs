using CandideCreator.Shared.Helpers;
using CandideCreator.Shared.Models;
using CandideCreator.Shared.Serialization;
using CandideServer.Entities;
using CandideServer.Entities.Serialization;
using CandideServer.MessageModels.PlayerCharacters.ComplexActions;
using Microsoft.Xna.Framework;
using Shared;
using Shared.Combat;
using Shared.Entity;
using Shared.Entity.Components;
using Shared.Helpers;
using Shared.Models.Spells;

namespace RomesteadBot;

sealed class MaterialThrowing(BotClient client, CandideReflection reflection, Navigator navigator,
    CharacterController character, EntityCarrying carrying)
{
    const float DropRadius = 96f;
    const float LiftRange = 20f;
    const float ThrowSpeed = 240f;
    static readonly Guid LargeRock = new("d411b526-8cc7-438f-accf-d34c7cf3e51c");
    static readonly Guid SmallRock = new("0888f90d-bfd5-47c2-bfa7-f949bb1170c6");
    static readonly Lazy<StockGeometry> Geometry = new(ReadStockGeometry);
    ushort _castId;

    public enum Resource { FlintShard, WoodStick }
    sealed record StockGeometry(Movable Flint, Dictionary<Guid, float> AimHeight);
    public sealed record Option(ServerEntityModel Flint, ServerEntityModel ImpactTarget, Vector2 LiftAt, Vector2 Launch, Resource Product)
    {
        public string Item => Product == Resource.FlintShard ? "material:flint_shard" : "material:wood_stick";
    }

    public static bool RawFlint(ServerEntityModel entity) => entity.BaseId == EntityIds.FlintEntityGuid
        && entity.ControllerState is null or 0 && !entity.CarrierEntityId.HasValue && !entity.IsThrown;

    static bool IsTarget(ServerEntityModel entity, Resource product) => !entity.CarrierEntityId.HasValue
        && !entity.IsThrown && (entity.MaxHealth <= 0 || entity.Health > 0)
        && (product == Resource.FlintShard
            ? entity.BaseId == LargeRock || entity.BaseId == SmallRock
            : entity.BaseId == EntityIds.TreeEntityGuid && entity.ControllerState is null or -1
                && entity.Parameters?.GetValueOrDefault("stub")?.Equals("true", StringComparison.OrdinalIgnoreCase) != true);

    public Option? Choose(ServerEntityModel flint, IEnumerable<ServerEntityModel> nearby, PlayMap map, Vector3 player,
        Resource product)
    {
        var (x, y) = navigator.Terrain.PixelToTile(flint.Position.X, flint.Position.Y);
        int tileSize = navigator.Terrain.TileSize;
        var liftSites = new List<Vector2>();
        for (int row = y - 1; row <= y + 1; row++)
        for (int column = x - 1; column <= x + 1; column++)
        {
            var point = Center(column, row, tileSize);
            if (map.At(column, row) == '.' && InRange(new Vector3(point, flint.Position.Z), flint.Position, LiftRange))
                liftSites.Add(point);
        }
        if (liftSites.Count == 0) return null;

        var candidates = new List<Option>();
        foreach (var target in nearby.Where(entity => IsTarget(entity, product) && InRange(flint.Position, entity.Position, 125f)))
        {
            var (targetX, targetY) = navigator.Terrain.PixelToTile(target.Position.X, target.Position.Y);
            for (int row = targetY - 4; row <= targetY + 4; row++)
            for (int column = targetX - 4; column <= targetX + 4; column++)
            {
                if (map.At(column, row) != '.') continue;
                var point = Center(column, row, tileSize);
                if (!HasThrowLane(map, new Vector3(point, flint.Position.Z), target.Position)) continue;

                foreach (var lift in liftSites) candidates.Add(new Option(flint, target, lift, point, product));
            }
        }
        return candidates.OrderBy(option => product == Resource.WoodStick
                && option.ImpactTarget.Parameters?.GetValueOrDefault("stick_dropped")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
            .ThenBy(option => Vector2.Distance(option.LiftAt, new Vector2(player.X, player.Y))
                + Vector2.Distance(option.LiftAt, option.Launch))
            .ThenBy(option => Vector3.DistanceSquared(new Vector3(option.Launch, option.Flint.Position.Z), option.ImpactTarget.Position))
            .FirstOrDefault();
    }

    static Vector2 Center(int x, int y, int tileSize) => new((x + .5f) * tileSize, (y + .5f) * tileSize);

    bool HasThrowLane(PlayMap map, Vector3 start, Vector3 end)
    {
        Vector2 delta = new(end.X - start.X, end.Y - start.Y);
        float length = delta.Length();
        if (length is < 30 or > 58 || MathF.Abs(start.Z - end.Z) > 16) return false;
        var direction = delta / length;
        for (float distance = 8; distance < length; distance += 8)
        {
            var (x, y) = navigator.Terrain.PixelToTile(start.X + direction.X * distance, start.Y + direction.Y * distance);
            if (map.At(x, y) != '.' && (length - distance > 18 || map.At(x, y) == '?')) return false;
        }
        return true;
    }

    public PlayOutcome Gather(PlayState state, Option option, Func<int?> ownMaterialCount, CancellationToken cancellation)
    {
        StockGeometry stock;
        try { stock = Geometry.Value; }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return PlayOutcome.Reject("无法确认当前游戏资源文件的原版燧石与投掷参数。");
        }
        if (!navigator.MoveTo(option.LiftAt.X, option.LiftAt.Y, maxIterations: 1, cancellation: cancellation))
            return new PlayOutcome("unreachable", "没有抵达可拿起燧石的位置。");

        var position = character.Position;
        if (!character.ConfirmPosition(position.X, position.Y, 4f, 1500, cancellation))
            return PlayOutcome.Unknown("未确认角色抵达燧石旁。");

        var locations = DropChunks(option.ImpactTarget.Position).Append(Chunk(option.Flint.Position)).Distinct().ToArray();
        var fresh = navigator.RefreshChunks(locations, 2500, cancellation);
        var raw = fresh.SelectMany(chunk => chunk.Entities ?? []).FirstOrDefault(entity => entity?.Id == option.Flint.Id
            && entity.WorldId == state.WorldId && RawFlint(entity));
        var target = fresh.SelectMany(chunk => chunk.Entities ?? []).FirstOrDefault(entity => entity?.Id == option.ImpactTarget.Id
            && entity.WorldId == state.WorldId && IsTarget(entity, option.Product));
        if (raw == null || target == null || !InRange(position, raw.Position, LiftRange)
            || !HasThrowLane(state.Map, new Vector3(option.Launch, raw.Position.Z), target.Position))
            return PlayOutcome.Reject("未在新地块中确认可拿起的燧石和有效的投掷目标。");

        var beforeDrops = fresh.SelectMany(chunk => chunk.WorldItems ?? []).Where(item => item != null)
            .Select(item => item.Id).ToHashSet();
        int? before = ownMaterialCount();
        if (before == null) return PlayOutcome.Unknown("背包不可读，未拿起燧石。");

        var attack = new AttackSpellArgs
        {
            BaseMinDamage = stock.Flint.Damage, BaseMaxDamage = stock.Flint.Damage, DamageMultiplier = 1f,
            AttackType = AttackType.Throwing, CanCrit = true, MaxTargets = 999, CanKnockback = true,
            BaseKnockback = 60f, DamageVfx = stock.Flint.DamageVfxType
        };
        var spell = SharedSpellHelper.CreateSpellArgs("throw_object", null, attack, null, ref _castId);
        if (spell == null) return PlayOutcome.Reject("当前游戏未加载原版投掷动作。");

        cancellation.ThrowIfCancellationRequested();
        bool thrown = false;
        try
        {
            var attached = carrying.Lift(raw.Id, cancellation);
            if (attached?.Fail != false) return PlayOutcome.Unknown("未收到拿起燧石的确认。");
            client.Pump(450, cancellation);
            var (cx, cy) = Chunk(raw.Position);
            var actual = navigator.RefreshChunk(cx, cy, cancellation: cancellation);
            if (actual?.Entities?.Any(entity => carrying.Owns(entity, raw.Id, state.WorldId)) != true)
                return PlayOutcome.Unknown("地块未确认燧石由本角色拿起。");

            if (!carrying.CarryTo(option.Launch, cancellation))
                return new PlayOutcome("unreachable", "拿起燧石后未抵达投掷位置。");

            position = character.Position;
            if (!character.ConfirmPosition(position.X, position.Y, 4f, 1500, cancellation))
                return PlayOutcome.Unknown("投掷前未确认角色位置。");
            var ready = navigator.RefreshChunks(locations.Append(Chunk(position)), 2500, cancellation);
            var entities = ready.SelectMany(chunk => chunk.Entities ?? []).ToArray();
            target = entities.FirstOrDefault(entity => entity?.Id == option.ImpactTarget.Id && entity.WorldId == state.WorldId
                && IsTarget(entity, option.Product));
            if (target == null || !HasThrowLane(state.Map, position, target.Position)
                || !entities.Any(entity => carrying.Owns(entity, raw.Id, state.WorldId)))
                return PlayOutcome.Reject("投掷前未确认携带状态和目标位置。");

            var start = position + new Vector3(0, 0, 24f);
            var velocity = ThrowVelocity(start, target.Position, stock.AimHeight[target.BaseId]);
            if (!float.IsFinite(velocity.Z) || velocity.Z is < -120f or > 32f || velocity.LengthSquared() < 1f)
                return PlayOutcome.Reject("这个位置没有可用的原版投掷轨迹。");

            cancellation.ThrowIfCancellationRequested();
            character.Direction = MathF.Atan2(velocity.Y, velocity.X);
            var request = new PlayerThrowMessage
            {
                TargetEntityId = raw.Id, CastSpellArgs = spell, ThrowStartPosition = start,
                Velocity = velocity, KillWhenThrownHit = stock.Flint.KillWhenThrown, ActionId = 17
            };
            Console.WriteLine($"[采集] 从 {start} 朝 {target.Position} 投掷燧石，预期材料 {option.Item}。");
            client.Send(MessageCodec.BuildEvent(reflection, "player-throw", request));
            thrown = true;
        }
        finally
        {
            if (!thrown) carrying.Release();
        }

        client.Pump(900, cancellation);
        var updated = navigator.RefreshChunks(locations, 2500, cancellation);
        bool newMaterial = updated.SelectMany(chunk => chunk.WorldItems ?? []).Any(item => item != null && item.DataId == option.Item
            && !beforeDrops.Contains(item.Id) && InRange(item.Position, target.Position, DropRadius));
        return newMaterial || ownMaterialCount() > before
            ? PlayOutcome.Complete($"已确认投掷后产生 {option.Item}。", option.Item)
            : PlayOutcome.Unknown($"已投掷燧石，尚未确认产生 {option.Item}。");
    }

    static Vector3 ThrowVelocity(Vector3 start, Vector3 target, float aimHeight)
    {
        var (velocity, _) = ThrowHelper.CalculateThrow(target, Vector3.Zero, start, aimHeight, ThrowSpeed, 1f, 320f);
        // The stock controller keeps the shallow release pitch when aim assist would throw too high.
        if (velocity.Z > 32f) velocity.Z = ThrowSpeed * .05f;
        return velocity;
    }

    (int cx, int cy) Chunk(Vector3 point) => navigator.Terrain.PixelToChunk(point.X, point.Y);

    IEnumerable<(int cx, int cy)> DropChunks(Vector3 target)
    {
        var (minX, minY) = Chunk(target - new Vector3(DropRadius, DropRadius, 0));
        var (maxX, maxY) = Chunk(target + new Vector3(DropRadius, DropRadius, 0));
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
            yield return (x, y);
    }

    static bool InRange(Vector3 from, Vector3 to, float range) => Vector3.DistanceSquared(from, to) <= range * range;

    internal static EntitySystem ReadStockEntity(string path, Guid expected)
    {
        var assets = new CandideReflection();
        assets.Register(typeof(EntitySystem).Assembly);
        assets.Register(new ServerEntityWrapperSerializer());
        assets.Register(new ServerControllerTypeHandler(1));
        assets.Configure<BaseDoodad>().SetExtraDataType<EntitySystem>();

        using var stream = File.OpenRead(Path.Combine(SaveIo.GameDir, "Content", "db", "doodads", path));
        var reader = new CandideDeserializer(null, null);
        // Headless deserialization creates no graphics resources for BaseDoodad to release.
        var doodad = reader.Deserialize<BaseDoodad>(assets, stream, leaveOpen: true);
        if (doodad?.Guid != expected || reader.GetExtraData(doodad) is not EntitySystem data)
            throw new InvalidDataException("原版实体数据与资源标识不匹配。");
        return data;
    }

    static StockGeometry ReadStockGeometry()
    {
        var flint = ReadStockEntity("resources/flint.cdx", EntityIds.FlintEntityGuid).Movable[0];
        if (!flint.Carriable || flint.Damage == null) throw new InvalidDataException("燧石缺少原版可携带属性。");
        var heights = new Dictionary<Guid, float>();
        foreach (var (id, path) in new[] { (LargeRock, "rock_round_big"), (SmallRock, "rock_round_small") })
        {
            var data = ReadStockEntity($"nature/destructibles/{path}.cdx", id);
            if (data.General[0].Material != Material.Stone || data.CollisionComponent[0].Shape is not { } shape)
                throw new InvalidDataException("岩石缺少原版石材碰撞属性。");
            heights[id] = shape.Height3D / 2f;
        }
        var tree = ReadStockEntity("nature/destructibles/tree.cdx", EntityIds.TreeEntityGuid).CollisionComponent[0].Shape;
        if (tree == null) throw new InvalidDataException("原版树木缺少碰撞数据。");
        heights[EntityIds.TreeEntityGuid] = tree.Height3D / 2f;
        return new StockGeometry(flint, heights);
    }
}
