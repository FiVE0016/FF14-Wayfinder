using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using LocalToolkit;
using Lumina.Excel.Sheets;

namespace Wayfinder;

public sealed partial class Plugin
{
    private sealed class PathfinderLeg(RecoveryPolicy.Scope scope, ushort origin, Objective target, long started)
        : Passage(Transport.Pathfinder, scope.Actor, origin, target, started)
    {
        internal RecoveryPolicy.Scope Scope { get; } = scope;
        internal long NextPoll;
    }

    private PathfinderLeg? pathfinderTrip;
    private (RecoveryPolicy.Scope Scope, Objective Target, long Until)? pathfinderRetry;

    // Use full itineraries only for ordinary, verified task coordinates. Preserve
    // local combat pursuit, water/flight transitions, factory crossings and the
    // final adjustment beside an NPC. The IPC takes no fare or mount overrides.
    private bool TryPathfinder(Objective goal, long now, float distance, bool wet, bool offer)
    {
        if (nav.Running || nav.GroundLeg || nav.Stopping || nav.ManualMovement ||
            wet || ride.InWater || ride.Flying || ride.Transition || ride.Restricted || ride.Pending ||
            goal.GateTo != 0 || goal.Kind == GoalKind.Fight || goal.RoamingHunt || zone == 896 ||
            goal.Territory is 0 or 896 || !Expedition.Valid(goal.Position) || goal.Position == default ||
            identity.ContentId == 0 || identity.ContentId != ExecutionOwner || crystals.ConfirmPending ||
            !nav.Pathfinder.Ready) return false;

        var key = RecoveryKey;
        if (key.Issuer != offer || key.Quest == 0 ||
            pathfinderRetry is { } prior && now < prior.Until && key == prior.Scope &&
            Expedition.Same(prior.Target, goal)) return false;
        var remote = goal.Territory != zone;
        if (!WayRoute.Pathfinder(remote, distance,
                remote && options.CrossZones && CurrentFares.Tickets && !PartyTravel,
                !options.Mount && (ride.Mounted || ride.MayMount), !options.Flight && ride.MayFly,
                options.Mount, options.Flight) ||
            data.GetExcelSheet<TerritoryType>().GetRowOrDefault(goal.Territory) is not
                { IsPvpZone: false, ContentFinderCondition.RowId: 0 }) return false;
        if (dialog.ReadInput() != QuestInteraction.InputState.Clear || !nav.FreeForInteraction(now)) return true;
        if (remote && !BeginRemote(goal, CurrentFares, false, now)) return false;

        var result = nav.Pathfinder.GoTo(goal.Territory, goal.Position);
        if (result == PathfinderResult.None) return false;
        if (result == PathfinderResult.Busy) { Note("等待导航空闲。"); return true; }
        if (result == PathfinderResult.Failed)
        {
            pathfinderRetry = (key, goal, now + 30000);
            Note("探路者未受理路线，下一次检查其他可用导航。");
            return true;
        }
        if (result == PathfinderResult.Interrupted)
        {
            Recover("探路者已让出控制，等待重新核实。", failure: false);
            return true;
        }
        pathfinderTrip = new(key, zone, goal, now) { MayCharge = remote };
        var text = offer ? "探路者正在前往任务发放人。" : "探路者正在前往任务目标。";
        if (offer) mapStatus = text;
        Note(text);
#if JOURNAL
        WayJournal.Note("提交探路者行程", $"任务 {key.Quest} 接取 {offer} 跨区 {remote} 地图 {goal.Territory}");
#endif
        return true;
    }

