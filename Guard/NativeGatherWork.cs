using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide;
using Candide.Entities.Controllers.BarbequeController;
using Candide.Entities.Controllers.Legacy;
using Candide.Entities.Controllers.Other;
using Candide.Entities.Controllers.Other.Veins;
using Candide.Entities.PlayerState.PlayerStates;
using Candide.GameModels;
using Candide.GameModels.Helpers;
using Candide.GameModels.Models;
using Candide.World;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared;
using Shared.Data;
using Shared.Entity;
using Shared.Entity.Components;
using Shared.Models.Interaction;
using Shared.Models.Items;
using Shared.Text;

namespace RomesteadGuard;

internal sealed class NativeGatherWork(CompanionWorkOrder order) : INativeCompanionWork
{
    const float SearchRadius = 12 * 16f;
    enum Method { Cut, Mine, Forage, Crop, Pickup }
    sealed record Source(Method Method, string Label, Vector2 Position, Guid Id, string Resource, ClientCropModel? Crop = null);
    static readonly Guid GrapeVine = new("4fc6934f-b70b-4612-94eb-8c96d7620764");
    static readonly Guid AxeStump = new("b853ded0-ba88-4ec5-9531-e64654c5a9f4");

    readonly string request = Normalize(order.Target);
    readonly HashSet<Guid> originalDrops = new();
    readonly HashSet<string> cropProducts = new(StringComparer.Ordinal);
    string[] pickupRules = [];
    Source? source;
    long firstAction, nextAction, progressTime, lastLootRules, waitingForProducts;
    float previousHealth, bestDistance = float.MaxValue;
    bool sawSwing;

    internal static string Normalize(string name) => name.Trim().ToLowerInvariant() switch
    {
        "" or "资源" or "附近资源" => "",
        "木材" or "原木" or "木头" or "木料" or "树" or "砍树" or "tree" or "wood" or "lumber" => "resource:lumber",
        "石料" or "石头" or "石块" or "采石" or "stone" or "rock" => "resource:stone",
        "矿" or "矿脉" or "矿石" or "采矿" or "挖矿" => "ore",
        "铜" or "铜矿" or "铜矿石" or "copper" or "copper_vein" => "resource:copper",
        "锡" or "锡矿" or "锡矿石" or "tin" or "tin_vein" => "resource:tin",
        "铁" or "铁矿" or "铁矿石" or "iron" or "iron_vein" => "resource:iron",
        "银" or "银矿" or "银矿石" or "silver" or "silver_vein" => "resource:silver",
        "金" or "金矿" or "金矿石" or "gold" or "gold_vein" => "resource:gold",
        "煤" or "煤矿" or "煤炭" or "coal" or "coal_vein" or "resource:coal" => "material:coal",
        "浆果" or "野浆果" or "野莓" or "莓果" or "berries" => "wild_berries",
        "葡萄" or "葡萄藤" or "grapevine" or "grape_vine" => "grape",
        "树桩斧" or "树桩里的斧头" => "axe_in_stump",
        "作物" or "成熟作物" => "crop",
        "橄榄" => "olive",
        "小麦" => "wheat",
        "木棍" or "树枝" or "木枝" or "stick" => "material:wood_stick",
        "燧石碎片" => "material:flint_shard",
        "掉落物" or "地面物品" or "物品" => "pickup",
        var id => id
    };

