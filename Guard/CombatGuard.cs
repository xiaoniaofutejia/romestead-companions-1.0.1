using System;
using System.Collections.Generic;
using Candide;
using Candide.Database.Doodad;
using Candide.Entities.Controllers.BoarController;
using Candide.Entities.Controllers.BushCrabController;
using Candide.Entities.Controllers.RatController;
using Candide.Entities.PlayerState;
using Candide.Entities.PlayerState.PlayerStates;
using Candide.GameModels;
using Candide.GameModels.Helpers;
using CandideCreator.Shared.Collision;
using CandideCreator.Shared.Helpers;
using Microsoft.Xna.Framework;
using RomesteadCompanion;
using Shared.Entity;
using Shared.Entity.Components;
using Shared.Models.Items;

namespace RomesteadGuard;

internal sealed class CombatGuard
{
    const float GuardRadius = 7 * 16f;
    const float Leash = 11 * 16f;
    const float FollowDistance = 4 * 16f;
    const float FollowRestartMargin = 12f;
    const float FollowRestartDistance = FollowDistance + FollowRestartMargin;
    const float FollowPacingBuffer = 8f;
    readonly record struct FollowContext(Guid Actor, Guid World, int Leader, CompanionBehavior Mode);
    FollowContext? previousFollow;
    readonly HashSet<Guid> usedCues = new();
    readonly HashSet<Guid> activeCues = new();
    Dictionary<Guid, int> previousEnemyStates = new(), currentEnemyStates = new();
    readonly LootCollection _loot = new();
    readonly CloseFormation _formation = new();
    EntityWrapper? focus;
    Guid? focusId;
    Guid? meleeInputTarget;
    Guid? dashInputThreat;
    float lastTargetHealth;
    float lastSelfHealth;
    Guid selfId;
    float strikeDelay;
    float rollDelay;
    string? lastState;

