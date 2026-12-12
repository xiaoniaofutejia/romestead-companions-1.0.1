using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels;
using CandideServer.MessageModels.Entities;
using CandideServer.Entities;

namespace RomesteadBot;

/// <summary>
/// 采集：走 entity-interact（get 请求也行，这里是 EventBus），服务端会按世界类型
/// 正确解析实体，然后调用该实体的 Controller.OnInteract。
///
/// 为什么不用 entity-deal-damage 砍树：
///   DamageEntity 只查 ServerGameState.Entities，而外部世界的树在
///   ServerExteriorWorldModel.ComplexEntities 里 → 静默 return，伤害无效。
///   EntityInteract 则对 Exterior 世界专门走 ExteriorWorlds[...].ComplexEntities.EntityIdMap。
///
/// 已验证可采集的实体（ServerBerryBushController.OnInteract）：
///   直接 SpawnNewItemAsWorldItem("food:berry:*", amount) 并移除 Interactable 标记。
/// </summary>
public class Harvester
{
    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly CharacterController _ctrl;
    readonly Navigator _nav;

    public Dictionary<Guid, ServerEntityModel> Entities { get; } = new();

    /// <summary>记录已采集过的实体，避免重复交互</summary>
    readonly HashSet<Guid> _picked = new();

    public Harvester(BotClient bot, CandideReflection refl, CharacterController ctrl, Navigator nav)
    {
        _bot = bot; _refl = refl; _ctrl = ctrl; _nav = nav;
    }

    /// <summary>从已加载的 chunk 里收集实体</summary>
    public int CollectEntities()
    {
        int n = 0;
        foreach (var msg in _nav.Terrain.AllChunks())
        {
            if (msg.Entities == null) continue;
            foreach (var e in msg.Entities)
            {
                if (e == null) continue;
                Entities[e.Id] = e;
                n++;
            }
        }
        return n;
    }

    /// <summary>找最近的、带 Controller 的实体（可交互/可采集）</summary>
    public ServerEntityModel? FindNearest(float maxDist = 600f)
    {
        _nav.EnsureAround(_ctrl.Position.X, _ctrl.Position.Y, 1);
        CollectEntities();

        ServerEntityModel? best = null;
        float bestD = maxDist;
        foreach (var e in Entities.Values)
        {
            if (_picked.Contains(e.Id)) continue;
            var d = new Microsoft.Xna.Framework.Vector3(
                e.Position.X - _ctrl.Position.X,
                e.Position.Y - _ctrl.Position.Y, 0).Length();
            if (d < bestD) { bestD = d; best = e; }
        }
        return best;
    }

    /// <summary>对实体发起交互（服务端会调用其 Controller.OnInteract）</summary>
    public void Interact(ServerEntityModel target, bool held = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var msg = new EntityInteractMessage
        {
            InteractedEntityId = target.Id,
            InteractedWorldId = target.WorldId,
            InteractionHeld = held,
        };
        var bytes = MessageCodec.BuildEvent(_refl, "entity-interact", msg);
        _bot.Send(bytes, LiteNetLib.DeliveryMethod.ReliableOrdered);
        _bot.Pump(120, cancellation);
        Console.WriteLine($"[交互] → entity-interact {bytes.Length}B target={target.Id.ToString()[..8]} world={target.WorldId.ToString()[..8]}");
    }

    /// <summary>走到实体旁边并交互</summary>
    public bool HarvestOne(ServerEntityModel target)
    {
        Console.WriteLine($"\n[采集] 目标 Id={target.Id.ToString()[..8]} Base={target.BaseId.ToString()[..8]} Pos=({target.Position.X:F0},{target.Position.Y:F0})");

        // 走到旁边（保留 40px）
        float dx = target.Position.X - _ctrl.Position.X;
        float dy = target.Position.Y - _ctrl.Position.Y;
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d > 48f)
        {
            float stop = Math.Max(0f, d - 40f);
            float tx = _ctrl.Position.X + dx / d * stop;
            float ty = _ctrl.Position.Y + dy / d * stop;
            Console.WriteLine($"[采集] 走过去 ({tx:F0},{ty:F0}) 距离 {d:F0}px");
            _nav.MoveTo(tx, ty);
        }

        _ctrl.Direction = (float)Math.Atan2(dy, dx);
        Interact(target);
        _picked.Add(target.Id);
        return true;
    }
}