    public WorkStep Tick(EntityWrapper self, EntityWrapper leader, NativeCombatInput input)
    {
        long now = Environment.TickCount64;
        if (source == null)
        {
            ReadPickupRules(now);
            source = FindSource(self, leader);
            if (source == null)
                return WorkStep.Fail("主人附近十二格内没有符合条件的采集目标。作物须成熟，掉落物须在拾取白名单内。");
            progressTime = now;
        }
        var target = source;
        if (Vector2.DistanceSquared(leader.Position2, target.Position) > SearchRadius * SearchRadius)
            return WorkStep.Fail("主人已离开采集范围。");
        // A single swing can destroy a small node before the next work tick.
        if (firstAction != 0 && target.Method is Method.Cut or Method.Mine &&
            Globals.Game.PlayerController.StateMachine.CurrentStateName is "UnarmedAttackState" or "SwordAttackState" or
                "DaggerAttackState" or "SpearAttackState" or "SledgehammerAttackState") sawSwing = true;

        switch (target.Method)
        {
            case Method.Pickup:
                return Pickup(self, input, target, now);
            case Method.Crop:
                var crop = target.Crop!;
                if (!GameState.Crops.TryGetValue(crop.TilePosition, out var current) || current != crop || crop.Removed || !crop.IsGrown)
                    return firstAction != 0 ? ConfirmProducts(self, input, target, now)
                        : WorkStep.Fail("靠近前作物已被采收或移除。");
                return Interact(self, input, target, now);
        }

        bool present = GameState.Entities.TryGetValue(target.Id, out var entity) && !entity.Removed && entity.WorldId == self.WorldId;
        if (target.Method == Method.Forage)
        {
            if (!present) return WorkStep.Fail("采集点已消失，未能确认结果。");
            if (entity!.Controller.State == 1)
                return firstAction != 0 ? WorkStep.Done($"已采集 {target.Label}，采集点已采尽。")
                    : WorkStep.Fail("靠近前目标已被其他玩家采集。");
            return Interact(self, input, target, now);
        }
        if (present && entity!.Controller is TreeController { State: 1 or 2 or 3 or 4 })
            return firstAction != 0 && sawSwing ? ConfirmProducts(self, input, target, now) : WorkStep.Fail("靠近前树已倒下。");
        if (!present || entity!.Health <= 0f)
        {
            return firstAction != 0 && sawSwing ? ConfirmProducts(self, input, target, now) : WorkStep.Fail("未能确认挥动工具时目标仍在。");
        }
        return Strike(self, entity, input, target, now);
    }

    public void Stop(NativeCombatInput input) => input.Clear();

    Source? FindSource(EntityWrapper self, EntityWrapper leader)
    {
        Source? nearest = null;
        float closest = float.MaxValue;
        void Consider(Source candidate)
        {
            float distance = Vector2.DistanceSquared(candidate.Position, self.Position2);
            if (distance >= closest || !InArea(candidate.Position)) return;
            nearest = candidate;
            closest = distance;
        }
        bool InArea(Vector2 p) => Vector2.DistanceSquared(p, leader.Position2) <= SearchRadius * SearchRadius;

        foreach (var entity in GameState.Entities.Values)
        {
            if (entity.Removed || entity.WorldId != self.WorldId || Math.Abs(entity.PositionZ - self.PositionZ) > 16f ||
                (entity.Mask & Component.Controller) == 0 || !InArea(entity.Position2)) continue;
            switch (entity.Controller)
            {
                case TreeController tree when request == ResourceIds.Lumber && tree.State == -1 && entity.Health > 0:
                    Consider(new(Method.Cut, "原木", entity.Position2, entity.Id, ResourceIds.Lumber));
                    break;
                case SkinnyTreeController when request == "material:wood_stick" && entity.Health > 0 &&
                    (entity.BaseGuid == EntityIds.CypressGuid || entity.BaseGuid == EntityIds.SkinnyTreeGuid):
                    Consider(new(Method.Cut, "木棍", entity.Position2, entity.Id, request));
                    break;
                case VeinController when entity.Health > 0:
                    if (Vein(entity.Name) is { } node && (request == node.Id || (request == "ore" && node.Id != ResourceIds.Stone)))
                        Consider(new(Method.Mine, node.Label, entity.Position2, entity.Id, node.Id));
                    break;
                case BerryBushController when entity.Controller.State != 1 && (entity.Mask & Component.Interactable) != 0:
                    if (request is "" or "wild_berries")
                        Consider(new(Method.Forage, "野浆果", entity.Position2, entity.Id, "wild_berries"));
                    break;
                case HarvestableObjectController when entity.Controller.State != 1 && (entity.Mask & Component.Interactable) != 0:
                    var kind = entity.BaseGuid == GrapeVine ? "grape" : entity.BaseGuid == AxeStump ? "axe_in_stump" :
                        entity.Name.Equals("blackberry (poi)", StringComparison.OrdinalIgnoreCase) ? "wild_berries" : null;
                    if (kind != null && (request == kind || request == "" && kind != "axe_in_stump"))
                        Consider(new(Method.Forage, kind switch { "grape" => "葡萄藤", "wild_berries" => "野莓", _ => "树桩斧" }, entity.Position2, entity.Id, kind));
                    break;
            }
        }
        if (WorldHandler.Mode == WorldHandler.WorldMode.Exterior)
        {
            foreach (var crop in GameState.Crops.Values)
                if (!crop.Removed && crop.IsGrown && InArea(crop.WorldPosition) &&
                    (request is "" or "crop" || MatchId(crop.Data.Id)))
                    Consider(new(Method.Crop, crop.Data.Id, crop.WorldPosition, Guid.Empty, crop.Data.Id, crop));
        }
        foreach (var client in GameState.WorldItems.Values)
        {
            var item = client.WorldItem;
            if (!item.InRest || Math.Abs(item.Position.Z - self.PositionZ) > 16f ||
                !InArea(new(item.Position.X, item.Position.Y)) || !Allowed(item.DataId)) continue;
            var data = ItemDataBase.GetItemDataOrNull(item.DataId);
            if (request is "" or "pickup" || MatchId(item.DataId) ||
                data != null && string.Equals(data.Name.GetTranslation(), order.Target, StringComparison.OrdinalIgnoreCase))
                Consider(new(Method.Pickup, data?.Name.GetTranslation() ?? item.DataId, new(item.Position.X, item.Position.Y), item.Id, item.DataId));
        }
        return nearest;
    }

