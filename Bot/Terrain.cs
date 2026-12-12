using System;
using System.Collections.Generic;
using CandideServer.MessageModels.Chunks;
using Microsoft.Xna.Framework;
using Shared.Models;

namespace RomesteadBot;

/// <summary>
/// 从服务端拉取地块数据并判定可通行性。
///
/// 事实来源：
///   get-chunk 是 get 请求（op 4），参数 Point（chunk 坐标），返回 ChunkDataMessage
///   ChunkDataMessage.Tiles 是 WorldTile[]，已按行展开
///   服务端会多扩一圈（-1/+1），所以返回尺寸 = ChunkSize + 2
/// </summary>
public class Terrain
{
    public int ChunkSize { get; }
    public int TileSize { get; } = 16;

    /// <summary>(chunkX, chunkY) -> 该块地块</summary>
    readonly Dictionary<(int, int), ChunkDataMessage> _chunks = new();

    readonly Point? _worldSize;

    public Terrain(int chunkSize, Point? worldSize = null)
    {
        ChunkSize = chunkSize;
        _worldSize = worldSize;
    }

    public bool HasChunk(int cx, int cy) => _chunks.ContainsKey((cx, cy));

    /// <summary>已加载的全部 chunk</summary>
    public IEnumerable<ChunkDataMessage> AllChunks() => _chunks.Values;

    /// <summary>已加载 chunk 数量</summary>
    public int ChunkCount => _chunks.Count;

    public void Store(ChunkDataMessage msg)
    {
        if (msg == null) return;
        _chunks[(msg.Position.X, msg.Position.Y)] = msg;
    }

    /// <summary>世界像素坐标 -> 地块坐标</summary>
    public (int tx, int ty) PixelToTile(float px, float py)
        => ((int)Math.Floor(px / TileSize), (int)Math.Floor(py / TileSize));

    /// <summary>世界像素坐标 -> chunk 坐标</summary>
    public (int cx, int cy) PixelToChunk(float px, float py)
    {
        var (tx, ty) = PixelToTile(px, py);
        return (tx / ChunkSize, ty / ChunkSize);
    }

    /// <summary>取某地块；未加载则返回 null</summary>
    public WorldTile? GetTile(int tx, int ty)
    {
        if (tx < 0 || ty < 0 || (_worldSize is Point limit && (tx >= limit.X || ty >= limit.Y))) return null;
        int cx = tx / ChunkSize, cy = ty / ChunkSize;
        if (!_chunks.TryGetValue((cx, cy), out var msg) || msg.Tiles == null) return null;

        // 服务端返回范围以 chunk 为基准向外扩 1 圈
        int baseX = cx * ChunkSize - 1;
        int baseY = cy * ChunkSize - 1;
        // 边界 chunk 不扩
        if (cx * ChunkSize == 0) baseX = 0;
        if (cy * ChunkSize == 0) baseY = 0;

        int w;
        if (_worldSize is Point world)
        {
            w = Math.Min(world.X, (cx + 1) * ChunkSize + 1) - baseX;
            int height = Math.Min(world.Y, (cy + 1) * ChunkSize + 1) - baseY;
            if (w * height != msg.Tiles.Length) return null;
        }
        else
            w = EstimateWidth(msg, cx, cy);
        if (w <= 0) return null;

        int lx = tx - baseX;
        int ly = ty - baseY;
        if (lx < 0 || lx >= w || ly < 0) return null;
        int idx = ly * w + lx;
        if (idx < 0 || idx >= msg.Tiles.Length) return null;
        return msg.Tiles[idx];
    }

    int EstimateWidth(ChunkDataMessage msg, int cx, int cy)
    {
        // 服务端：x 从 cx*CS（若>0 则 -1）到 cx*CS+CS（若<世界宽 则 +1）
        // 无世界总尺寸时，用「首块以外 = CS+2」近似；边缘块仍按 CS+2 处理会错位，
        // 因此优先用 Tiles 长度开方校验。
        int len = msg.Tiles.Length;
        int r = (int)Math.Round(Math.Sqrt(len));
        if (r * r == len) return r;
        // 非方形：尝试 CS+2 与 CS+1
        foreach (var cand in new[] { ChunkSize + 2, ChunkSize + 1, ChunkSize })
            if (len % cand == 0) return cand;
        return 0;
    }

    /// <summary>
    /// 可通行判定。依据 StructureType：
    ///   墙/树/水/悬崖/坑/岩浆 → 阻挡
    ///   路面/草地/建筑内部 → 可通行
    /// </summary>
    public static bool IsWalkable(WorldTile t)
    {
        switch (t.Structure)
        {
            case WorldTile.StructureType.None:
            case WorldTile.StructureType.Road:
            case WorldTile.StructureType.ConstructionWalkable:
            case WorldTile.StructureType.FlagstonePath:
            case WorldTile.StructureType.StoneRoad2:
            case WorldTile.StructureType.UnmodifiableRoad:
            case WorldTile.StructureType.LeafPile:
            case WorldTile.StructureType.Crop:
            case WorldTile.StructureType.Bush:
                return true;

            // 明确阻挡
            case WorldTile.StructureType.PlainsCliff:
            case WorldTile.StructureType.Pit:
            case WorldTile.StructureType.Water:
            case WorldTile.StructureType.Hill:
            case WorldTile.StructureType.Tree:
            case WorldTile.StructureType.TallTreeLeft:
            case WorldTile.StructureType.TallTreeRight:
            case WorldTile.StructureType.TallTreeBush:
            case WorldTile.StructureType.WallWood:
            case WorldTile.StructureType.WallBrick:
            case WorldTile.StructureType.SwampWater:
            case WorldTile.StructureType.Hole:
            case WorldTile.StructureType.Lava:
            case WorldTile.StructureType.LavaMagma:
            case WorldTile.StructureType.DesertCliff:
            case WorldTile.StructureType.DesertPit:
            case WorldTile.StructureType.BasaltCliff:
            case WorldTile.StructureType.BasaltPit:
            case WorldTile.StructureType.DryPlainsCliff:
            case WorldTile.StructureType.PlainsCliffDirt:
            case WorldTile.StructureType.DesertCliffAndPit:
                return false;

            default:
                // 未列举的建筑/地牢墙一律视为阻挡（保守）
                return false;
        }
    }

    /// <summary>查询某像素点是否可通行；地块未加载时返回 null</summary>
    public bool? WalkableAt(float px, float py)
    {
        var (tx, ty) = PixelToTile(px, py);
        var t = GetTile(tx, ty);
        if (t == null) return null;
        return IsWalkable(t.Value);
    }

    /// <summary>查询某地块是否可通行；未加载返回 null</summary>
    public bool? WalkableAt2(int tx, int ty)
    {
        var t = GetTile(tx, ty);
        if (t == null) return null;
        return IsWalkable(t.Value);
    }
}