    public CompanionActivity Tick(NativeCombatInput input, int leaderId, CompanionBehavior behavior, float dt)
    {
        var self = Globals.Game?.Player;
        var controller = Globals.Game?.PlayerController;
        if (self == null || self.Removed || self.Health <= 0 || controller?.StateMachine == null ||
            leaderId == GameState.LocalPlayerId || !GameState.PlayerCharacters.TryGetValue(leaderId, out var player) ||
            player.Dead || player.Character.WorldId != self.WorldId)
        {
            Suspend(input);
            return CompanionActivity.WaitingForLeader;
        }

        bool close = (behavior & CompanionBehavior.CloseFollow) != 0;
        var followContext = new FollowContext(self.Id, self.WorldId, leaderId, behavior);
        // A moving follower can finish closing the gap. Once stopped, let the leader
        // get a little farther ahead before starting another stride.
        float followThreshold = close ? CloseFormation.StandOff : FollowDistance;
        bool continuingFollow = previousFollow == followContext;
        if (!continuingFollow)
            followThreshold += close ? CloseFormation.ResumeDistance : FollowRestartMargin;
        float followThresholdSquared = followThreshold * followThreshold;
        // Only an actual follow input this tick carries the approach into the next one.
        previousFollow = null;
        if (player.Entity is not { Removed: false } leader)
        {
            Suspend(input);
            var position = player.Character.Position;
            var destination = new Vector2(position.X, position.Y);
            bool canFollow = close || (behavior & (CompanionBehavior.Follow | CompanionBehavior.Combat)) != 0;
            if (canFollow && controller.StateMachine.CurrentStateName == "NormalState" &&
                Vector2.DistanceSquared(self.Position2, destination) > followThresholdSquared)
                return Follow(input, self, destination, followContext);
            return CompanionActivity.WaitingForLeader;
        }
        if (leader.Health <= 0 || leader.WorldId != self.WorldId)
        {
            Suspend(input);
            return CompanionActivity.WaitingForLeader;
        }

        if (selfId != self.Id)
        {
            Reset();
            selfId = self.Id;
            lastSelfHealth = self.Health;
        }

        bool combat = (behavior & CompanionBehavior.Combat) != 0;
        if (!close) _formation.Reset();
        bool follow = combat || (behavior & CompanionBehavior.Follow) != 0;
        bool pickup = (behavior & CompanionBehavior.Pickup) != 0;
        strikeDelay -= dt;
        rollDelay -= dt;
        bool hurt = self.Health < lastSelfHealth;
        lastSelfHealth = self.Health;
        string state = controller.StateMachine.CurrentStateName;
        if (combat && state != lastState && (state == "DashState" || IsMeleeSwing(state)))
        {
            var inputTarget = state == "DashState" ? dashInputThreat : meleeInputTarget;
            var attribution = inputTarget.HasValue ? $" target={inputTarget.Value}" : "";
            GuardLog.Write($"native-state {state} self={self.Id}{attribution}");
        }
        // The scene has sampled the preceding tick's button pulse by this point.
        meleeInputTarget = dashInputThreat = null;
        lastState = state;
        if (combat && focus is { Removed: false } && focus.Id == focusId)
        {
            float health = focus.Health;
            if (health < lastTargetHealth)
                GuardLog.Write(FormattableString.Invariant($"observed-target-health {focusId} {lastTargetHealth:R}->{health:R}"));
        }

        EntityWrapper? target = null;
        EntityWrapper? incoming = null;
        float targetScore = float.MaxValue;
        float dangerDistance = float.MaxValue;
        bool unsafeToLoot = false;
        activeCues.Clear();
        currentEnemyStates.Clear();
        if (combat || pickup || close)
        {
            // The collision query returns a shared list. Finish scanning before any navigation queries.
            foreach (var enemy in self.System.GetEntitiesInCircleArea(self.Position2, Leash + GuardRadius))
            {
                if (!IsEnemy(enemy, self, leader)) continue;
                float toSelf = Vector2.Distance(enemy.Position2, self.Position2);
                float toLeader = Vector2.Distance(enemy.Position2, leader.Position2);
                unsafeToLoot |= toSelf <= GuardRadius || toLeader <= GuardRadius;
                if (combat)
                {
                    bool cue = ObserveAttack(enemy, self, toSelf);
                    if (cue) activeCues.Add(enemy.Id);
                    bool reactingToHit = hurt && enemy.TargetOfAggro == self && toSelf <= 40f;
                    if ((cue || reactingToHit) && !usedCues.Contains(enemy.Id) && toSelf < dangerDistance)
                    {
                        incoming = enemy;
                        dangerDistance = toSelf;
                    }
                }
                if (!combat && !close) continue;
                if (toLeader > GuardRadius) continue;
                float score = toLeader + toSelf * 0.25f;
                if (enemy.TargetOfAggro == leader) score -= 16f;
                if (enemy.Id == focusId) score -= 8f;
                if (score >= targetScore) continue;
                targetScore = score;
                target = enemy;
            }
        }
        (previousEnemyStates, currentEnemyStates) = (currentEnemyStates, previousEnemyStates);
        usedCues.IntersectWith(activeCues);
        if (target != null && target.Id != focusId)
            GuardLog.Write($"guard-target {target.Controller.GetType().Name} id={target.Id} leaderGap={Vector2.Distance(target.Position2, leader.Position2):0} selfGap={Vector2.Distance(target.Position2, self.Position2):0}");
        focus = target;
        focusId = target?.Id;
        if (target != null) lastTargetHealth = target.Health;

        // Each tick has one movement owner. A defensive roll interrupts a swing.
        if (incoming != null && rollDelay <= 0 && (state == "NormalState" || IsMeleeSwing(state)) &&
            AttackState.CheckDash(self) && PlayerDashHandler.CheckCanEnter(self))
        {
            var escape = GuardNavigation.Evade(self, incoming, leader);
            if (escape != Vector2.Zero)
            {
                usedCues.Add(incoming.Id);
                rollDelay = 0.5f;
                _loot.ClearTarget();
                dashInputThreat = incoming.Id;
                GuardLog.Write($"intent dash self={self.Id} from={incoming.Id} cue={incoming.Controller.State}");
                input.Set(escape, escape, false, true);
                return CompanionActivity.Dodging;
            }
        }

        if (state != "NormalState")
        {
            _loot.ClearTarget();
            input.Clear();
            if (combat && state == "DashState") return CompanionActivity.Dodging;
            return combat && IsMeleeSwing(state) ? CompanionActivity.Fighting : CompanionActivity.Holding;
        }

        float leaderDistance = Vector2.DistanceSquared(self.Position2, leader.Position2);
        EntityWrapper? gaitLeader = null;
        if (!close && follow && leaderDistance <= FollowRestartDistance * FollowRestartDistance
            && leader.Controller is PlayerAnimationController { MovementKeysPressed: true })
        {
            var leaderVelocity = new Vector2(leader.Velocity.X, leader.Velocity.Y);
            var toLeader = leader.Position2 - self.Position2;
            if (Vector2.Dot(leaderVelocity, toLeader) > 12f * MathF.Sqrt(leaderDistance))
            {
                // The leader is walking or running away. Keep pace through the ordinary
                // stopping radius instead of sprinting up to it and releasing each time.
                gaitLeader = leader;
                float paceThreshold = continuingFollow ? FollowDistance - FollowPacingBuffer : FollowDistance;
                followThresholdSquared = paceThreshold * paceThreshold;
            }
        }
        if (combat && target != null && leaderDistance <= Leash * Leash)
        {
            _loot.ClearTarget();
            var delta = target.Position2 - self.Position2;
            float distance = delta.Length();
            var aim = distance > 0.01f ? delta / distance : Vector2.UnitX;
            float range = MeleeRange(controller, self);
            // In close mode approach the owner's side of the encounter and let the attacker come into reach.
            if (close && (range <= 0f || distance > range ||
                leaderDistance > CloseFormation.EngagementDistance * CloseFormation.EngagementDistance))
                return GuardLeader(input, self, leader, target, false, range <= 0f);
            if (range <= 0f)
            {
                if (leaderDistance > followThresholdSquared)
                    return Follow(input, self, leader.Position2, followContext, gaitLeader);
                input.Clear();
                return CompanionActivity.NeedMeleeWeapon;
            }
            if (distance > range)
            {
                input.Set(GuardNavigation.Towards(self, target.Position2), aim, false, false);
                return CompanionActivity.Fighting;
            }
            bool attack = strikeDelay <= 0 && controller.AttackCooldown <= 0;
            if (attack)
            {
                strikeDelay = 0.3f;
                meleeInputTarget = target.Id;
                GuardLog.Write($"intent melee self={self.Id} target={target.Id} distance={distance:0.#}");
            }
            input.Set(Vector2.Zero, aim, attack, false);
            return CompanionActivity.Fighting;
        }

        if (close) return GuardLeader(input, self, leader, target, pickup && !unsafeToLoot, false);
        if (follow && leaderDistance > followThresholdSquared)
            return Follow(input, self, leader.Position2, followContext, gaitLeader);

        if (pickup && !unsafeToLoot && leaderDistance <= FollowDistance * FollowDistance)
        {
            var movement = _loot.FindMovement(self, leader, FollowDistance);
            if (movement != Vector2.Zero)
            {
                input.Set(movement, movement, false, false);
                return CompanionActivity.PickingUp;
            }
        }
        else _loot.ClearTarget();

        input.Clear();
        return CompanionActivity.Holding;
    }