    bool MatchId(string id) => request == id || request == id[(id.LastIndexOf(':') + 1)..];

    internal static (string Id, string Label)? Vein(string name) => name.ToLowerInvariant() switch
    {
        "rock_round_big" or "rock_round_small" => (ResourceIds.Stone, "石料"),
        "copper_vein" => ("resource:copper", "铜矿"),
        "tin_vein" => ("resource:tin", "锡矿"),
        "iron_vein" => ("resource:iron", "铁矿"),
        "silver_vein" => ("resource:silver", "银矿"),
        "gold_vein" => ("resource:gold", "金矿"),
        "coal_vein" => ("material:coal", "煤矿"),
        _ => null
    };

    WorkStep ConfirmProducts(EntityWrapper self, NativeCombatInput input, Source target, long now)
    {
        input.Clear();
        if (NearbyProducts(self, target).Any(id => !originalDrops.Contains(id)))
            return WorkStep.Done(target.Crop != null ? $"已采收 {target.Label}，已确认作物掉落。" :
                $"已采下 {target.Label}，现场出现了对应的材料。");
        if (waitingForProducts == 0) waitingForProducts = now;
        return now - waitingForProducts < 3500 ? WorkStep.Running("正在确认采集产物。") : WorkStep.Fail("目标状态已变化，未观察到对应产物。");
    }

    IEnumerable<Guid> NearbyProducts(EntityWrapper self, Source target)
    {
        // Coal is a bag item. Metal ores, stones and logs are movable building materials.
        if (target.Resource.StartsWith("material:", StringComparison.Ordinal) || target.Crop != null)
        {
            foreach (var item in GameState.WorldItems.Values)
                if (IsProduct(item.WorldItem.DataId) && Near(item.WorldItem.Position)) yield return item.WorldItem.Id;
            foreach (var (id, receipt) in GameState.LootedWorldItems)
                if (IsProduct(receipt.WorldItem.DataId) && Near(receipt.StartingPosition)) yield return id;
            yield break;
        }
        var defaultId = ConstructionResourcesDataBase.GetConstructionResourceOrNull(target.Resource)?.DefaultBaseGuid;
        foreach (var entity in GameState.Entities.Values)
        {
            if (entity.Removed || entity.WorldId != self.WorldId || (entity.Mask & Component.Movable) == 0 ||
                Vector2.DistanceSquared(entity.Position2, target.Position) > 48f * 48f) continue;
            if (entity.ConstructionMaterials?.GetAmountForResource(target.Resource) > 0 || entity.BaseGuid == defaultId)
                yield return entity.Id;
        }
        bool IsProduct(string id) => target.Crop != null ? cropProducts.Contains(id) : id == target.Resource;
        bool Near(Vector3 p) => Vector2.DistanceSquared(new Vector2(p.X, p.Y), target.Position) <= 48f * 48f;
    }

