using System;
using System.Collections.Generic;
using System.Diagnostics;
using Candide.GameModels;
using Candide.World;
using CandideCreator.Shared.Collision;
using Microsoft.Xna.Framework;
using Shared.Data;
using Shared.Entity;

namespace RomesteadGuard;

internal static class GuardNavigation
{
    static readonly Point[] Steps = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1),
        new(1, 1), new(1, -1), new(-1, 1), new(-1, -1) };
    static Vector2 waypoint, lastGoal;
    static Guid lastActor, lastWorld;
    static long lastSearch;
    static bool hasWaypoint;
    static readonly List<(EntityWrapper other, CollisionData collision)> Contacts = new();
    static readonly List<CollisionData> TerrainContacts = new();
    static readonly HashSet<Guid> OverlappingActors = new();
    static Guid ignoredBody;

    static bool Blocks(EntityWrapper self, EntityWrapper other) =>
        other != self && (ignoredBody == Guid.Empty || other.Id != ignoredBody) && !other.Removed && !other.NoEntityCollision &&
        (other.NoCollisionGroupMask & self.CollisionGroupMask) == 0;

    // Several players can initially occupy the same spawn point. Permit a step away from an
    // existing mobile contact, while retaining all other collision checks along the route.
    static void ReadSpawnContacts(EntityWrapper self, Guid ownBody = default)
    {
        ignoredBody = ownBody;
        OverlappingActors.Clear();
        if (self.Shape == null || self.NoEntityCollision) return;
        Contacts.Clear();
        self.System.CollisionGroup.CheckCollisionsAgainstEntities(new Vector3(self.Position2, self.Position.Z + self.EntityStepHeight),
            self.Shape, null, self.NoCollisionGroupMask, Contacts);
        foreach (var (other, _) in Contacts)
            if (Blocks(self, other) && !other.Immovable) OverlappingActors.Add(other.Id);
    }

    static bool HasExteriorFloor(Vector2 p, Vector2 half)
    {
        var world = ExteriorWorldHandler.World;
        var tiles = GameState.WorldTiles;
        if (world == null || tiles == null) return false;
        var min = world.WorldToTilePosition(p - half);
        var max = world.WorldToTilePosition(p + half);
        if (!world.CheckBounds(p - half) || !world.CheckBounds(p + half)
            || min.X < 0 || min.Y < 0 || max.X >= tiles.GetLength(0) || max.Y >= tiles.GetLength(1)
            || world.WorldPositionToChunk(p)?.State != WorldChunkState.Loaded) return false;
        for (int y = min.Y; y <= max.Y; y++)
        for (int x = min.X; x <= max.X; x++)
            if ((TileDataBase.Structures[(int)tiles[x, y].Structure].Flags &
                (StructureTileFlags.BlockMovement | StructureTileFlags.Hole)) != 0)
                return false;
        return true;
    }

    static bool CanStand(EntityWrapper self, Vector2 p)
    {
        if (self.Shape == null || WorldTransitionHandler.Transitioning) return false;
        var size = self.Shape.BoundingBox;
        var half = new Vector2(size.Width, size.Height) * .45f;
        float floor = self.PositionZ;
        if (WorldHandler.Mode == WorldHandler.WorldMode.Interior)
        {
            var world = InteriorWorldHandler.World;
            if (world?.Map == null || !InteriorWorldHandler.IsFullyLoaded() ||
                p.X - half.X < world.MinimumPosition.X || p.X + half.X > world.MaximumPosition.X ||
                p.Y - half.Y < world.MinimumPosition.Y || p.Y + half.Y > world.MaximumPosition.Y) return false;
            floor = InteriorWorldHandler.HeightAtPoint(p, self.PositionZ + self.EntityStepHeight);
            if (!float.IsFinite(floor) || floor < self.PositionZ - Math.Max(8f, self.EntityStepHeight)) return false;
            WorldHandler.CheckCollisions(new Vector3(p, floor), self.Shape, self.CollisionGroupMask,
                self.EntityStepHeight, TerrainContacts);
            if (TerrainContacts.Count != 0) return false;
        }
        else if (WorldHandler.Mode != WorldHandler.WorldMode.Exterior || !HasExteriorFloor(p, half)) return false;

        if (!GuardPortals.CanStep(self, p, floor)) return false;
        if (self.NoEntityCollision) return true;
        Contacts.Clear();
        self.System.CollisionGroup.CheckCollisionsAgainstEntities(new Vector3(p, floor + self.EntityStepHeight),
            self.Shape, null, self.NoCollisionGroupMask, Contacts);
        foreach (var (other, _) in Contacts)
        {
            if (!Blocks(self, other)) continue;
            if (OverlappingActors.Contains(other.Id) && Vector2.Dot(p - self.Position2, self.Position2 - other.Position2) >= 0f)
                continue;
            return false;
        }
        return true;
    }

    public static bool ClearLine(EntityWrapper self, Vector2 start, Vector2 end, Guid ownBody = default)
    {
        ReadSpawnContacts(self, ownBody);
        return SegmentClear(self, start, end);
    }

    static bool SegmentClear(EntityWrapper self, Vector2 start, Vector2 end)
    {
        float distance = Vector2.Distance(start, end);
        int steps = Math.Max(1, (int)Math.Ceiling(distance / 8f));
        for (int i = 1; i <= steps; i++)
            if (!CanStand(self, Vector2.Lerp(start, end, (float)i / steps))) return false;
        return true;
    }

    public static Vector2 Towards(EntityWrapper self, Vector2 destination, Guid ownBody = default)
    {
        var start = self.Position2;
        var delta = destination - start;
        if (delta.LengthSquared() < 4f) return Vector2.Zero;
        ReadSpawnContacts(self, ownBody);
        var direction = Vector2.Normalize(delta);
        if (SegmentClear(self, start, start + direction * Math.Min(40f, delta.Length()))) return direction;

        long now = Stopwatch.GetTimestamp();
        if (self.Id != lastActor || self.WorldId != lastWorld || Vector2.DistanceSquared(lastGoal, destination) > 256f
            || (hasWaypoint && (Vector2.DistanceSquared(start, waypoint) < 4f || !SegmentClear(self, start, waypoint)))
            || Stopwatch.GetElapsedTime(lastSearch, now).TotalSeconds > .2)
        {
            lastActor = self.Id;
            lastWorld = self.WorldId;
            lastGoal = destination;
            lastSearch = now;
            waypoint = FindNextStep(self, start, destination);
            hasWaypoint = waypoint != start;
        }
        var step = waypoint - start;
        return !hasWaypoint || step.LengthSquared() < 1f ? Vector2.Zero : Vector2.Normalize(step);
    }

    // Search from the actor's actual footprint. Return the first reachable step of the best approach.
    static Vector2 FindNextStep(EntityWrapper self, Vector2 start, Vector2 goal)
    {
        var queue = new PriorityQueue<(Point tile, Vector2 first, float cost), float>();
        var costs = new Dictionary<Point, float> { [Point.Zero] = 0 };
        queue.Enqueue((Point.Zero, start, 0), 0);
        Vector2 best = start;
        float nearest = Vector2.Distance(start, goal);
        for (int count = 0; count < 128 && queue.TryDequeue(out var node, out _); count++)
        {
            if (node.cost > costs[node.tile]) continue;
            var at = start + node.tile.ToVector2() * 16f;
            float gap = Vector2.Distance(at, goal);
            if (gap < nearest) { nearest = gap; best = node.first; }
            if (gap <= 16f) break;
            foreach (var step in Steps)
            {
                var next = node.tile + step;
                var offset = step.ToVector2() * 16f;
                float cost = node.cost + offset.Length();
                if (costs.TryGetValue(next, out float previous) && previous <= cost) continue;
                var p = at + offset;
                if (!SegmentClear(self, at, p)) continue;
                costs[next] = cost;
                queue.Enqueue((next, node.tile == Point.Zero ? p : node.first, cost), cost + Vector2.Distance(p, goal));
            }
        }
        return best;
    }

    public static Vector2 Evade(EntityWrapper self, EntityWrapper enemy, EntityWrapper leader)
    {
        ReadSpawnContacts(self);
        var away = self.Position2 - enemy.Position2;
        if (away.LengthSquared() < 1f) away = new Vector2(1f, 0f);
        away.Normalize();
        var side = new Vector2(-away.Y, away.X);
        Vector2 best = Vector2.Zero;
        float bestScore = float.NegativeInfinity;
        // The standard roll starts at 400 px/s and eases to zero over half a second.
        foreach (var axis in new[] { side, -side, side + away, away - side, away })
        {
            var direction = Vector2.Normalize(axis);
            var end = self.Position2 + direction * 100f;
            if (!SegmentClear(self, self.Position2, end)) continue;
            float score = Math.Abs(Vector2.Dot(direction, side)) * 40f - Vector2.Distance(end, leader.Position2) * .16f;
            if (score > bestScore) { bestScore = score; best = direction; }
        }
        return best;
    }
}
