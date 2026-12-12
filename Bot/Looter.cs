using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using Shared.Models.Items;

namespace RomesteadBot;

/// <summary>
/// 拾取地面掉落物 + 读背包。
///
/// 关键协议事实（反编译 CandideServer 确认）：
///
///   1) 拾取【全自动】，服务端每帧扫描，玩家不需要发任何消息：
///      见 WorldItemServerManager 的 WorldItemCollision 循环：
///        RectangleF aabb = new RectangleF(0,0,48,48)
///        对每个 JoinedPlayer：
///          aabb.X = 玩家.X - 24 ; aabb.Y = 玩家.Y - 24
///          在该 AABB 内查 WorldToWorldItemTreeMap
///          再要求 Vector2.Distance(掉落物, 玩家) &lt;= 24f
///          冷却 0.6s（PriorityPlayer 0.3s / AntiPriorityPlayer 2s）
///          → TryLootWorldItem(...) 直接进背包
///      ⇒ 所以"拾取"这个动作 = 走到掉落物 24px 以内。
///
///   2) 读背包用 get 请求：
///        key = "inventory-get-simple-inventory"
///        req = GetSimpleInventoryMessage { Guid InventoryId }
///        resp= GetSimpleInventoryResponse { SharedInventoryModel Model }
///
///   3) 背包 Id 来源：存档里的 CharacterModel.CharacterInventoryModel.InventoryId
///
/// 掉落物来源：chunk 推送的 ChunkDataMessage.WorldItems
/// </summary>
public class Looter
{
    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly CharacterController _ctrl;
    readonly Navigator _nav;


    /// <summary>服务端拾取半径</summary>
    public const float PickupRadius = 24f;

    public Looter(BotClient bot, CandideReflection refl, CharacterController ctrl, Navigator nav)
    {
        _bot = bot; _refl = refl; _ctrl = ctrl; _nav = nav;
    }

    /// <summary>收集 chunk 里的地面掉落物（按 ItemInstanceId 去重）</summary>
    public List<WorldItemModel> CollectWorldItems()
    {
        var seen = new Dictionary<Guid, WorldItemModel>();
        foreach (var m in _nav.Terrain.AllChunks())
        {
            if (m.WorldItems == null) continue;
            foreach (var w in m.WorldItems)
            {
                if (w == null) continue;
                var key = w.ItemInstanceId ?? w.Id;
                seen[key] = w;
            }
        }
        return new List<WorldItemModel>(seen.Values);
    }

    /// <summary>找最近的掉落物</summary>
    public WorldItemModel FindNearest(float maxDist = 900f)
    {
        WorldItemModel best = null;
        float bestD = maxDist;
        foreach (var w in CollectWorldItems())
        {
            // 白名单过滤：只考虑允许拾取的物品
            if (!PickupFilter.IsAllowed(w.DataId)) continue;
            float dx = w.Position.X - _ctrl.Position.X;
            float dy = w.Position.Y - _ctrl.Position.Y;
            float d = (float)Math.Sqrt(dx * dx + dy * dy);
            if (d < bestD) { bestD = d; best = w; }
        }
        return best;
    }

    /// <summary>按白名单筛选后的掉落物列表（供调用方排序/选择）</summary>
    public List<WorldItemModel> FindAllAllowed(float maxDist = 900f)
    {
        var result = new List<WorldItemModel>();
        foreach (var w in CollectWorldItems())
        {
            if (!PickupFilter.IsAllowed(w.DataId)) continue;
            float dx = w.Position.X - _ctrl.Position.X;
            float dy = w.Position.Y - _ctrl.Position.Y;
            if ((float)Math.Sqrt(dx * dx + dy * dy) <= maxDist) result.Add(w);
        }
        return result;
    }

    /// <summary>走到掉落物上（服务端会自动拾取）</summary>
    public bool GoPickup(WorldItemModel item, CancellationToken cancellation = default)
    {
        float dx = item.Position.X - _ctrl.Position.X;
        float dy = item.Position.Y - _ctrl.Position.Y;
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        Console.WriteLine($"[拾取] 目标 {item.DataId} x{item.StackCount} 距离 {d:F0}px");

        if (d > 8f)
        {
            if (!_nav.MoveTo(item.Position.X, item.Position.Y, cancellation: cancellation))
            {
                Console.WriteLine("[拾取] 走不到目标位置");
                return false;
            }
        }
        // 站在上面等服务端自动拾取（冷却 0.6s）
        _ctrl.Idle(1000, cancellation);
        return true;
    }

    /// <summary>读背包（get 请求）</summary>
    public SharedInventoryModel GetInventory(Guid inventoryId, int timeoutMs = 2500, CancellationToken cancellation = default)
    {
        ushort id = _bot.ReserveRequestId();
        SharedInventoryModel model = null;
        Exception err = null;

        void Read(ushort hid, byte[] payload, bool gz)
        {
            if (hid != id) return;
            try
            {
                var resp = MessageCodec.Decode<CandideServer.MessageModels.Inventories.GetSimpleInventoryResponse>(_refl, payload, gz);
                model = resp?.Model?.Id == inventoryId ? resp.Model : null;
            }
            catch (Exception e) { err = e; }
        }

        _bot.OnResponse += Read;
        try
        {
            var req = MessageCodec.BuildGetRequest(_refl, id, "inventory-get-simple-inventory",
                new CandideServer.MessageModels.Inventories.GetSimpleInventoryMessage { InventoryId = inventoryId });
            _bot.Send(req, LiteNetLib.DeliveryMethod.ReliableOrdered);
            _bot.PumpUntil(() => model != null || err != null, timeoutMs, cancellation);
        }
        finally { _bot.OnResponse -= Read; }

        if (err != null) Console.WriteLine("[背包] 解码失败: " + err.Message);
        return model;
    }

    /// <summary>背包内容压成可比较字符串</summary>
    public static string Describe(SharedInventoryModel inv)
    {
        if (inv == null) return "<null>";
        if (inv.InventorySlots == null) return "<no slots>";
        var parts = new List<string>();
        foreach (var s in inv.InventorySlots)
        {
            if (s == null) continue;
            // Data 是 [Unmanaged]/internal set，反序列化后可能为 null；
            // BaseDataId 是 readonly 字段，始终可用。
            var id = !string.IsNullOrEmpty(s.BaseDataId) ? s.BaseDataId : s.Data?.Id;
            if (string.IsNullOrEmpty(id)) continue;
            parts.Add($"{id}x{s.StackCount}");
        }
        parts.Sort(StringComparer.Ordinal);
        return parts.Count == 0 ? "<empty>" : string.Join(", ", parts);
    }

    /// <summary>背包物品总件数</summary>
    public static int CountItems(SharedInventoryModel inv)
    {
        if (inv?.InventorySlots == null) return 0;
        int n = 0;
        foreach (var s in inv.InventorySlots)
        {
            if (s == null) continue;
            var id = !string.IsNullOrEmpty(s.BaseDataId) ? s.BaseDataId : s.Data?.Id;
            if (string.IsNullOrEmpty(id)) continue;
            n += s.StackCount;
        }
        return n;
    }
}
