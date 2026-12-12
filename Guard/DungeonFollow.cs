using System;
using System.Collections.Generic;
using System.Diagnostics;
using Candide.Entities.Controllers.Other;
using Candide.GameModels;
using Candide.World;
using CandideCreator.Shared.Models;
using CandideServer.Models.Dungeons;
using Microsoft.Xna.Framework;
using Shared.Entity;

namespace RomesteadGuard;

internal sealed class DungeonFollow
{
    Guid _origin, _target;
    Vector2? _waypoint;
    long _lastPlan;
    long _insideSince;
    Vector2? _stepOutside;
    bool _atTrigger;
    Vector2 _lastDoor;
    float _distanceAtProgress;
    long _lastProgress, _retryAfter;

    public void Reset()
    {
        _origin = _target = Guid.Empty;
        _lastPlan = _insideSince = 0;
        _waypoint = _stepOutside = null;
        _atTrigger = false;
        _lastProgress = _retryAfter = 0;
        _lastDoor = Vector2.Zero;
    }

    public bool Tick(EntityWrapper self, Guid leaderWorld, Guid? lastKnownLeaderWorld, NativeCombatInput input)
    {
        var now = Stopwatch.GetTimestamp();
        if (_origin != self.WorldId || _target != leaderWorld)
        {
            Reset();
            _origin = self.WorldId;
            _target = leaderWorld;
        }
        if (_lastPlan == 0 || Stopwatch.GetElapsedTime(_lastPlan, now).TotalSeconds >= .25)
        {
            _lastPlan = now;
            _atTrigger = false;
            _waypoint = ChooseWaypoint(self, leaderWorld, lastKnownLeaderWorld, now);
        }
        if (_waypoint is not { } destination)
        {
            input.Clear();
            return false;
        }
        var delta = destination - self.Position2;
        // Some native entrance rectangles sit on map tiles marked BlockMovement. The final
        // step must go through the player's actual movement/collision and touch controllers.
        var axis = _atTrigger ? (delta.LengthSquared() > 1 ? Vector2.Normalize(delta) : Vector2.Zero)
            : GuardNavigation.Towards(self, destination);
        input.Set(axis, axis, false, false);
        return true;
    }

    Vector2? ChooseWaypoint(EntityWrapper self, Guid leaderWorld, Guid? lastKnownLeaderWorld, long now)
    {
        var target = FindDungeon(leaderWorld);
        if (WorldHandler.Mode == WorldHandler.WorldMode.Exterior)
        {
            // A host may reach an undisclosed second room before the companion crosses the entrance.
            // The stock client keeps the last publicly identified world for this player.
            if (target == null && !GameState.Worlds.ContainsKey(leaderWorld) && lastKnownLeaderWorld is { } known)
                target = FindDungeon(known);
            if (target?.ParentWorldId != self.WorldId || RoomLocked(target.Id)) return null;
            foreach (var entry in GameState.Entities.Values)
            {
                if (entry.Removed || entry.WorldId != self.WorldId || entry.Shape == null ||
                    entry.Controller is not DungeonEntranceController controller ||
                    controller.Parameters.GetGuid("locationId") != target.Id) continue;
                var bounds = entry.Shape.GetBoundingBoxRectangle(entry.Position2);
                if (controller.Parameters.GetBool("hidden")) bounds.Inflate(-4f, -4f);
                if (bounds.Width <= 0 || bounds.Height <= 0) return null;
                var center = bounds.Center;
                float angle = target.ExitDirection * MathF.PI / 2f;
                var outward = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                float halfDepth = (bounds.Width * Math.Abs(outward.X) + bounds.Height * Math.Abs(outward.Y)) / 2;
                var approach = center + outward * (halfDepth + 12f);
                // A native entrance re-arms only after the player leaves its rectangle.
                if (!bounds.Contains(self.Position2) || Math.Abs(self.PositionZ - entry.PositionZ) >= 16f)
                {
                    _insideSince = 0;
                    _stepOutside = null;
                }
                else if (_insideSince == 0) _insideSince = now;
                else if (_stepOutside == null && Stopwatch.GetElapsedTime(_insideSince, now).TotalSeconds >= 2)
                {
                    _stepOutside = approach;
                }
                _atTrigger = _stepOutside != null || NearTrigger(self.Position2, bounds) &&
                    (bounds.Contains(self.Position2) || Vector2.Dot(self.Position2 - center, outward) >= -2f) &&
                    Math.Abs(self.PositionZ - entry.PositionZ) < 16f;
                return _stepOutside ?? (_atTrigger ? center : approach);
            }
            var location = target.EntrancePosition;
            return new Vector2(location.X, location.Y);
        }
        if (WorldHandler.Mode != WorldHandler.WorldMode.Interior || GameState.ActiveDungeon == null ||
            !GameState.DungeonLocations.TryGetValue(GameState.ActiveDungeon.Id, out var current)) return null;
        Guid? destination;
        if (target?.Id == current.Id) destination = leaderWorld;
        else if (leaderWorld == current.ParentWorldId || (target != null && target.ParentWorldId == current.ParentWorldId))
            destination = null; // Reach the surface before approaching another known dungeon.
        else return null;

        var door = FirstDoor(current.Rooms, self.WorldId, destination, RoomLocked);
        if (door == null) return null;
        var area = door.Value.TransitionArea;
        var planar = new RectangleF(area.MinCorner.X, area.MinCorner.Y, area.Width, area.Height);
        int facing = door.Value.ExitDirection;
        if (facing < 0 || facing > 3) return null;
        // Door direction points from the threshold back towards the walkable part of this room.
        var inward = facing switch { 0 => Vector2.UnitX, 1 => Vector2.UnitY, 2 => -Vector2.UnitX, _ => -Vector2.UnitY };
        var staging = planar.Center + inward * ((inward.X != 0 ? planar.Width : planar.Height) / 2 + 48f);
        bool sameFloor = self.PositionZ >= area.MinCorner.Z - self.EntityStepHeight &&
            self.PositionZ <= area.MaxCorner.Z + self.EntityStepHeight;
        var position = self.Position2;
        bool inDoor = planar.Contains(position);
        if (!sameFloor || !inDoor && !InDoorLane(position, planar, inward))
        {
            _lastProgress = 0;
            return staging;
        }
        _atTrigger = inDoor || DoorMotionProgresses(position, planar.Center, now);
        return _atTrigger ? planar.Center : staging;
    }