    // Poll before normal movement, mount, casting and territory checks. This leg
    // can legitimately span several maps and change the actor's entity ID.
    private void FollowPathfinder(PathfinderLeg trip, long now)
    {
        if (trip.Scope != RecoveryKey || !Executing ||
            !trip.Scope.Issuer && (run.State != Journey.Travelling || run.Locked is not { } locked ||
                                    !Expedition.Same(locked, trip.Target)))
        {
            ResetInputs();
            return;
        }
        if (now < trip.NextPoll) return;
        trip.NextPoll = now + 150;
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType is 0 or > ushort.MaxValue;
        var actor = loading ? null : objects.LocalPlayer;
        var area = loading ? (ushort)0 : (ushort)client.TerritoryType;
        var observed = trip.Observe(identity.ContentId, area, loading || actor == null, actor?.Position ?? default, now);
        if (observed == TravelState.Blocked)
        {
            pathfinderRetry = (trip.Scope, trip.Target, now + 30000);
            Recover(trip.Detail, failure: false, interruptedRoute: true);
            return;
        }
        if (actor == null) return;
        if (trip.CrossZone && (PartyTravel || !options.CrossZones || !CurrentFares.Tickets) ||
            Unsafe(false, travelling: true, allowMovie: true) != null)
        {
            Recover("探路者行程条件变化，已让出控制。", failure: false, interruptedRoute: true);
            return;
        }
        if (observed == TravelState.Waiting) return;
        if (nav.PathfinderConflict(now))
        {
            Recover("其他导航接管，等待移动控制释放。", failure: false, interruptedRoute: true);
            return;
        }
        owner = actor.EntityId;
        position = actor.Position;
        zone = area;
#if JOURNAL
        if (zone == trip.Target.Territory)
            WayJournal.Navigation(now, zone, position, trip.Target.Position, "前往任务地点", source: "探路者");
        else WayJournal.Frame(now, zone, position, run.State, null);
#endif
        var result = nav.Pathfinder.Poll();
        if (result == PathfinderResult.Busy) return;
        if (result is PathfinderResult.Interrupted or PathfinderResult.None)
        {
            Recover("探路者行程已被接管，等待占用解除后复核。", failure: false, interruptedRoute: true);
            return;
        }
        if (result == PathfinderResult.Running)
        {
            if (now < trip.AuditAt || InMovie || gui.GameUiHidden) return;
            trip.AuditAt = now + 850;
            var item = reader.ReadJournal().FirstOrDefault(q => q.Id == trip.Scope.Quest);
            if (trip.Scope.Issuer)
            {
                if (item != null || reader.Completed(trip.Scope.Quest))
                    Recover("任务接取状态已变化，正在重新核实。", failure: false, interruptedRoute: true);
                return;
            }
            var stamp = item == null ? 0 : reader.ReadProgress(item);
            if (item == null || !run.Current(item, stamp))
            {
                Recover("任务记录已变化，重新核实当前目标。", failure: false, interruptedRoute: true);
                return;
            }
            if (zone == trip.Target.Territory && !actor.IsCasting && !ride.Transition &&
                run.ForMode(run.Mode, RouteObjectives(item, stamp, position), zone, position) is { } live &&
                Vector3.DistanceSquared(live.Position, trip.Target.Position) > 36)
                Recover("目标位置发生变化，重新核实现场路线。", failure: false, interruptedRoute: true);
            return;
        }

        // A provider receipt alone never completes an interaction or quest.
        // Verify area and proximity, then let the original issuer/quest logic
        // re-read the journal, live object and real interaction range.
        var arrived = result == PathfinderResult.Arrived && trip.CanResume(zone, position);
#if JOURNAL
        WayJournal.Note("探路者行程回执", $"状态 {result} 已核实抵达 {arrived}", !arrived, source: "探路者");
#endif
        if (!arrived)
        {
            pathfinderRetry = (trip.Scope, trip.Target, now + 30000);
            Recover("探路者未能核实抵达，按当前位置检查备用路线。", failure: false, interruptedRoute: true);
            return;
        }
        pathfinderTrip = null;
        if (trip.Scope.Issuer)
        {
            triedTransport = false;
            mapWait = now;
            mapTick = now + 250;
            mapStatus = "正在核对发放人的现场位置。";
        }
        else ReplanFromHere(now);
    }
}
