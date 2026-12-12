using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Candide;
using Candide.ActionInProgress;
using Candide.Entities.Controllers.Legacy;
using Candide.Entities.Controllers.Other;
using Candide.Entities.PlayerState;
using Candide.GameModels;
using Candide.GameModels.Helpers;
using Candide.GameModels.Models.Constructions;
using Candide.GameModels.Systems;
using Candide.Input.Controllers;
using Candide.PlayerMode;
using Candide.PlayerMode.Construction;
using Candide.World;
using CandideCreator.Shared.Helpers;
using CandideServer.Helpers;
using CandideServer.Toolkit;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared.Data;
using Shared.Entity;
using Shared.Models.Construction;
using Shared.Models.Interaction;
using Shared.Text;

namespace RomesteadGuard;

internal sealed class NativeBuildWork(CompanionWorkOrder order) : INativeCompanionWork
{
    const int NearbyTiles = 8;
    const float Tile = 16f;
    const float NearbyPixels = NearbyTiles * Tile;
    static readonly Lazy<Dictionary<string, string>> ChineseNames = new(LoadChineseNames);
    ConstructionModel? recipe;
    ConstructionSite? site;
    EntityWrapper? bench, supply;
    Guid? liftedByWork;
    Point center, placedTile;
    string? effectiveId;
    bool openedBench, awaitingSite, checkedInitialSite;
    long placementTime, missingSince, nextPress, lastHammer;
    enum Step { Bench, Pickup, Carry, Start, Hammer }
    Step? watchedStep;
    Guid watchedTarget;
    long lastAdvance;
    float bestRemaining;

    public WorkStep Tick(EntityWrapper self, EntityWrapper leader, NativeCombatInput input)
    {
        input.Set(Vector2.Zero, Vector2.Zero, false, false);
        if (WorldHandler.Mode != WorldHandler.WorldMode.Exterior)
            return WorkStep.Fail("建造台蓝图需要在地表施工。");
        if (recipe == null)
        {
            string target = order.Target.Trim();
            var matches = GameState.ConstructionRecipes.Select(ConstructionDataBase.GetConstructionOrNull)
                .OfType<ConstructionModel>().Where(IsBlueprint).Where(m => MatchesName(m, target)).ToArray();
            if (matches.Length != 1)
                return WorkStep.Fail(matches.Length == 0 ? $"没有已解锁的建造蓝图「{target}」。" : "有多个同名蓝图，请使用蓝图 ID。");
            recipe = matches[0];
            center = (leader.Position2 / Tile).ToPoint();
            var plan = new PlacingConstruction(recipe.Id);
            effectiveId = plan.ConstructionId;
            site = FindSite(plan.SubSelectedConstruction?.Constructions);
        }
        if (site != null) return WorkAtSite(self, input);
        if (awaitingSite)
        {
            site = FindSite();
            if (site != null) return WorkAtSite(self, input);
            return Environment.TickCount64 - placementTime < 8000 ? WorkStep.Running("等待房主确认工地。") :
                WorkStep.Fail($"未收到地格 ({placedTile.X}, {placedTile.Y}) 的工地确认。");
        }
        if (Globals.Game.ModeManager is BigModeManager mode)
        {
            if (!openedBench || mode.WorkbenchEntity != bench) return WorkStep.Fail("随从正在使用其他界面。");
            if (mode.SubMode != SubMode.Construction) mode.EnterSubMode(SubMode.Construction);
            return Place(self, leader);
        }
        if (bench == null || bench.Removed)
        {
            var target = order.X.HasValue ? new Point(order.X.Value, order.Y!.Value) : center;
            var near = target.ToVector2() * Tile;
            bench = GameState.Entities.Values.Where(e => !e.Removed && e.WorldId == self.WorldId &&
                e.Controller is WorkbenchController or UpgradesTableController or LogisticsTableController &&
                Vector2.DistanceSquared(e.Position2, near) <= 32 * Tile * 32 * Tile)
                .OrderBy(e => Vector2.DistanceSquared(self.Position2, e.Position2)).FirstOrDefault();
            if (bench == null) return WorkStep.Fail("附近没有建造工作台。可在已有同类工地旁下令续建。");
        }
        if (Globals.Game.PlayerController.NextInteraction?.GetEntityOrNull()?.Id == bench.Id)
        {
            openedBench = true;
            Pulse(input, interact: true);
        }
        else Approach(self, input, bench);
        return Observe(Step.Bench, bench.Id, Vector2.Distance(self.Position2, bench.Position2),
            "前往建造工作台选择蓝图。", "无法接近或打开建造工作台。");
    }