    WorkStep Interact(EntityWrapper self, NativeCombatInput input, Source target, long now)
    {
        if (firstAction != 0)
        {
            // A regular press is sampled on both press and release by the game's interaction state.
            input.Set(Vector2.Zero, Aim(self, target.Position), false, false);
            return now - firstAction < 2400 ? WorkStep.Running("正在确认采收结果。") : WorkStep.Fail("已按交互键，目标状态未确认改变。");
        }
        var interaction = Globals.Game.PlayerController.NextInteraction;
        if (interaction != null && (target.Crop != null
            ? interaction.Type == InteractionType.Crop && ReferenceEquals(interaction.InteractionTarget, target.Crop)
            : interaction.Type == InteractionType.Entity && interaction.GetEntityOrNull()?.Id == target.Id))
        {
            firstAction = now;
            if (target.Crop is { } crop)
            {
                var table = crop.IsWild ? crop.Data.WildDropTable ?? crop.Data.DropTable : crop.Data.DropTable;
                if (table != null)
                {
                    foreach (var drop in table._itemDrops) cropProducts.Add(drop.ItemId);
                    foreach (var slot in table._dropTableSlots.Values)
                        foreach (var drop in slot.ItemDrops) cropProducts.Add(drop.ItemId);
                }
                originalDrops.UnionWith(NearbyProducts(self, target));
            }
            input.Set(Vector2.Zero, Aim(self, target.Position), false, false, interact: true);
            return WorkStep.Running($"正在采收 {target.Label}。");
        }
        return Approach(self, input, target.Position, target.Position, target.Label, now);
    }

    WorkStep Strike(EntityWrapper self, EntityWrapper entity, NativeCombatInput input, Source target, long now)
    {
        bool cut = target.Method == Method.Cut;
        if (target.Resource != "material:wood_stick" &&
            PlayerEquipmentHelper.GetEquippedItemForType(cut ? EquipmentType.LumberAxe : EquipmentType.Pickaxe) == null)
            return WorkStep.Fail(cut ? "随从需要在工具槽装备伐木斧。" : "随从需要在工具槽装备矿镐。");
        var hand = PlayerEquipmentHelper.GetMainHandWeapon();
        var weapon = hand?.Data.Equippable?.WeaponStats;
        if (hand != null && weapon?.Class.Type is not (WeaponTypeEnum.Unarmed or WeaponTypeEnum.Sword or WeaponTypeEnum.Dagger or WeaponTypeEnum.Spear or WeaponTypeEnum.Sledgehammer))
            return WorkStep.Fail("请将随从主手留空或换上近战武器，以便挥动采集工具。");
        var controller = Globals.Game.PlayerController;
        string state = controller.StateMachine.CurrentStateName;
        if (entity.Health < previousHealth) progressTime = now;
        previousHealth = entity.Health;
        if (firstAction != 0 && now - progressTime > 6500)
            return WorkStep.Fail("已挥动工具，但目标生命值没有继续下降。");
        var surface = entity.Shape?.GetBoundingBoxRectangle(entity.Position2).GetClosestPointOnRect(self.Position2) ?? entity.Position2;
        var aim = Aim(self, entity.Position2);
        // Range is measured from the surface. A standing rock can be several tiles wide.
        float reach = weapon == null || weapon.Class.Type == WeaponTypeEnum.Unarmed ? UnarmedAttackState.Range :
            self.Stats.GetCalculatedWeaponAttackRange(weapon.BaseAttackRange);
        bool closeIn = firstAction != 0 && now - progressTime > 1500;
        float distance = closeIn ? Math.Clamp(reach * .45f, 7f, 12f) : Math.Clamp(reach * .8f, 10f, 20f);
        if (Vector2.DistanceSquared(self.Position2, surface) > (distance + 2f) * (distance + 2f))
            return Approach(self, input, surface - Aim(self, surface) * distance, entity.Position2, target.Label, now);
        bool press = state == "NormalState" && controller.AttackCooldown <= 0f && now >= nextAction;
        if (press)
        {
            if (firstAction == 0)
            {
                firstAction = progressTime = now;
                originalDrops.UnionWith(NearbyProducts(self, target));
            }
            nextAction = now + 400;
        }
        input.Set(Vector2.Zero, aim, press, false);
        return WorkStep.Running(cut ? "正在伐木。" : $"正在开采 {target.Label}。");
    }

