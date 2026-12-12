using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide.GameModels;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared.Entity;

namespace RomesteadGuard;

internal sealed class LootCollection
{
    const float SearchRadius = 48f;
    const float PickupRadius = 24f;
    const float SafeClearance = 28f;

    readonly Dictionary<Guid, long> _retries = new();
    string[] _rules = Array.Empty<string>();
    Guid _target;
    long _targetSince;
    long _nextRead;
    Guid _world;

    public Vector2 FindMovement(EntityWrapper self, EntityWrapper leader, float followDistance) =>
        FindMovement(self, leader, followDistance, null);

    public Vector2 FindMovement(EntityWrapper self, EntityWrapper leader, float followDistance, Vector2? guardPost)
    {
        long now = Environment.TickCount64;
        if (_world != self.WorldId)
        {
            _world = self.WorldId;
            _retries.Clear();
            ClearTarget();
        }
        if (now >= _nextRead)
        {
            _nextRead = now + 500;
            var text = CompanionControl.Read(Path.Combine(AppContext.BaseDirectory, PickupRules.FileName));
            _rules = text == null ? Array.Empty<string>() : PickupRules.Parse(text).ToArray();
        }
        if (_rules.Length == 0) return Vector2.Zero;

        if (_target != Guid.Empty && now - _targetSince > 1800)
        {
            _retries[_target] = now + 6000;
            ClearTarget();
        }

        var start = self.Position2;
        var candidates = new List<(Guid Id, Vector2 Position, float Gap)>();
        var excluded = new List<Vector2>();
        foreach (var client in GameState.WorldItems.Values)
        {
            var item = client.WorldItem;
            var position = new Vector2(item.Position.X, item.Position.Y);
            float gap = Vector2.DistanceSquared(start, position);
            if (gap > (SearchRadius + SafeClearance) * (SearchRadius + SafeClearance)) continue;
            if (!_rules.Any(rule => PickupRules.Matches(rule, item.DataId)))
            {
                excluded.Add(position);
                continue;
            }
            if (item.InRest && gap <= SearchRadius * SearchRadius &&
                Math.Abs(item.Position.Z - self.Position.Z) <= 16f &&
                Vector2.DistanceSquared(position, leader.Position2) <= followDistance * followDistance &&
                (!_retries.TryGetValue(item.Id, out long retry) || now >= retry))
            {
                _retries.Remove(item.Id);
                candidates.Add((item.Id, position, gap));
            }
        }
        if (_retries.Count > 0)
        {
            foreach (var id in _retries.Keys.Where(id => !GameState.WorldItems.ContainsKey(id)).ToArray())
                _retries.Remove(id);
        }

        foreach (var candidate in candidates.OrderBy(item => item.Id != _target).ThenBy(item => item.Gap))
        {
            var delta = candidate.Position - start;
            float gap = MathF.Sqrt(candidate.Gap);
            var axis = gap > 1f ? delta / gap : Vector2.Zero;
            var end = start + axis * Math.Max(0f, gap - PickupRadius + 4f);
            if (guardPost is { } post && Vector2.DistanceSquared(post, end) >
                CloseFormation.ResumeDistance * CloseFormation.ResumeDistance) continue;
            if (excluded.Any(position => DistanceToPathSquared(position, start, end) < SafeClearance * SafeClearance) ||
                !GuardNavigation.ClearLine(self, start, end))
                continue;

            if (_target != candidate.Id)
            {
                _target = candidate.Id;
                _targetSince = now;
            }
            return gap > PickupRadius - 3f ? axis : Vector2.Zero;
        }
        ClearTarget();
        return Vector2.Zero;
    }

    public void ClearTarget() => _target = Guid.Empty;

    static float DistanceToPathSquared(Vector2 point, Vector2 start, Vector2 end)
    {
        var line = end - start;
        float length = line.LengthSquared();
        float along = length == 0f ? 0f : Math.Clamp(Vector2.Dot(point - start, line) / length, 0f, 1f);
        return Vector2.DistanceSquared(point, start + along * line);
    }
}

