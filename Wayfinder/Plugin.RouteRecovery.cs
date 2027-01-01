using System.Numerics;

namespace Wayfinder;

public sealed partial class Plugin
{
    private GroundApproach? lastApproach;

    // Only a fully exhausted same-zone walk may generate a new local aim.
    // The relay is released by the same stop path as the underlying lease.
    private TravelState MoveQuestGround(Objective target, long now, bool offer = false, bool adjust = false)
    {
        const string situation = "同区地面路线受阻";
        var scope = RecoveryKey;
        var relay = nav.GroundRelay;
        if (relay is { } active && (adjust || !active.Plan.Matches(scope, target) ||
            ride.Flying || ride.InWater || ride.Transition || zone != target.Territory))
        {
            nav.StopForInteraction(now);
            return TravelState.Waiting;
        }

        var state = relay is { } step
            ? nav.Move(position, step.Position, 1f, now)
            : nav.Move(position, target, now, adjust, offer ? WayNavigation.StandSite.Issuer : WayNavigation.StandSite.TaskActor);

        if (relay is { } current)
        {
            if (state == TravelState.Arrived)
            {
                Attempt(situation, current.Tactic, AttemptResult.Confirmed, target.DataId);
#if JOURNAL
                WayJournal.Note("地面接近点已到达", $"任务 {scope.Quest} {current.Tactic}，继续核对原目标");
#endif
                // Never return Arrived for the intermediate point.
                return TravelState.Waiting;
            }
            if (state == TravelState.Blocked)
                Attempt(situation, current.Tactic, nav.Exhausted ? AttemptResult.Rejected : AttemptResult.NoReply,
                    target.DataId);
        }
        if (state != TravelState.Blocked || !nav.Exhausted || adjust || target.Probe ||
            target.Territory != zone || zone == 0 || ride.Flying || ride.InWater || ride.Transition ||
            scope.Actor == 0 || scope.Actor != identity.ContentId || scope.Quest == 0 || scope.Issuer != offer ||
            nav.ManualMovement || UnsettledTravel || UnsettledMapTravel || procurement != null ||
            dialog.InEvent || dialog.RecoveryWindow || crystals.ConfirmPending || ferry.Occupied)
            return state;

        // Spatial trips may outlive the last live-object snapshot. A refreshed
        // actor or a changed objective takes precedence over another detour.
        if (!RouteStillCurrent(scope, target))
        {
            Recover("路线受阻后发现任务进度或现场对象已变化，重新选择原任务目标。", failure: false);
            return TravelState.Waiting;
        }
        if (lastApproach == null || !lastApproach.Matches(scope, target) || !lastApproach.Recent(now))
            lastApproach = new(scope, target, position, now);
        var nextStep = nav.TryRelay(lastApproach, position, now, tactic => Experience(situation, tactic));
        if (nextStep is not { } nextRelay)
        {
#if JOURNAL
            WayJournal.Note("未找到新的地面接近点", $"任务 {scope.Quest} 区域 {zone} " +
                $"已试 {lastApproach.Attempts} 处，目标与角色高差 {target.Position.Y - position.Y:F1} 米");
#endif
            return state;
        }
        nav.GroundRelay = nextRelay;
        Attempt(situation, nextRelay.Tactic, AttemptResult.Proposed, target.DataId);
#if JOURNAL
        WayJournal.Note("更换地面接近点", $"任务 {scope.Quest} 区域 {zone} 接取 {offer} " +
            $"{nextRelay.Tactic} 距原目标 {Vector3.Distance(target.Position, nextRelay.Position):F1} 米 " +
            $"相对原目标高差 {nextRelay.Position.Y - target.Position.Y:F1} 米");
#endif
        var result = nav.Move(position, nextRelay.Position, 1f, now);
        if (result == TravelState.Blocked)
            Attempt(situation, nextRelay.Tactic, nav.Exhausted ? AttemptResult.Rejected : AttemptResult.Unavailable, target.DataId);
        else if (nav.Running) Attempt(situation, nextRelay.Tactic, AttemptResult.Sent, target.DataId);
        return result == TravelState.Arrived ? TravelState.Waiting : result;
    }

    private bool RouteStillCurrent(RecoveryPolicy.Scope scope, Objective target)
    {
        var active = reader.ReadJournal().FirstOrDefault(q => q.Id == scope.Quest);
        if (scope.Issuer)
            return active == null && !reader.Completed(scope.Quest) &&
                seeking is { } entry && entry.Id == scope.Quest && SameAnchor(FindIssuer(entry));
        if (active == null || !run.Current(active, reader.ReadProgress(active))) return false;
        if (target.ObjectId != 0)
            return objects.Any(actor => actor.Address != 0 && actor.GameObjectId == target.ObjectId &&
                actor.BaseId == target.DataId && actor.IsTargetable &&
                Vector3.DistanceSquared(actor.Position, target.Position) <= 4);
        if (target.DataId == 0 || target.GateTo != 0 || target.Discovered) return true;
        return reader.ReadObjectives(active, zone, position).Any(SameAnchor);

        bool SameAnchor(Objective live) => Expedition.Same(target, live) &&
            live.ObjectId == target.ObjectId && Vector3.DistanceSquared(live.Position, target.Position) <= 4;
    }
}
