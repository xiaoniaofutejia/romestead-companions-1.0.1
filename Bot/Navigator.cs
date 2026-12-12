using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels.Chunks;

namespace RomesteadBot;

/// <summary>
/// 导航器：按需拉取 chunk → A* 求路径 → 沿路点移动。
/// 解决了直线追赶穿墙的问题。
/// </summary>
public class Navigator
{
    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly CharacterController _ctrl;

    public Terrain Terrain { get; }
    public int ChunkSize { get; }
    readonly Microsoft.Xna.Framework.Point? _worldSize;

    readonly HashSet<(int, int)> _requested = new();

    public Navigator(BotClient bot, CandideReflection refl, CharacterController ctrl, int chunkSize,
        Microsoft.Xna.Framework.Point? worldSize = null)
    {
        _bot = bot;
        _refl = refl;
        _ctrl = ctrl;
        ChunkSize = chunkSize;
        _worldSize = worldSize;
        Terrain = new Terrain(chunkSize, worldSize);
        _bot.OnResponse += OnResponse;
    }

    public void Detach() => _bot.OnResponse -= OnResponse;

    // 正在等待的 handlerId -> 该请求的用途（这里只关心存储）
    readonly Dictionary<ushort, (int cx, int cy)> _pending = new();

    void OnResponse(ushort id, byte[] payload, bool gz)
    {
        if (!_pending.TryGetValue(id, out var chunk)) return;
        _pending.Remove(id);
        try
        {
            var obj = MessageCodec.DecodeDynamic(_refl, payload, gz);
            if (obj is ChunkDataMessage msg && msg.Position.X == chunk.cx && msg.Position.Y == chunk.cy
                && msg.Tiles is { Length: > 0 })
            {
                Terrain.Store(msg);
                return;
            }
        }
        catch { /* A failed decode leaves the chunk eligible for another request. */ }
        _requested.Remove(chunk);
    }

    /// <summary>请求一个 chunk（异步，之后需 Pump 等待）</summary>
    public void RequestChunk(int cx, int cy)
    {
        if (cx < 0 || cy < 0 || (_worldSize is { } size && (cx >= size.X / ChunkSize || cy >= size.Y / ChunkSize)))
            return;
        if (_requested.Contains((cx, cy))) return;
        _requested.Add((cx, cy));
        var hid = _bot.ReserveRequestId();
        _pending[hid] = (cx, cy);
        var req = MessageCodec.BuildGetRequest(_refl, hid, "get-chunk",
            new Microsoft.Xna.Framework.Point(cx, cy));
        _bot.Send(req);
    }

    /// <summary>强制重新拉取某 chunk（忽略缓存），用于核对服务端权威状态</summary>
    public void RequestChunkForce(int cx, int cy)
    {
        _requested.Remove((cx, cy));
        RequestChunk(cx, cy);
    }

    /// <summary>取得本次请求返回的地块。刷新失败时返回空。</summary>
    public ChunkDataMessage? RefreshChunk(int cx, int cy, int timeoutMs = 2000, CancellationToken cancellation = default)
        => RefreshChunks([(cx, cy)], timeoutMs, cancellation).FirstOrDefault();

    internal List<ChunkDataMessage> RefreshChunks(IEnumerable<(int x, int y)> locations, int timeoutMs,
        CancellationToken cancellation)
    {
        var targets = locations.Distinct().ToDictionary(tile => tile, tile => GetChunk(tile.x, tile.y));
        foreach (var request in _pending.Where(pair => targets.ContainsKey(pair.Value)).ToArray())
            _pending.Remove(request.Key);
        foreach (var tile in targets.Keys) RequestChunkForce(tile.x, tile.y);

        try
        {
            _bot.PumpUntil(() => !_pending.Values.Any(targets.ContainsKey), timeoutMs, cancellation);
            return targets.Select(entry => (previous: entry.Value, current: GetChunk(entry.Key.x, entry.Key.y)))
                .Where(entry => entry.current != null && !ReferenceEquals(entry.current, entry.previous))
                .Select(entry => entry.current!)
                .ToList();
        }
        finally
        {
            foreach (var request in _pending.Where(pair => targets.ContainsKey(pair.Value)).ToArray())
            {
                _pending.Remove(request.Key);
                _requested.Remove(request.Value);
            }
        }
    }