    WorkStep Pickup(EntityWrapper self, NativeCombatInput input, Source target, long now)
    {
        if (GameState.LootedWorldItems.TryGetValue(target.Id, out var receipt) && receipt.LootedAmount > 0)
            return receipt.LootingEntityId == self.Id ? WorkStep.Done($"已拾取 {target.Label} ×{receipt.LootedAmount}。") :
                WorkStep.Fail("这份掉落物已被其他角色拾取。");
        if (!GameState.WorldItems.TryGetValue(target.Id, out var item)) return WorkStep.Fail("掉落物已消失，没有随从的拾取记录。");
        if (now - lastLootRules >= 500) ReadPickupRules(now);
        if (!Allowed(item.WorldItem.DataId)) return WorkStep.Fail("该物品当前不在拾取白名单内。");
        var p = item.WorldItem.Position;
        var position = new Vector2(p.X, p.Y);
        if (Vector2.DistanceSquared(self.Position2, position) < 18f * 18f)
        {
            input.Clear();
            if (firstAction == 0) firstAction = now;
            return now - firstAction < 3500 ? WorkStep.Running("正在等待原版自动拾取。") : WorkStep.Fail("未收到拾取记录，请检查背包容量及掉落归属。");
        }
        var move = GuardNavigation.Towards(self, position);
        // Automatic loot can reach other items along the way. Apply the same clearance as passive pickup.
        foreach (var other in GameState.WorldItems.Values)
        {
            var point = other.WorldItem.Position;
            if (Math.Abs(point.Z - self.PositionZ) > 16f || Allowed(other.WorldItem.DataId)) continue;
            var excluded = new Vector2(point.X, point.Y);
            if (Vector2.DistanceSquared(excluded, self.Position2 + move * 6f) < 28f * 28f)
                return WorkStep.Fail("附近有白名单以外的掉落物，无法单独拾取目标。");
        }
        return Approach(self, input, position, position, target.Label, now, move);
    }

    void ReadPickupRules(long now)
    {
        lastLootRules = now;
        string? file = CompanionControl.Read(Path.Combine(AppContext.BaseDirectory, PickupRules.FileName));
        pickupRules = file == null ? [] : PickupRules.Parse(file).ToArray();
    }

    bool Allowed(string id) => pickupRules.Any(rule => PickupRules.Matches(rule, id));

    WorkStep Approach(EntityWrapper self, NativeCombatInput input, Vector2 destination, Vector2 look, string label, long now, Vector2? move = null)
    {
        float remaining = Vector2.Distance(self.Position2, destination);
        if (remaining < bestDistance - 2f)
        {
            bestDistance = remaining;
            progressTime = now;
        }
        if (now - progressTime > 6000) return WorkStep.Fail($"未能接近或选中 {label}，请检查通路。");
        input.Set(move ?? GuardNavigation.Towards(self, destination), Aim(self, look), false, false);
        return WorkStep.Running($"正在接近 {label}。");
    }

    static Vector2 Aim(EntityWrapper self, Vector2 target)
    {
        var diff = target - self.Position2;
        return diff.LengthSquared() > .01f ? Vector2.Normalize(diff) : Vector2.UnitX;
    }
}