    static bool IsBlueprint(ConstructionModel m) => m.UpgradeLevel == 0 &&
        m.ConstructionUiCategory is ConstructionUiCategory.Buildings or ConstructionUiCategory.Decorations or
            ConstructionUiCategory.Infrastructure or ConstructionUiCategory.Defense &&
        m.Type is ConstructionType.Building or ConstructionType.Entity or ConstructionType.TileEdit or ConstructionType.Decoration;

    static bool MatchesName(ConstructionModel m, string target) =>
        string.Equals(m.Id, target, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(m.Name.GetTranslation(), target, StringComparison.OrdinalIgnoreCase) ||
        ChineseNames.Value.TryGetValue(m.Name.Id, out var chinese) && chinese == target;

    // LocalizationManager.SetLocalization replaces the whole client's language. Read the
    // same key/value file privately so typing a Chinese blueprint also works in an English client.
    static Dictionary<string, string> LoadChineseNames()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = Path.Combine(AppContext.BaseDirectory, "Content", "localization", "locale_zh_CN");
        if (!File.Exists(path)) return names;
        using var reader = new BinaryReader(File.OpenRead(path));
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            var key = reader.ReadString();
            var value = reader.ReadString();
            if (key.EndsWith(ConstructionDataBase.SuffixName, StringComparison.Ordinal))
                names[key] = value;
        }
        return names;
    }

    ConstructionSite? FindSite(string[]? variants = null) => GameState.ConstructionSites.Values
        .Where(s => (s.ConstructionId == effectiveId || variants != null && Array.IndexOf(variants, s.ConstructionId) >= 0) &&
            (awaitingSite ? s.TileBounds.Location == placedTile :
            order.X.HasValue ? s.TileBounds.X == order.X && s.TileBounds.Y == order.Y :
            Vector2.DistanceSquared(s.TileBounds.Location.ToVector2(), center.ToVector2()) <= NearbyTiles * NearbyTiles))
        .OrderBy(s => Vector2.DistanceSquared(s.TileBounds.Location.ToVector2(), center.ToVector2())).FirstOrDefault();

    WorkStep Place(EntityWrapper self, EntityWrapper leader)
    {
        var mode = ConstructionModeManager.Instance;
        bool hasTown = mode.Town != null;
        if (recipe!.RequiresTown && !hasTown ||
            recipe.ConstructionUiCategory == ConstructionUiCategory.Buildings &&
            BuildingDataBase.GetBuildingOrNull(recipe.SpawnedId)?.CanStartTown != !hasTown)
            return WorkStep.Fail("该工作台的城镇条件不允许选择这个蓝图。");
        mode.SetSelectedConstruction(recipe.Id, false);
        var selected = ConstructionModeManager.PlacingConstruction;
        if (selected == null || selected.ConstructionId != effectiveId)
            return WorkStep.Fail("原版工作台未能选中指定蓝图。");
        var bounds = selected.SpaceInfo.GetMainArea.TileBounds;
        foreach (var point in CandidateTiles(self, leader, bounds.Size))
        {
            var rect = new Rectangle(point, bounds.Size);
            var middle = TileBoundsHelper.GetCenteredPositionFromTileBounds(rect);
            float range = RtsPlayerInputController.DefaultMaxDistance * RtsPlayerInputController.Instance.MaxDistanceMultiplier;
            if (Vector2.DistanceSquared(self.Position2, middle) > range * range || !InMap(selected, point) ||
                GameState.ConstructionSites.Values.Any(s => s.TileBounds.Intersects(rect)) ||
                GameState.Buildings.Values.Any(b => b.Model.TileBounds.Intersects(rect)) ||
                GameState.Decorations.Values.Any(d => d.Model.TileBounds.Intersects(rect)) ||
                ConstructionHelper.IsValidConstructionPosition(selected.SpaceInfo, point) != ServerConstructionHelper.ConstructionValidEnum.Valid)
                continue;
            if (selected.PlacingConstructionData.ConstructionType == ConstructionType.TileEdit &&
                ContainsRoad(rect)) continue;
            var biome = mode.ConstructingHandler.GetBiomeCategory(bounds, point);
            if (!selected.PlacingConstructionData.HasConditionsMet(point, biome)) continue;
            if (!selected.Place(point, mode.Town?.Id, biome))
                return WorkStep.Fail("原版建造台拒绝放置此工地。");
            placedTile = point;
            awaitingSite = true;
            placementTime = Environment.TickCount64;
            CloseBench();
            return WorkStep.Running($"已提交地格 ({point.X}, {point.Y}) 的工地。");
        }
        return WorkStep.Fail(order.X.HasValue ? "指定地格无法放置该蓝图，请检查占用、地形、城镇和工作台距离。" :
            "主人周围八格内没有满足该蓝图条件的空地。");
    }

    static bool InMap(PlacingConstruction plan, Point point)
    {
        var tiles = GameState.WorldTiles;
        if (tiles == null) return false;
        foreach (var area in plan.SpaceInfo.Areas)
        {
            var rect = area.TileBounds;
            if ((long)point.X + rect.Left < 0 || (long)point.Y + rect.Top < 0 ||
                (long)point.X + rect.Right > tiles.GetLength(0) || (long)point.Y + rect.Bottom > tiles.GetLength(1)) return false;
        }
        return true;
    }

    static bool ContainsRoad(Rectangle rect)
    {
        for (int y = rect.Top; y < rect.Bottom; y++)
            for (int x = rect.Left; x < rect.Right; x++)
                if (TileDataBase.Grounds[(uint)GameState.WorldTiles[x, y].Ground].Flags.HasFlag(GroundTileFlags.Road)) return true;
        return false;
    }

    IEnumerable<Point> CandidateTiles(EntityWrapper self, EntityWrapper leader, Point size)
    {
        if (order.X.HasValue)
        {
            yield return new Point(order.X.Value, order.Y!.Value);
            yield break;
        }
        var playerFeet = (leader.Position2 / Tile).ToPoint();
        var companionFeet = (self.Position2 / Tile).ToPoint();
        var requirements = ConstructionDataBase.GetConstructionOrMissing(effectiveId).ConstructionMaterialsRequirement;
        var loose = GameState.Entities.Values.Where(e => !e.Removed && e.WorldId == self.WorldId &&
            !e.CarrierId.HasValue && e.ConstructionMaterials is { IsEmpty: false } &&
            !GameState.ConstructionSites.Values.Any(s => s.TileBounds.Contains((e.Position2 / Tile).ToPoint())))
            .ToArray();
        var spots = new List<(Point Tile, bool Supplied, float Distance)>();
        for (int y = -NearbyTiles; y <= NearbyTiles; y++)
            for (int x = -NearbyTiles; x <= NearbyTiles; x++)
            {
                if (x * x + y * y > NearbyTiles * NearbyTiles) continue;
                var rect = new Rectangle(new Point(center.X + x, center.Y + y), size);
                if (rect.Contains(playerFeet) || rect.Contains(companionFeet)) continue;
                var middle = TileBoundsHelper.GetCenteredPositionFromTileBounds(rect);
                bool supplied = GameState.Config.DisableConstructionMaterialRequirements ||
                    requirements.MaterialAmounts.All(kv =>
                        loose.Where(e => rect.Contains((e.Position2 / Tile).ToPoint()) ||
                            e.Carriable && Vector2.DistanceSquared(middle, e.Position2) <= NearbyPixels * NearbyPixels)
                        .Sum(e => e.ConstructionMaterials!.GetAmountForResource(kv.Key)) >= kv.Value);
                spots.Add((rect.Location, supplied, Vector2.DistanceSquared(middle, leader.Position2)));
            }
        foreach (var spot in spots.OrderByDescending(s => s.Supplied).ThenBy(s => s.Distance))
            yield return spot.Tile;
    }

    WorkStep WorkAtSite(EntityWrapper self, NativeCombatInput input)
    {
        var current = site!;
        if (!checkedInitialSite)
        {
            checkedInitialSite = true;
            if (BuiltAt(current, self.WorldId)) return WorkStep.Fail("工地位置已有同类建筑，无法确认此次施工的成品。");
        }
        if (!GameState.ConstructionSites.ContainsKey(current.Id))
        {
            if (BuiltAt(current, self.WorldId))
            {
                string name = ChineseNames.Value.GetValueOrDefault(recipe!.Name.Id, recipe.Name.GetTranslation());
                return WorkStep.Done($"已建成{name} ({current.TileBounds.X}, {current.TileBounds.Y})。");
            }
            if (missingSince == 0) missingSince = Environment.TickCount64;
            return Environment.TickCount64 - missingSince < 8000 ? WorkStep.Running("正在确认完工后的建筑。") :
                WorkStep.Fail("工地已消失，目标位置未检测到完工建筑。");
        }
        var controller = Globals.Game.PlayerController;
        if (controller.CoolerActionInProgress is ConstructActionInProgress action && action.ConstructionSite.Id == current.Id)
        {
            lastHammer = Environment.TickCount64;
            input.WorkHammer(current.Id);
            return Observe(Step.Hammer, current.Id, action.RequiredProgress - action.CurrentProgress,
                $"正在施工 ({current.TileBounds.X}, {current.TileBounds.Y})。", "锤击未产生施工进度，请检查工地状态。");
        }
        // Stock replication may remove the spent resources before removing the site and
        // spawning the result. A temporarily empty site is normal after the final hit.
        if (lastHammer != 0 && Environment.TickCount64 - lastHammer < 6000)
            return WorkStep.Running("等待房主同步施工结果。");
        if (self.CarriedEntity != null && self.CarriedEntity.Id == supply?.Id)
            return Deliver(self, input, current, self.CarriedEntity);
        if (supply != null && supply.CarrierId == self.Id)
            return Observe(Step.Pickup, supply.Id, 0, "正在举起建材。", "原版举起动作未确认完成。");
        var middle = TileBoundsHelper.GetCenteredPositionFromTileBounds(current.TileBounds);
        if (!GameState.Config.DisableConstructionMaterialRequirements)
        {
            ConstructionSitesSystem.UpdateCalculatedMaterials(current);
            var missing = current.ConstructionModel.ConstructionMaterialsRequirement.MaterialAmounts.FirstOrDefault(kv =>
                current.LatestCalculatedMaterialsCount!.GetAmountForResource(kv.Key) < kv.Value);
            if (missing.Key != null)
            {
                if (self.CarriedEntity != null) return WorkStep.Fail("随从正搬着其他物体，无法搬运建材。");
                if (supply == null || supply.Removed || supply.CarrierId.HasValue ||
                    current.TileBounds.Contains((supply.Position2 / Tile).ToPoint()) ||
                    supply.ConstructionMaterials?.GetAmountForResource(missing.Key) is not > 0)
                {
                    supply = GameState.Entities.Values.Where(e => !e.Removed && e.WorldId == self.WorldId &&
                        e.Carriable && !e.CarrierId.HasValue && e.ConstructionMaterials?.GetAmountForResource(missing.Key) > 0 &&
                        Vector2.DistanceSquared(e.Position2, middle) <= NearbyPixels * NearbyPixels &&
                        !GameState.ConstructionSites.Values.Any(s => s.TileBounds.Contains((e.Position2 / Tile).ToPoint())))
                        .OrderBy(e => Vector2.DistanceSquared(self.Position2, e.Position2)).FirstOrDefault();
                }
                var label = ConstructionResourcesDataBase.GetConstructionResourceOrMissing(missing.Key).Name.GetTranslation();
                if (supply == null)
                {
                    int need = missing.Value - current.LatestCalculatedMaterialsCount!.GetAmountForResource(missing.Key);
                    return WorkStep.Fail($"工地 ({current.TileBounds.X}, {current.TileBounds.Y}) 缺少{label} ×{need}，八格内没有可搬运的材料。");
                }
                return PickUp(self, input, supply, label);
            }
        }
        if (controller.NextInteraction?.Type == InteractionType.ConstructionSite &&
            controller.NextInteraction.InteractionTarget is ConstructionSite next && next.Id == current.Id &&
            current.CanBuild == ServerConstructionHelper.ConstructionValidEnum.Valid)
            Pulse(input, interact: true);
        else Walk(self, input, SiteApproach(self, current));
        return Observe(Step.Start, current.Id, Vector2.Distance(self.Position2, middle),
            $"前往工地 ({current.TileBounds.X}, {current.TileBounds.Y}) 开工。",
            $"无法在工地旁取得施工交互，地块状态为 {current.CanBuild}。");
    }

    WorkStep PickUp(EntityWrapper self, NativeCombatInput input, EntityWrapper material, string label)
    {
        var delta = material.Position2 - self.Position2;
        var axis = delta.LengthSquared() > 1 ? Vector2.Normalize(delta) : Vector2.Zero;
        var controller = Globals.Game.PlayerController;
        string reason;
        if (controller.NextGrabInteraction == null && GrabActionHelper.TryPlayerGrabActionProximity(self, 18f)?.Id == material.Id)
        {
            if (Pulse(input, grab: true)) liftedByWork = material.Id;
            reason = "已尝试拾取，原版没有确认搬起材料。";
        }
        else if (axis != Vector2.Zero && controller.NextGrabInteraction == null &&
            GrabActionHelper.TryGrabAction(self, axis, 18f, false, true)?.Id == material.Id)
        {
            // The native grab action prioritises its directional check while moving.
            // Use the same movement vector that selected this load.
            if (Pulse(input, grab: true, move: axis * .55f)) liftedByWork = material.Id;
            reason = "已对准材料尝试拾取，原版没有确认搬起。";
        }
        else
        {
            Approach(self, input, material);
            reason = controller.NextGrabInteraction == null ? "找不到能接近并拾取材料的位置。" : "附近的其他交互对象挡住了拾取位置。";
        }
        return Observe(Step.Pickup, material.Id, delta.Length(), $"前往搬运{label}。", reason);
    }

    long IdleTime => watchedStep.HasValue ? Environment.TickCount64 - lastAdvance : 0;

    WorkStep Observe(Step step, Guid target, float remaining, string status, string failure)
    {
        if (watchedStep != step || watchedTarget != target || remaining < bestRemaining - 2f)
        {
            watchedStep = step;
            watchedTarget = target;
            bestRemaining = remaining;
            lastAdvance = Environment.TickCount64;
        }
        if (IdleTime < 12000) return WorkStep.Running(status);
        GuardLog.Write($"work-stalled step={step} target={target} best={bestRemaining:F1} remaining={remaining:F1} " +
            $"self={Globals.Game.Player.Position2} state={Globals.Game.PlayerController.StateMachine.CurrentStateName}");
        return WorkStep.Fail(failure + "连续 12 秒没有进展。");
    }

    // Walking to a solid entity's center can end a full navigation step short of
    // grabbing distance. Use an unobstructed last step, then try another side.
    void Approach(EntityWrapper self, NativeCombatInput input, EntityWrapper target)
    {
        var delta = target.Position2 - self.Position2;
        if (delta.LengthSquared() > 1 && IdleTime < 1700)
        {
            var axis = Vector2.Normalize(delta);
            if (GuardNavigation.ClearLine(self, self.Position2, self.Position2 + axis * Math.Min(delta.Length(), 3f)))
            {
                input.Set(axis, axis, false, false);
                return;
            }
        }
        var reach = new Vector2(target.Shape.BoundingBox.Width + self.Shape.BoundingBox.Width,
            target.Shape.BoundingBox.Height + self.Shape.BoundingBox.Height) * .5f + new Vector2(2f);
        var sides = new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY };
        var spots = sides.Select(dir => target.Position2 + dir * reach)
            .OrderBy(p => Vector2.DistanceSquared(self.Position2, p)).ToArray();
        Walk(self, input, spots[(int)(IdleTime / 2000 % spots.Length)]);
    }

    Vector2 SiteApproach(EntityWrapper self, ConstructionSite current)
    {
        var lo = current.AreaTopLeft;
        var hi = current.AreaBottomRight;
        var p = self.Position2;
        var x = Math.Clamp(p.X, lo.X + 4f, hi.X - 4f);
        var y = Math.Clamp(p.Y, lo.Y + 4f, hi.Y - 4f);
        var sides = new[] { new Vector2(lo.X - 8f, y), new Vector2(hi.X + 8f, y),
            new Vector2(x, lo.Y - 8f), new Vector2(x, hi.Y + 8f) };
        return sides.OrderBy(pos => Vector2.DistanceSquared(p, pos)).ElementAt((int)(IdleTime / 2000 % sides.Length));
    }

    WorkStep Deliver(EntityWrapper self, NativeCombatInput input, ConstructionSite current, EntityWrapper load)
    {
        var centerPos = TileBoundsHelper.GetCenteredPositionFromTileBounds(current.TileBounds);
        var unit = VectorExtension.DirectionToOrthonormalVector(Globals.Game.PlayerController.GetIntDirection());
        var reach = new Vector2(self.Shape.BoundingBox.Width + load.Shape.BoundingBox.Width,
            self.Shape.BoundingBox.Height + load.Shape.BoundingBox.Height) / 2;
        var drop = self.Position2 + unit * reach;
        if (current.TileBounds.Contains((drop / Tile).ToPoint()) && Globals.Game.PlayerController.StateMachine.CurrentStateName == "CarryState")
            Pulse(input, grab: true);
        else Walk(self, input, centerPos);
        return Observe(Step.Carry, load.Id, Vector2.Distance(self.Position2, centerPos),
            $"正在把建材搬到 ({current.TileBounds.X}, {current.TileBounds.Y})。", "无法把材料搬到工地或在工地内安全放下。");
    }

    static bool BuiltAt(ConstructionSite current, Guid world)
    {
        var m = current.ConstructionModel;
        var rect = current.TileBounds;
        switch (m.Type)
        {
            case ConstructionType.Building:
                return GameState.Buildings.Values.Any(b => b.Model.ConstructionId == m.Id && b.Model.TileBounds == rect);
            case ConstructionType.Decoration:
                return GameState.Decorations.Values.Any(d => d.Model.ConstructionId == m.Id && d.Model.TileBounds == rect);
            case ConstructionType.Entity:
                var p = TileBoundsHelper.GetCenteredPositionFromTileBounds(rect) + new Vector2(m.SpawnOffset.X, m.SpawnOffset.Y);
                return Guid.TryParse(m.SpawnedId, out var id) && GameState.Entities.Values.Any(e =>
                    !e.Removed && e.WorldId == world && e.BaseGuid == id && Vector2.DistanceSquared(e.Position2, p) < 4f);
            case ConstructionType.TileEdit:
                if (!int.TryParse(m.SpawnedId, out int ground)) return false;
                for (int y = rect.Top; y < rect.Bottom; y++)
                    for (int x = rect.Left; x < rect.Right; x++)
                        if ((int)GameState.WorldTiles[x, y].Ground != ground) return false;
                return true;
            default: return false;
        }
    }

    static void Walk(EntityWrapper self, NativeCombatInput input, Vector2 target)
    {
        var move = GuardNavigation.Towards(self, target);
        input.Set(move, target - self.Position2, false, false);
    }

    bool Pulse(NativeCombatInput input, bool interact = false, bool grab = false, Vector2 move = default)
    {
        if (Environment.TickCount64 < nextPress) return false;
        nextPress = Environment.TickCount64 + 250;
        input.Set(move, move, false, false, interact, grab);
        return true;
    }

    void CloseBench()
    {
        if (openedBench && Globals.Game.ModeManager is BigModeManager mode && mode.WorkbenchEntity == bench)
        {
            if (mode.SubMode == SubMode.Construction) ConstructionModeManager.Instance.Exit();
            else mode.Exit();
        }
        openedBench = false;
    }

    public void Stop(NativeCombatInput input)
    {
        CloseBench();
        if (site != null) input.CancelHammer(site.Id);
        if (liftedByWork.HasValue && Globals.Game?.Player is { } self && self.WorldId == order.World &&
            self.CarriedId == liftedByWork && self.CarriedEntity?.CarrierId == self.Id)
            input.DropWorkMaterial(self, liftedByWork.Value);
        input.Clear();
    }
}