    ChunkDataMessage? GetChunk(int cx, int cy)
        => Terrain.AllChunks().FirstOrDefault(chunk => chunk.Position.X == cx && chunk.Position.Y == cy);

    /// <summary>确保某点周围 radius 个 chunk 已加载</summary>
    public void EnsureAround(float px, float py, int radius = 1, CancellationToken cancellation = default)
    {
        var (cx, cy) = Terrain.PixelToChunk(px, py);
        for (int dy = -radius; dy <= radius; dy++)
        for (int dx = -radius; dx <= radius; dx++)
        {
            if (cx + dx >= 0 && cy + dy >= 0) RequestChunk(cx + dx, cy + dy);
        }
        _bot.PumpUntil(() => _pending.Count == 0, 700, cancellation);
    }

    /// <summary>走到目标像素坐标，返回是否到达</summary>
    public bool MoveTo(float targetX, float targetY, int maxIterations = 60, CancellationToken cancellation = default,
        Func<(int x, int y), bool>? allowed = null)
    {
        for (int iter = 0; iter < maxIterations; iter++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_bot.Connected || _ctrl.Health <= 0) return false;
            EnsureAround(_ctrl.Position.X, _ctrl.Position.Y, cancellation: cancellation);
            EnsureAround(targetX, targetY, cancellation: cancellation);

            var (sx, sy) = Terrain.PixelToTile(_ctrl.Position.X, _ctrl.Position.Y);
            var (gx, gy) = Terrain.PixelToTile(targetX, targetY);

            var path = PathFinder.Find(Terrain, sx, sy, gx, gy, allowed: allowed);
            if (path == null || path.Count == 0)
            {
                Console.WriteLine($"[导航] 无可行路径 ({sx},{sy}) -> ({gx},{gy})");
                return false;
            }

            Console.WriteLine($"[导航] 路径 {path.Count} 格: " +
                string.Join(" ", path.ConvertAll(p => $"({p.tx},{p.ty})")));
            if (path[^1] != (gx, gy) || Terrain.WalkableAt2(gx, gy) != true)
            {
                Console.WriteLine($"[导航] 目标地格不可通行 ({gx},{gy})");
                return false;
            }

            try
            {
                FollowPath(path, targetX, targetY, cancellation);
            }
            finally
            {
                _ctrl.StopMovement();
            }
            if (!_bot.Connected || _ctrl.Health <= 0) return false;

            // 到了吗
            var d = new Microsoft.Xna.Framework.Vector3(targetX - _ctrl.Position.X, targetY - _ctrl.Position.Y, 0).Length();
            if (d <= 24f) return true;

            // 没到就重算（目标可能移动）
        }
        return false;
    }

    /// <summary>沿 A* 的相邻地格行走，保留拐点并遵守角色速度。</summary>
    void FollowPath(List<(int tx, int ty)> path, float targetX, float targetY, CancellationToken cancellation)
    {
        for (int i = 1; i < path.Count && _bot.Connected && _ctrl.Health > 0; i++)
        {
            var (tx, ty) = path[i];
            var current = _ctrl.Position;
            var center = new Microsoft.Xna.Framework.Vector3(
                (tx + 0.5f) * Terrain.TileSize,
                (ty + 0.5f) * Terrain.TileSize,
                current.Z);
            MoveSegment(center, cancellation);
        }

        var end = path[^1];
        if (_bot.Connected && _ctrl.Health > 0 && end == Terrain.PixelToTile(targetX, targetY))
            MoveSegment(new Microsoft.Xna.Framework.Vector3(targetX, targetY, _ctrl.Position.Z), cancellation);
    }

    void MoveSegment(Microsoft.Xna.Framework.Vector3 target, CancellationToken cancellation)
    {
        float distance = (target - _ctrl.Position).Length();
        if (distance < 0.01f) return;

        const int updateMs = 50;
        int steps = (int)Math.Ceiling(distance * 1000.0 / (_ctrl.MaxSpeed * updateMs));
        _ctrl.MoveSegment(target, Math.Max(1, steps) * updateMs, cancellation);
    }
}
