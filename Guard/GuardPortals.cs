using System;
using System.Collections.Generic;
using Candide.Entities.Controllers.Other;
using Candide.GameModels;
using Candide.World;
using CandideCreator.Shared.Models;
using CandideServer.Models.Worlds;
using Microsoft.Xna.Framework;
using Shared.Entity;

namespace RomesteadGuard;

// The native game checks the player's center, not their collision footprint, at portals.
internal static class GuardPortals
{
    static readonly List<AxisAlignedBox> areas = new();
    static Guid world;
    static long nextRefresh;
    static Vector2 center;
    static int entityCount;
    // Navigation samples at most eight pixels apart. Five pixels also leaves room to stop.
    const float Margin = 5f;

    internal static void AllowCrossing()
    {
        world = Guid.Empty;
        areas.Clear();
    }

    internal static Vector2? StayInWorld(EntityWrapper self)
    {
        long now = Environment.TickCount64;
        if (self.WorldId != world || now >= nextRefresh || entityCount != GameState.Entities.Count ||
            Vector2.DistanceSquared(self.Position2, center) > 96f * 96f)
        {
            world = self.WorldId;
            nextRefresh = now + 200;
            center = self.Position2;
            entityCount = GameState.Entities.Count;
            ReadAreas();
        }
        foreach (var area in areas)
        {
            if (!area.Contains(self.Position)) continue;
            return LeaveArea(self, area);
        }
        return null;
    }

    static void ReadAreas()
    {
        areas.Clear();
        if (WorldHandler.Mode == WorldHandler.WorldMode.Exterior)
        {
            foreach (var entity in GameState.Entities.Values)
            {
                if (entity.Removed || entity.WorldId != world || entity.Shape == null ||
                    entity.Controller is not DungeonEntranceController entrance) continue;
                var bounds = entity.Shape.GetBoundingBoxRectangle(entity.Position2);
                if (entrance.Parameters.GetBool("hidden")) bounds.Inflate(-4f, -4f);
                if (bounds.Width <= 0 || bounds.Height <= 0) continue;
                Add(new AxisAlignedBox(new Vector3(bounds.TopLeft, MathF.BitIncrement(entity.PositionZ - 16f)),
                    new Vector3(bounds.BottomRight, MathF.BitDecrement(entity.PositionZ + 16f)), default));
            }
        }
        else if (WorldHandler.Mode == WorldHandler.WorldMode.Interior)
        {
            if (GameState.CurrentWorld?.Interior == WorldModel.InteriorType.Dungeon)
            {
                if (GameState.ActiveDungeon != null &&
                    GameState.DungeonLocations.TryGetValue(GameState.ActiveDungeon.Id, out var dungeon) &&
                    dungeon.Rooms != null && dungeon.Rooms.TryGetValue(world, out var room) && room.TransitionAreas != null)
                    foreach (var door in room.TransitionAreas.Values) Add(door.TransitionArea);
            }
            else if (GameState.CurrentWorld?.Interior == WorldModel.InteriorType.Building &&
                InteriorWorldHandler.World?.SharedWorld?.TransportNodes is { } nodes)
            {
                foreach (var node in nodes)
                {
                    var lo = node.Box.MinCorner;
                    var hi = node.Box.MaxCorner;
                    Add(new AxisAlignedBox(new Vector3(lo.X, lo.Z, lo.Y), new Vector3(hi.X, hi.Z, hi.Y), default));
                }
            }
        }
    }

    static void Add(AxisAlignedBox area)
    {
        if (center.X < area.Left - 320f || center.X > area.Right + 320f ||
            center.Y < area.Bottom - 320f || center.Y > area.Top + 320f) return;
        area.MinCorner -= new Vector3(Margin, Margin, 0);
        area.MaxCorner += new Vector3(Margin, Margin, 0);
        areas.Add(area);
    }

    static float Depth(AxisAlignedBox area, Vector2 p) =>
        Math.Min(Math.Min(p.X - area.Left, area.Right - p.X), Math.Min(p.Y - area.Bottom, area.Top - p.Y));

    internal static bool CanStep(EntityWrapper self, Vector2 next, float z)
    {
        var p = new Vector3(next, z);
        foreach (var area in areas)
        {
            if (!area.Contains(p)) continue;
            if (!area.Contains(self.Position) || Depth(area, next) > Depth(area, self.Position2) + .01f) return false;
        }
        return true;
    }

    static Vector2 LeaveArea(EntityWrapper self, AxisAlignedBox area)
    {
        var p = self.Position2;
        Span<Vector2> exits = stackalloc Vector2[]
        {
            new(area.Left - 5f, p.Y), new(area.Right + 5f, p.Y),
            new(p.X, area.Bottom - 5f), new(p.X, area.Top + 5f)
        };
        Vector2 best = Vector2.Zero;
        float distance = float.PositiveInfinity;
        foreach (var exit in exits)
        {
            float gap = Vector2.DistanceSquared(p, exit);
            if (gap >= distance || !GuardNavigation.ClearLine(self, p, exit)) continue;
            best = Vector2.Normalize(exit - p);
            distance = gap;
        }
        return best;
    }
}