    CompanionActivity GuardLeader(NativeCombatInput input, EntityWrapper self, EntityWrapper leader,
        EntityWrapper? threat, bool pickup, bool needMeleeWeapon)
    {
        var move = _formation.Move(self, leader, threat, out var facing, out var post);
        if (move != Vector2.Zero || !pickup) _loot.ClearTarget();
        if (move != Vector2.Zero)
        {
            input.Set(move, facing, false, false);
            return CompanionActivity.Following;
        }
        if (pickup)
        {
            move = _loot.FindMovement(self, leader, CloseFormation.EngagementDistance, post);
            if (move != Vector2.Zero)
            {
                input.Set(move, facing, false, false);
                return CompanionActivity.PickingUp;
            }
        }
        // At rest the native controller turns to the aim stick. Let the landing
        // frame keep its travel direction before turning towards the formation.
        if (threat == null && (new Vector2(self.Velocity.X, self.Velocity.Y).LengthSquared() > 4f ||
            (self.Controller as PlayerAnimationController)?.AnimationStateMachine?.CurrentState?.StateName == "stopping"))
            facing = self.Direction.DirectionToVector2();
        input.Set(Vector2.Zero, facing, false, false);
        return needMeleeWeapon ? CompanionActivity.NeedMeleeWeapon : CompanionActivity.Holding;
    }