    static bool InDoorLane(Vector2 p, RectangleF bounds, Vector2 inward)
    {
        var d = p - bounds.Center;
        float halfDepth = (inward.X != 0 ? bounds.Width : bounds.Height) / 2;
        float halfWidth = (inward.X != 0 ? bounds.Height : bounds.Width) / 2;
        float beyondEdge = Vector2.Dot(d, inward) - halfDepth;
        return beyondEdge >= 0 && beyondEdge <= 64f && Math.Abs(d.X * inward.Y - d.Y * inward.X) <= halfWidth;
    }

    bool DoorMotionProgresses(Vector2 position, Vector2 door, long now)
    {
        if (_lastDoor != door) { _lastDoor = door; _retryAfter = _lastProgress = 0; }
        if (now < _retryAfter) return false;
        float gap = Vector2.Distance(position, door);
        if (_lastProgress == 0 || gap < _distanceAtProgress - 3f)
        {
            _distanceAtProgress = gap;
            _lastProgress = now;
            return true;
        }
        if (Stopwatch.GetElapsedTime(_lastProgress, now).TotalSeconds < .8) return true;
        _lastProgress = 0;
        _retryAfter = now + Stopwatch.Frequency;
        return false;
    }

    static bool NearTrigger(Vector2 position, RectangleF bounds)
    {
        var nearest = Vector2.Clamp(position, new Vector2(bounds.Left, bounds.Top), new Vector2(bounds.Right, bounds.Bottom));
        return Vector2.DistanceSquared(position, nearest) <= 20f * 20f;
    }

    static DungeonLocationModel? FindDungeon(Guid world)
    {
        if (GameState.DungeonLocations.TryGetValue(world, out var root)) return root;
        if (GameState.Worlds.TryGetValue(world, out var model) && model.ParentWorldId is { } parent &&
            GameState.DungeonLocations.TryGetValue(parent, out var dungeon)) return dungeon;
        foreach (var location in GameState.DungeonLocations.Values)
            if (location.Rooms?.ContainsKey(world) == true) return location;
        return null;
    }

    static bool RoomLocked(Guid id)
    {
        foreach (var fight in GameState.ActiveBossFights.Values)
            if (fight.WorldId == id && fight.WorldLocked) return true;
        return false;
    }

    // Follow the directed exits the game has actually revealed. A null destination means surface.
    internal static DungeonTransitionArea? FirstDoor(Dictionary<Guid, DungeonLocationRoomModel>? rooms,
        Guid start, Guid? destination, Func<Guid, bool> blocked)
    {
        if (rooms == null || start == destination || !rooms.ContainsKey(start)) return null;
        var queue = new Queue<(Guid room, DungeonTransitionArea? first)>();
        var visited = new HashSet<Guid> { start };
        queue.Enqueue((start, null));
        while (queue.TryDequeue(out var node))
        {
            if (!rooms.TryGetValue(node.room, out var room) || room.TransitionAreas == null) continue;
            foreach (var door in room.TransitionAreas.Values)
            {
                if (door.NextRoomId is { } next && blocked(next)) continue;
                var first = node.first ?? door;
                if (door.NextRoomId == destination) return first;
                if (door.NextRoomId is { } nextRoom && visited.Add(nextRoom)) queue.Enqueue((nextRoom, first));
            }
        }
        return null;
    }
}
