using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;

namespace Wayfinder;

public sealed partial class Plugin
{
    // A reroute discards the travel leg, but must not forget the columns which just failed.
    private NpcLanding? npcLanding;

    private Objective? LiveLandingTarget(Objective goal)
    {
        if (goal.Territory != zone) return null;
        // Ground-targeted key items have a verified placement instead of a selectable actor.
        if (goal.GroundTarget)
            return selected != null && selected.Id == goal.GroundUse!.Quest &&
                selected.Sequence == goal.GroundUse.Stage && run.Current(selected, reader.ReadProgress(selected))
                ? goal : null;
        var kind = NpcLanding.Scenery(goal) ? ObjectKind.EventObj : ObjectKind.EventNpc;
        if (goal.ObjectId != 0)
        {
            var obj = objects.SearchById(goal.ObjectId);
            return obj is { Address: not 0, IsTargetable: true } && obj.ObjectKind == kind &&
                obj.GameObjectId == goal.ObjectId && obj.BaseId == goal.DataId && Expedition.Valid(obj.Position)
                ? goal with { Position = obj.Position } : null;
        }

        // A distant issuer can have only a placement when the trip begins.
        // Bind for landing only, without changing the quest or choosing among duplicates.
        Objective? actor = null;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != kind || obj.BaseId != goal.DataId || obj.Address == 0 ||
                !obj.IsTargetable || obj.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                !Expedition.Valid(obj.Position) || Vector3.DistanceSquared(obj.Position, goal.Position) > 36) continue;
            if (actor != null) return null;
            actor = goal with { Position = obj.Position, ObjectId = obj.GameObjectId };
        }
        return actor;
    }

    private void LandingNote(string detail, bool fault = false)
    {
        Note(detail);
#if JOURNAL
        WayJournal.Note("同层降落", detail, fault);
#endif
    }

    private void RejectLanding(SpatialTrip trip, string reason, bool landed)
    {
        var plan = trip.Npc!;
        plan.Reject(landed ? position : null);
        trip.Landing = trip.TriedDescent = false;
        trip.Riding = ride.Mounted;
        trip.LandingSince = trip.LastAction = trip.SettledSince = 0;
        if (landed) ride.Reset();
        // Forget the provider's old aim even for short sidesteps within its usual retarget threshold.
        nav.Stop();
        var delta = position - plan.Actor.Position;
        LandingNote($"目标 {plan.Actor.DataId} · {reason}，排除该落点（{plan.Failures}）。水平 {new Vector2(delta.X,delta.Z).Length():F1} 米，高差 {delta.Y:F1} 米。", true);
    }

    // True consumes the tick. The original objective remains authoritative for interaction.
    private bool PrepareNpcLanding(SpatialTrip trip, long now, bool offer)
    {
        var goal = trip.Target;
        if (trip.Water || trip.BeforeTransfer || trip.Ground || trip.HuntPoint.HasValue ||
            !NpcLanding.Applies(goal) || trip.Npc == null && !trip.Landing &&
            Vector3.DistanceSquared(position, goal.Position) > 36 * 36) return false;

        var actor = LiveLandingTarget(trip.Npc?.Actor ?? goal);
        // Static scenery may be hidden until another objective is credited.
        // Preserve the normal approach to its placement, never bind a stale instance.
        if (actor == null && NpcLanding.Scenery(goal) && trip.Npc == null && goal.ObjectId == 0)
            return false;
        if (actor == null || !LandingGeometry.Ready)
        {
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            if (trip.ProbeWait == 0) trip.ProbeWait = now;
            var reason = actor == null ? "等待重新确认现场目标" : "等待地形载入后查找同层落点";
            if (now - trip.ProbeWait < 2400) { Note(reason); return true; }
            // Some NPCs are not spawned until the player reaches their marker.
            // Keep discovery on the ground and never descend onto an unverified column.
            if (!ride.Flying && actor == null && goal.ObjectId == 0)
            {
                trip.Npc = null;
                trip.Landing = false;
                trip.Ground = true;
                return false;
            }
            Recover(reason, failure: false);
            return true;
        }
        trip.ProbeWait = 0;
        var key = RecoveryKey;
        if (trip.Npc == null || !trip.Npc.Matches(key, actor))
        {
            if (nav.Running || nav.GroundLeg)
            {
                if (!nav.CanReleaseAtGoal(position, now, retarget: true))
                { Recover("前一条路线已被接管，重新核对目标。", failure: false); return true; }
                nav.StopForInteraction(now);
                return true;
            }
            if (npcLanding == null || !npcLanding.Matches(key, actor))
                npcLanding = new NpcLanding(key, actor);
            trip.Npc = npcLanding;
            trip.Landing = trip.TriedDescent = false;
            trip.LandingSince = trip.LastAction = trip.SettledSince = 0;
        }
        var plan = trip.Npc;
        if (plan.Floor == null)
        {
            if (!plan.Select(position, LandingGeometry.Probe))
            {
                if (!plan.Exhausted) { Note("正在核对目标周围的同层站位。"); return true; }
                const string reason = "目标周围没有其他可用的同层落点";
                if (ride.Flying)
                {
                    // No blind descent. Release the current leg before re-evaluating other routes.
                    if (offer) { mapSpatial = null; DeferOffer(reason); }
                    else RouteFailure(now, reason, exhausted: true);
                    return true;
                }
                trip.Ground = true;
                trip.Npc = null;
                nav.AvoidRealmForWalk();
                LandingNote(reason + "，改走地面路线。", true);
                return false;
            }
            if (plan.Floor is not { } floor) return true;
            LandingNote($"目标 {actor.DataId} · 已核实同层落点 ({floor.X:F2}, {floor.Y:F2}, {floor.Z:F2})，飞到落点上方再降落。");
        }
        trip.Point = plan.Aim;
        if (!trip.Landing && !ride.Flying && !ride.Pending && !nav.Running &&
            plan.Reached(position, dialog.CanReach(actor)))
            trip.Landing = true;
        return false;
    }

    private bool VerifyNpcTouchdown(SpatialTrip trip, long now)
    {
        if (trip.Npc is not { } plan) return true;
        if (ride.Mounted || ride.Pending || ride.Flying || ride.Transition ||
            objects.LocalPlayer is not { IsDead: false, IsCasting: false }) return false;
        if (trip.SettledSince == 0) trip.SettledSince = now;
        var actor = LiveLandingTarget(plan.Actor);
        if (actor == null || !plan.Matches(RecoveryKey, actor))
        {
            if (now - trip.SettledSince >= 600)
                Recover("落地后目标实例或位置有变化，重新核对现场。", failure: false);
            return false;
        }
        bool reachable = actor.Emote is { } emote
            ? emote.InRange(position, actor.Position)
            : dialog.CanReach(actor);
        if (plan.Reached(position, reachable))
        {
            npcLanding = null;
            LandingNote($"目标 {actor.DataId} · 落地后已确认在同层交互范围。");
            return true;
        }
        // Do not reject a valid spot while dismount and targetability settle.
        if (now - trip.SettledSince < 600) return false;
        RejectLanding(trip, MathF.Abs(position.Y - actor.Position.Y) > 1.65f
            ? "着地楼层与目标不符" : "落地后无法交互", landed: true);
        return false;
    }
}