    CompanionActivity Follow(NativeCombatInput input, EntityWrapper self, Vector2 destination, FollowContext context,
        EntityWrapper? gaitLeader = null)
    {
        _loot.ClearTarget();
        var move = GuardNavigation.Towards(self, destination);
        input.Set(gaitLeader == null ? move : NativeCombatInput.MatchLeaderGait(move, gaitLeader), move, false, false);
        if (move == Vector2.Zero) return CompanionActivity.Holding;
        previousFollow = context;
        return CompanionActivity.Following;
    }

    public void Suspend(NativeCombatInput input)
    {
        Reset();
        input.Clear();
    }

    internal static bool WorkThreat(EntityWrapper self, EntityWrapper leader)
    {
        bool Near(Vector2 center)
        {
            foreach (var enemy in self.System.GetEntitiesInCircleArea(center, GuardRadius))
                if (Vector2.DistanceSquared(center, enemy.Position2) <= GuardRadius * GuardRadius &&
                    IsEnemy(enemy, self, leader)) return true;
            return false;
        }
        return Near(leader.Position2) || Near(self.Position2);
    }

    static bool IsEnemy(EntityWrapper enemy, EntityWrapper self, EntityWrapper leader)
    {
        // The client removes Aggressive from network replicas after cloning their definitions.
        const Component required = Component.Health | Component.Controller | Component.Faction;
        return !enemy.Removed && enemy != self && enemy != leader && enemy.WorldId == self.WorldId &&
            (enemy.Mask & required) == required && enemy.Health > 0 && enemy.Controller != null &&
            enemy.FactionMask != FactionMask.None && !enemy.FactionMask.HasAnyFlags(FactionMask.Player | self.FactionMask) &&
            DoodadDatabaseManager.TryGetEntityBaseData(enemy.BaseGuid, out var definition) &&
            (definition.Mask & Component.Aggressive) != 0 &&
            // Passive wildlife also tracks players that it intends to flee.
            (enemy.FactionMask != FactionMask.Wildlife ||
                AttackReachesSelf(enemy, self, Vector2.Distance(enemy.Position2, self.Position2)) ||
                AttackReachesSelf(enemy, leader, Vector2.Distance(enemy.Position2, leader.Position2)));
    }

