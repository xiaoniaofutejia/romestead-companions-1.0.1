using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels.Players;
using Microsoft.Xna.Framework;

namespace RomesteadBot;

/// <summary>跟随已确认在同一世界的玩家，沿地块路线接近。</summary>
public class Follower
{
    readonly BotClient _bot;
    readonly CandideReflection _reflection;
    readonly CharacterController _character;
    readonly Navigator _navigator;
    readonly HashSet<int> _eligiblePlayers;
    readonly Dictionary<int, long> _seen = new();

    public Dictionary<int, Vector3> Others { get; } = new();
    public int TargetId { get; set; } = -1;
    public float KeepDistance { get; set; } = 72f;
    public int StepMs { get; set; } = 260;

    public Follower(BotClient bot, CandideReflection reflection, CharacterController character,
        Navigator navigator, IEnumerable<int> eligiblePlayers)
    {
        _bot = bot;
        _reflection = reflection;
        _character = character;
        _navigator = navigator;
        _eligiblePlayers = new HashSet<int>(eligiblePlayers);
        _bot.OnEvent += OnEvent;
    }

    void OnEvent(string key, byte[] payload, bool compressed)
    {
        if (key != "player-updates") return;

        try
        {
            if (MessageCodec.DecodeDynamic(_reflection, payload, compressed) is not PlayerUpdatesMessage update
                || update.Messages == null) return;

            long receivedAt = Environment.TickCount64;
            foreach (var player in update.Messages)
            {
                if (player == null || player.PlayerId == _character.PlayerId
                    || !_eligiblePlayers.Contains(player.PlayerId)) continue;

                Others[player.PlayerId] = player.Position;
                _seen[player.PlayerId] = receivedAt;
            }
        }
        catch
        {
            // 后续广播仍可补齐当前坐标。
        }
    }

    public void Detach() => _bot.OnEvent -= OnEvent;

    bool HasRecentPosition(int playerId)
        => _seen.TryGetValue(playerId, out var time) && Environment.TickCount64 - time <= 2000;

    public int PickTarget()
    {
        if (TargetId >= 0) return HasRecentPosition(TargetId) ? TargetId : -1;

        return Others.Where(player => HasRecentPosition(player.Key))
            .OrderBy(player => Vector3.DistanceSquared(_character.Position, player.Value))
            .Select(player => player.Key)
            .FirstOrDefault(-1);
    }

    public bool StepToTarget()
    {
        int id = PickTarget();
        if (id < 0)
        {
            _character.Idle(StepMs);
            return false;
        }

        var target = Others[id];
        var current = _character.Position;
        var delta = new Vector2(target.X - current.X, target.Y - current.Y);
        float distance = delta.Length();
        if (distance <= KeepDistance)
        {
            _character.Idle(StepMs);
            return true;
        }

        float distanceToMove = Math.Min(distance - KeepDistance, _navigator.Terrain.TileSize);
        var step = delta * (distanceToMove / distance);
        if (!_navigator.MoveTo(current.X + step.X, current.Y + step.Y, maxIterations: 1))
            _character.Idle(StepMs);
        return false;
    }

    public void Follow(int seconds)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < seconds)
            StepToTarget();
    }
}

