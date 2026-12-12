using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using CandideServer.Database;
using CandideServer.MessageModels.Crops;

namespace RomesteadBot;

/// <summary>查找成熟作物，靠近收割，并重新查询地块核对结果。</summary>
public class CropFarmer
{
    const float HarvestDistance = 24f;

    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly CharacterController _ctrl;
    readonly Navigator _nav;
    readonly HashSet<(int, int)> _harvested = new();

    public Dictionary<(int x, int y), CropDataMessage> Crops { get; } = new();

    public CropFarmer(BotClient bot, CandideReflection refl, CharacterController ctrl, Navigator nav)
    {
        _bot = bot;
        _refl = refl;
        _ctrl = ctrl;
        _nav = nav;

        if (CropDataBase.CropDataMap.Count == 0)
            new CandideServer.Data.SharedDataSetups.SharedDataSetup().SharedSetup();
    }

    public int CollectCrops()
    {
        Crops.Clear();
        foreach (var chunk in _nav.Terrain.AllChunks())
        {
            if (chunk.Crops == null) continue;
            foreach (var crop in chunk.Crops)
            {
                if (crop == null) continue;
                Crops[(crop.TilePosition.X, crop.TilePosition.Y)] = crop;
            }
        }
        return Crops.Count;
    }

    public CropDataMessage? FindNearest(float maxDist = 800f)
    {
        _nav.EnsureAround(_ctrl.Position.X, _ctrl.Position.Y, 1);
        CollectCrops();
        CropDataMessage? best = null;
        float bestDistance = maxDist;
        foreach (var (tile, crop) in Crops)
        {
            if (_harvested.Contains(tile) || !IsMature(crop)) continue;
            var (px, py) = TileCenter(crop);
            float distance = Distance(px, py);
            if (distance >= bestDistance) continue;
            best = crop;
            bestDistance = distance;
        }
        return best;
    }

    internal static bool IsMature(CropDataMessage crop)
    {
        var data = CropDataBase.GetCropOrNull(crop.CropId);
        return data != null && crop.Stage >= data.StageCount - 1;
    }

    public void SendHarvest(int tileX, int tileY)
    {
        var msg = new HarvestCropMessage { TilePosition = new Microsoft.Xna.Framework.Point(tileX, tileY) };
        var bytes = MessageCodec.BuildEvent(_refl, "harvest-crop", msg);
        _bot.Send(bytes, LiteNetLib.DeliveryMethod.ReliableOrdered);
    }

    public bool HarvestOne(CropDataMessage crop, CancellationToken cancellation = default)
    {
        var (px, py) = TileCenter(crop);
        if (Distance(px, py) > HarvestDistance && !_nav.MoveTo(px, py, cancellation: cancellation))
        {
            Console.WriteLine("[作物] 没有抵达可采收位置。");
            return false;
        }

        var position = _ctrl.Position;
        if (Distance(px, py) > HarvestDistance || !_ctrl.ConfirmPosition(position.X, position.Y, 4f, 1000, cancellation))
        {
            Console.WriteLine("[作物] 未确认已靠近目标。");
            return false;
        }

        var (cx, cy) = _nav.Terrain.PixelToChunk(px, py);
        var before = _nav.RefreshChunk(cx, cy, cancellation: cancellation);
        var current = before?.Crops?.FirstOrDefault(entry => entry?.TilePosition == crop.TilePosition);
        if (current == null || current.CropId != crop.CropId || !IsMature(current))
        {
            Console.WriteLine("[作物] 未确认目标仍存在且成熟。");
            return false;
        }

        _ctrl.Direction = MathF.Atan2(py - position.Y, px - position.X);
        SendHarvest(crop.TilePosition.X, crop.TilePosition.Y);
        _bot.Pump(700, cancellation);

        var after = _nav.RefreshChunk(cx, cy, cancellation: cancellation);
        if (after?.Crops == null)
        {
            Console.WriteLine("[作物] 收割请求已发，采后状态未知。");
            return false;
        }

        var remaining = after.Crops.FirstOrDefault(entry => entry?.TilePosition == current.TilePosition);
        bool collected = remaining == null || (remaining.CropId == current.CropId && remaining.Stage < current.Stage);
        Console.WriteLine($"[作物] {current.CropId} ({current.TilePosition.X},{current.TilePosition.Y})"
            + $" 阶段 {current.Stage} → {(remaining == null ? "已移除" : remaining.Stage.ToString())}"
            + $"，{(collected ? "采收已确认" : "未确认采收")}");
        if (collected) _harvested.Add((current.TilePosition.X, current.TilePosition.Y));
        return collected;
    }

    public int HarvestAll(int maxCount, int seconds)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int done = 0;
        while (done < maxCount && timer.Elapsed.TotalSeconds < seconds)
        {
            var crop = FindNearest();
            if (crop == null || !HarvestOne(crop)) break;
            done++;
        }
        Console.WriteLine($"[作物] 共确认采收 {done} 次");
        return done;
    }

    (float x, float y) TileCenter(CropDataMessage crop)
        => ((crop.TilePosition.X + 0.5f) * _nav.Terrain.TileSize,
            (crop.TilePosition.Y + 0.5f) * _nav.Terrain.TileSize);

    float Distance(float x, float y)
    {
        float dx = x - _ctrl.Position.X;
        float dy = y - _ctrl.Position.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}