    bool ObserveAttack(EntityWrapper enemy, EntityWrapper self, float distance)
    {
        var controller = enemy.Controller;
        if (controller is not (RatController or BushCrabController))
            return AttackReachesSelf(enemy, self, distance);

        // The same animation can remain active after impact. Use an observed transition
        // from the preceding scan so an enemy newly entering view cannot replay an old cue.
        int state = controller.State;
        currentEnemyStates[enemy.Id] = state;
        if (!previousEnemyStates.TryGetValue(enemy.Id, out int previous) || previous == state ||
            self.Shape is not CollisionCircle player) return false;
        var delta = self.Position2 - enemy.Position2;
        var movement = new Vector2(self.Velocity.X, self.Velocity.Y);
        float angle = enemy.Direction.DirectionToAngle();
        if (controller is BushCrabController)
        {
            float range = AttackRange(enemy, 34f);
            if (state == 5)
            {
                // The ambush strikes east and west at the same time regardless of facing.
                var atHit = delta + movement * 0.32f;
                return ConeTouches(atHit, 0f, range, 0.6f, player.Radius) ||
                    ConeTouches(atHit, MathHelper.Pi, range, 0.6f, player.Radius);
            }
            if (state != 2) return false;
            const float first = 0.32f / 1.1f, second = first + 0.16f / 1.1f;
            return ConeTouches(delta + movement * first, angle + 0.4f, range, 0.4f, player.Radius) ||
                ConeTouches(delta + movement * second, angle - 0.4f, range, 0.6f, player.Radius);
        }

        if (state != 4 || enemy.Shape is not CollisionCircle rat) return false;
        bool small = enemy.Name == "rat";
        if (!small && enemy.Name is not ("rat_big" or "rat_giant")) return false;
        float delay = small ? 0.3f : 0.2f;
        float travel = delay * (small ? 160f : 100f);
        var atBite = delta + movement * delay;
        var forward = enemy.Direction.DirectionToVector2();
        float lateral = forward.X * atBite.Y - forward.Y * atBite.X;
        float radii = rat.Radius + player.Radius;
        if (MathF.Abs(lateral) <= radii)
        {
            // A rat's leap stops on contact before its bite cone is cast.
            float contact = Vector2.Dot(atBite, forward) - MathF.Sqrt(radii * radii - lateral * lateral);
            travel = MathHelper.Clamp(contact, 0f, travel);
        }
        return ConeTouches(atBite - forward * travel, angle, AttackRange(enemy, small ? 20f : 16f),
            small ? 0.8f : 1f, player.Radius);
    }

    static float AttackRange(EntityWrapper enemy, float range) => (enemy.Mask & Component.Stats) != 0
        ? enemy.Stats.GetCalculatedWeaponAttackRange(range) : range;

    static bool ConeTouches(Vector2 offset, float angle, float range, float width, float radius)
    {
        // Distance from the player's collision circle to the closest point of the finite sector.
        float bearing = MathHelper.WrapAngle(MathF.Atan2(offset.Y, offset.X) - angle);
        float closestAngle = angle + MathHelper.Clamp(bearing, -width / 2f, width / 2f);
        var ray = new Vector2(MathF.Cos(closestAngle), MathF.Sin(closestAngle));
        var closest = ray * MathHelper.Clamp(Vector2.Dot(offset, ray), 0f, range);
        return Vector2.DistanceSquared(offset, closest) <= radius * radius;
    }

    static bool AttackReachesSelf(EntityWrapper enemy, EntityWrapper self, float distance)
    {
        var controller = enemy.Controller;
        if (controller is BoarController)
        {
            // The long charge publishes state 3 and moves along its replicated velocity.
            // The ordinary bite (state 4) has zero spell delay in the shipped boar definition.
            if (controller.State != 3 || enemy.Shape is not CollisionCircle boar || self.Shape is not CollisionCircle player)
                return false;
            var velocity = new Vector2(enemy.Velocity.X, enemy.Velocity.Y);
            if (velocity == Vector2.Zero) return false;
            var toSelf = self.Position2 - enemy.Position2;
            float contactRadius = boar.Radius + player.Radius;
            float separation = toSelf.LengthSquared() - contactRadius * contactRadius;
            if (separation > 0f)
            {
                var relativeVelocity = velocity - new Vector2(self.Velocity.X, self.Velocity.Y);
                float approach = Vector2.Dot(toSelf, relativeVelocity);
                if (!(approach > 0f)) return false;
                float discriminant = approach * approach - relativeVelocity.LengthSquared() * separation;
                if (discriminant < 0f) return false;
                // First contact of two moving circles, using the near root of the quadratic.
                float contactTime = separation / (approach + MathF.Sqrt(discriminant));
                const float lookAheadSeconds = 0.25f;
                if (!(contactTime <= lookAheadSeconds)) return false;
                toSelf -= relativeVelocity * contactTime;
            }
            // Native boar collisions only trigger the attack in its forward 60-degree half-angle.
            return Vector2.Dot(enemy.Direction.DirectionToVector2(), toSelf.NormalizeReturnSafe()) >= 0.5f;
        }
        var victim = enemy.TargetOfAggro;
        return AttackReachesSelf(controller.GetType().Name, controller.State, enemy.Velocity.Z,
            distance, enemy.Direction, self.Position2 - enemy.Position2, victim == null ? null : victim == self);
    }

