using System;
using Candide.Entities.PlayerState;
using CandideCreator.Shared.Collision;
using CandideCreator.Shared.Helpers;
using Microsoft.Xna.Framework;
using Shared.Entity;

namespace RomesteadGuard;

internal sealed class CloseFormation
{
    internal const float StandOff = 22f;
    internal const float EngagementDistance = 38f;
    internal const float ResumeDistance = 8f;
    const float ArrivalDistance = 4f;

    // Prefer the front. If a wall closes that slot, try the shoulders, flanks, then rear.
    static readonly Vector2[] Bearings =
    {
        Vector2.UnitX, new(.7071068f, .7071068f), new(.7071068f, -.7071068f),
        Vector2.UnitY, -Vector2.UnitY, -Vector2.UnitX
    };

    bool approaching, matchingStride, waitingAhead;

    public void Reset() => approaching = matchingStride = waitingAhead = false;

    internal Vector2 Move(EntityWrapper self, EntityWrapper leader, EntityWrapper? threat,
        out Vector2 facing, out Vector2 post)
    {
        var velocity = new Vector2(leader.Velocity.X, leader.Velocity.Y);
        bool walking = velocity.LengthSquared() > 12f * 12f &&
            (leader.Controller is not PlayerAnimationController player || player.MovementKeysPressed);
        facing = walking ? Vector2.Normalize(velocity) : leader.Direction.DirectionToVector2();
        float threatDistance = float.PositiveInfinity;
        if (threat != null)
        {
            var toThreat = threat.Position2 - leader.Position2;
            threatDistance = toThreat.Length();
            if (threatDistance > .01f) facing = toThreat / threatDistance;
        }

        float clearance = (leader.Shape as CollisionCircle)?.Radius ?? 6f;
        clearance += (self.Shape as CollisionCircle)?.Radius ?? 6f;
        clearance += 1f;
        // A short lead while walking keeps the guard moving with the player.
        float gap = StandOff + (walking && threat == null ? Math.Min(8f, velocity.Length() * .08f) : 0f);
        gap = Math.Max(clearance + 2f, Math.Min(gap, threatDistance * .5f));
        var lateral = new Vector2(-facing.Y, facing.X);
        if (Vector2.Dot(self.Position2 - leader.Position2, lateral) < 0f) lateral = -lateral;
        foreach (var bearing in Bearings)
        {
            if (bearing.X * gap >= threatDistance) continue;
            var axis = facing * bearing.X + lateral * bearing.Y;
            post = leader.Position2 + axis * gap;
            // Start at the edge of the two bodies. An obstacle between the leader and
            // an otherwise free post also rules it out (notably at thin cave walls).
            if (!GuardNavigation.ClearLine(self, leader.Position2 + axis * clearance, post)) continue;
            var toPost = post - self.Position2;
            if (walking && threat == null && toPost.LengthSquared() <= StandOff * StandOff)
            {
                float forward = Vector2.Dot(toPost, facing);
                // Keep walking beside a moving post. Chasing its last sampled position
                // alternates full movement and release even when both players walk steadily.
                if (forward <= ResumeDistance)
                {
                    waitingAhead = -forward > (waitingAhead ? 2f : 12f);
                    if (waitingAhead) { matchingStride = true; approaching = false; return Vector2.Zero; }
                    var stride = facing * 12f + (toPost - facing * forward);
                    if (GuardNavigation.ClearLine(self, self.Position2, self.Position2 + stride))
                    {
                        matchingStride = true;
                        approaching = false;
                        return NativeCombatInput.MatchLeaderGait(Vector2.Normalize(stride), leader);
                    }
                }
            }
            // The moving post leads the resting post by up to eight pixels. A guard
            // already in front can finish its stride there without stepping backwards.
            if (!walking && threat == null && matchingStride && toPost.LengthSquared() <= 16f * 16f &&
                Vector2.Dot(self.Position2 - leader.Position2, axis) >= clearance)
            {
                waitingAhead = approaching = false;
                return Vector2.Zero;
            }
            matchingStride = waitingAhead = false;
            float tolerance = approaching ? ArrivalDistance : ResumeDistance;
            approaching = Vector2.DistanceSquared(self.Position2, post) > tolerance * tolerance;
            return approaching ? GuardNavigation.Towards(self, post) : Vector2.Zero;
        }

        // If none of the slots around the leader is accessible, keep up without pushing into them.
        Reset();
        post = self.Position2;
        return Vector2.DistanceSquared(self.Position2, leader.Position2) > EngagementDistance * EngagementDistance
            ? GuardNavigation.Towards(self, leader.Position2) : Vector2.Zero;
    }
}