    static bool AttackReachesSelf(string controllerName, int state, float verticalSpeed,
        float distance, float direction, Vector2 toSelf, bool? targetsSelf)
    {
        float reach = controllerName switch
        {
            // A running wolf enters its bite lunge with an upward impulse of 60 px/s.
            "WolfController" when state == 2 && verticalSpeed > 12f => 55f,
            "GoatController" when state == 3 => 50f,
            "SkeletonWarriorController" when state is 2 or 4 => 54f,
            "SkeletonArcherController" when state == 5 => 160f,
            "FallenSpearController" when state == 2 => 144f,
            "FallenController" or "FallenSwordController" or "FallenCrawlerController" or
                "FallenCenturionController" or "FallenBloatController" or "SatyrBarbarianController"
                when state == 2 => 42f,
            "SatyrTinyController" or "SmallScorpionController" or "BearController" when state == 3 => 46f,
            _ => 0f
        };
        if (reach <= 0 || distance > reach) return false;
        if (distance < 1f) return true;
        float angle = direction * MathHelper.PiOver2;
        var forward = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        float facing = Vector2.Dot(forward, toSelf / distance);
        // Regular movement updates omit the aggro target. A stale target cannot rule out a direct attack.
        return facing >= (reach > 64f || targetsSelf == false ? 0.94f : targetsSelf == true ? 0.35f : 0.75f);
    }

    static float MeleeRange(PlayerController controller, EntityWrapper self)
    {
        // The lumber axe occupies its own tool slot. An empty main hand uses native unarmed combat.
        var hand = PlayerEquipmentHelper.GetMainHandWeapon();
        if (hand == null) return UnarmedAttackState.Range * 0.9f;
        var weapon = hand.Data.Equippable?.WeaponStats;
        if (weapon == null) return 0;
#if !ROMESTEAD_PUBLIC_MOD
        if (RomesteadWeapons.LongSpearRegistry.IsLongSpear(hand.BaseDataId))
            return self.Stats.GetCalculatedWeaponAttackRange(
                RomesteadWeapons.LongSpearMoves.NextReach(controller, hand.Id, weapon.BaseAttackRange)) * 0.9f;
#endif
        return weapon.Class.Type switch
        {
            WeaponTypeEnum.Unarmed => UnarmedAttackState.Range * 0.9f,
            WeaponTypeEnum.Sword or WeaponTypeEnum.Dagger or WeaponTypeEnum.Sledgehammer or WeaponTypeEnum.Spear =>
                self.Stats.GetCalculatedWeaponAttackRange(weapon.BaseAttackRange) * 0.9f,
            _ => 0
        };
    }

    static bool IsMeleeSwing(string state) => state is "UnarmedAttackState" or "SwordAttackState" or
        "DaggerAttackState" or "SledgehammerAttackState" or "SpearAttackState";

    void Reset()
    {
        previousFollow = null;
        _formation.Reset();
        selfId = Guid.Empty;
        usedCues.Clear();
        previousEnemyStates.Clear();
        currentEnemyStates.Clear();
        _loot.ClearTarget();
        focus = null;
        focusId = meleeInputTarget = dashInputThreat = null;
        lastState = null;
        strikeDelay = rollDelay = 0;
    }
}
