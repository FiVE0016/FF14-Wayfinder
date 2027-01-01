using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using LocalToolkit;
using Lumina.Excel.Sheets;

namespace Wayfinder;

public sealed partial class Plugin
{
    private sealed class PathfinderAim(Vector3 point, long started)
    {
        internal Vector3 Point = point;
        internal long NextChange = started + 750;
        internal PathfinderProgress Progress;
    }

    private sealed class PathfinderLeg(RecoveryPolicy.Scope scope, ushort origin, Objective target, long started)
        : Passage(Transport.Pathfinder, scope.Actor, origin, target, started)
    {
        internal RecoveryPolicy.Scope Scope { get; } = scope;
        internal readonly PathfinderAim Aim = new(target.Position, started);
        internal ulong Hunt;
        internal long NextPoll;
    }

    private PathfinderLeg? pathfinderTrip;
    private PathfinderFallback? pendingPathfinder;
    private (RecoveryPolicy.Scope Scope, Objective Target, long Until)? pathfinderRetry;

    // Only call after a route failure, never on cancellation or loss of a lease.
    // A relay, exit or moving enemy is not the original quest destination.
    private bool TryPathfinderFallback(Objective goal, long now, bool offer)
    {
        if (UnsettledTravel || UnsettledMapTravel || ride.InWater || ferry.Occupied ||
            dialog.InEvent || dialog.RecoveryWindow || recovery.Pending) return false;
        if (!offer)
        {
            if (run.State != Journey.Travelling || run.Locked is not { } locked) return false;
            // A mounted hunt may have replaced the marker's coordinates with
            // the enemy's old location. Reacquire it against the locked marker.
            if (!Expedition.Same(locked, goal.RoamingHunt && locked.RoamingHunt
                    ? goal with { Position = locked.Position } : goal)) return false;
            if (goal.RoamingHunt) goal = locked;
        }
        var contact = !offer && goal.RoamingHunt && !ride.Pending ? FindHunt(goal, now, 0) : null;
        var layer = goal.Territory == zone ? nav.Layer(zone, contact?.Point ?? goal.Position, now) : WaterLayer.Unknown;
        if (!TryPathfinder(goal, now, Vector3.Distance(position, goal.Position), layer, offer, contact,
                localExhausted: true)) return false;
        if (pathfinderTrip != null || pendingPathfinder != null)
        {
            // An exhausted leg cannot run again while awaiting the new lease.
            if (offer) { mapSpatial = null; mapGate = null; triedTransport = false; }
            else passage = null;
        }
        return true;
    }

    // The objective remains the quest's stable key. Only the current provider's
    // aim changes when a moving NPC or a specific hunt target comes into view.
    private bool TryPathfinder(Objective goal, long now, float distance, WaterLayer layer, bool offer,
        HuntContact? contact = null, bool localExhausted = false)
    {
        var remote = goal.Territory != zone;
        var point = contact?.Point ?? goal.Position;
        var key = RecoveryKey;
        var hunt = contact?.Instance ?? 0;
        localExhausted |= pendingPathfinder?.Matches(key, zone, goal, hunt) == true;
        pendingPathfinder = null;
        bool WaitForProvider()
        {
            if (localExhausted) pendingPathfinder = new(key, zone, goal, hunt);
            Note("等待导航空闲。");
            return true;
        }
        if (contact.HasValue) distance = Vector3.Distance(position, point);
        if (nav.Running || nav.GroundLeg || nav.Stopping || nav.ManualMovement ||
            ride.Diving || layer is WaterLayer.Open or WaterLayer.Dome ||
            ride.Transition || ride.Restricted || ride.Pending || zone == 896 ||
            !remote && ride.Flying && (contact.HasValue ? FieldCombatPolicy.HuntLanding(position, point) :
                WayRoute.NearLanding(position, point) || Expedition.AboveHuntMarker(goal, zone, position)) ||
            (goal.Kind == GoalKind.Fight || goal.RoamingHunt) &&
                (offer || !WayRoute.PathfinderHunt(goal, distance, contact.HasValue, remote)) ||
            goal.Territory is 0 or 896 || !Expedition.Valid(goal.Position) || goal.Position == default ||
            identity.ContentId == 0 || identity.ContentId != ExecutionOwner || crystals.ConfirmPending) return false;
        if (!nav.CanUsePathfinder(now, localExhausted))
            return localExhausted && !nav.FreeForInteraction(now) && WaitForProvider();
        if (key.Issuer != offer || key.Quest == 0 ||
            pathfinderRetry is { } prior && now < prior.Until && key == prior.Scope &&
            Expedition.Same(prior.Target, goal)) return false;
        if (!WayRoute.Pathfinder(remote, distance,
                remote && options.CrossZones && CurrentFares.Tickets && !PartyTravel,
                !options.Mount && (ride.Mounted || ride.MayMount), !options.Flight && ride.MayFly,
                options.Mount, options.Flight, WayRoute.PathfinderPrecision(goal)) ||
            data.GetExcelSheet<TerritoryType>().GetRowOrDefault(goal.Territory) is not
                { IsPvpZone: false, ContentFinderCondition.RowId: 0 }) return false;
        if (dialog.ReadInput() != QuestInteraction.InputState.Clear || !nav.FreeForInteraction(now))
            return WaitForProvider();
        if (remote && !BeginRemote(goal, CurrentFares, false, now)) return false;

        var result = nav.Pathfinder.GoTo(goal.Territory, point);
        if (result == PathfinderResult.None) return false;
        if (result == PathfinderResult.Busy) return WaitForProvider();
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
        pathfinderTrip = new(key, zone, goal, now) { MayCharge = remote, Hunt = contact?.Instance ?? 0 };
        pathfinderTrip.Aim.Point = point;
        var text = offer ? "探路者正在前往任务发放人。" :
            goal.Kind == GoalKind.Fight ? "探路者正在前往讨伐区域。" : "探路者正在前往任务目标。";
        if (offer) mapStatus = text;
        Note(text);
#if JOURNAL
        WayJournal.Note("提交探路者行程", $"任务 {key.Quest} 接取 {offer} 跨区 {remote} 地图 {goal.Territory}");
#endif
        return true;
    }

    private PathfinderResult UpdatePathfinderAim(PathfinderAim aim, uint area, Vector3 point, long now)
    {
        if (!WayRoute.RetargetDue(aim.Point, point, now, aim.NextChange)) return PathfinderResult.Running;
        aim.NextChange = now + 750;
        var result = nav.Pathfinder.TryRetarget(area, point);
#if JOURNAL
        if (options.Diagnostics) WayJournal.Motion("探路者途中改点",
            $"终点偏移 {Vector3.Distance(aim.Point, point):F1} 米，回执 {result}");
#endif
        if (result == PathfinderResult.Running)
        {
            aim.Point = point;
            aim.Progress = default;
        }
        return result;
    }

    // Pursuit belongs to this enemy only. Never reuse the cross-zone transport
    // machinery, and never reopen a failed path while the local approach runs.
    private bool TryPathfinderPursuit(FieldFight f, Vector3 point, float distance, float radius, long now,
        bool localExhausted = false)
    {
        var eligible = WayRoute.PathfinderChase(client.TerritoryType, f.Territory, distance, radius) &&
            Expedition.Valid(point) && point != default && !ride.Transition && !ride.Pending && !ride.Flying &&
            (options.Mount || !ride.MayMount) && (options.Flight || !ride.MayFly) && f.Territory != 896;
        PathfinderResult result;
        if (f.Pursuit is { } aim)
        {
            if (!eligible || nav.PathfinderConflict(now))
            {
                nav.StopForInteraction(now);
                f.Pursuit = null;
                f.LocalPursuit = true;
                return true;
            }
            result = nav.Pathfinder.Poll();
            if (result == PathfinderResult.Running)
            {
                result = UpdatePathfinderAim(aim, f.Territory, point, now);
                if (result == PathfinderResult.Running && objects.LocalPlayer is { IsCasting: false } actor &&
                    aim.Progress.Observe(actor.Position, aim.Point, now, !ride.Transition && !ride.Pending)
                        is not RouteStall.None)
                {
                    nav.StopForInteraction(now);
                    result = PathfinderResult.Failed;
#if JOURNAL
                    WayJournal.Note("探路者追击停滞", $"区域 {f.Territory} 距离 {distance:F1} 米，转本地接近", true);
#endif
                }
            }
        }
        else
        {
            if (f.LocalPursuit || !eligible) { f.PendingPursuit = false; return false; }
            f.PendingPursuit |= localExhausted;
            if (f.PendingPursuit && !nav.FreeForInteraction(now)) return true;
            if (!nav.CanUsePathfinder(now, f.PendingPursuit)) { f.PendingPursuit = false; return false; }
            if (!nav.FreeForInteraction(now)) return true;
            result = nav.Pathfinder.GoTo(f.Territory, point);
            if (result != PathfinderResult.Busy) f.PendingPursuit = false;
            if (result == PathfinderResult.Running) f.Pursuit = new(point, now);
        }
        if (result is PathfinderResult.Running or PathfinderResult.Busy)
        {
            CombatWait(f, now, "正在用探路者接近已确认的战斗目标。");
            return true;
        }
        var owned = f.Pursuit != null;
        f.Pursuit = null;
        if (result == PathfinderResult.Interrupted || owned && result == PathfinderResult.None)
            return FinishCombat(now, "追击路线被接管，重新核实战斗目标。", flags[ConditionFlag.InCombat]);
        // Failed or arrived outside attack range. Retry locally on a later
        // update after the previous provider has released movement.
        f.LocalPursuit = true;
#if JOURNAL
        if (options.Diagnostics) WayJournal.Motion("探路者追击转本地接近", $"回执 {result}，距离 {distance:F1} 米");
#endif
        return true;
    }

    private void EndHuntApproach(PathfinderLeg trip, long now)
    {
        if (trip.CrossZone) { ReplanFromHere(now); return; }
        // Preserve the local objective lock so the very next combat scan can
        // validate this enemy without a new journey or a duplicate approach.
        nav.StopForInteraction(now);
        pathfinderTrip = null;
        initialMount = ride.Stable ? ride.CurrentMount : 0;
        nextCombatScan = next = 0;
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
        if (actor == null || observed == TravelState.Waiting) trip.Aim.Progress = default;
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
            WayJournal.Navigation(now, zone, position, trip.Aim.Point, "前往任务地点", source: "探路者");
        else if (trip.Scope.Issuer) WayJournal.Frame(now, zone, position, "跨区前往任务发放人", null);
        else WayJournal.Frame(now, zone, position, run.State, null);
#endif
        var result = nav.Pathfinder.Poll();
        var huntArea = trip.Hunt == 0 && !trip.Scope.Issuer && OnSearchGround(trip.Target);
        if (result == PathfinderResult.Running)
        {
            var driving = zone == trip.Target.Territory && !InMovie && !gui.GameUiHidden &&
                !actor.IsCasting && !ride.Transition && !ride.Pending && !flags[ConditionFlag.UsingChocoboTaxi] &&
                !flags[ConditionFlag.Occupied] && !flags[ConditionFlag.OccupiedInEvent] &&
                !flags[ConditionFlag.OccupiedInQuestEvent] && !ferry.Occupied && !crystals.ConfirmPending &&
                !dialog.InEvent && !dialog.RecoveryWindow;
            var stalled = trip.Aim.Progress.Observe(position, trip.Aim.Point, now, driving);
            if (InMovie || gui.GameUiHidden) return;
            if (driving && huntArea)
            {
#if JOURNAL
                if (options.Diagnostics) WayJournal.Motion("进入任务搜索区",
                    $"任务 {trip.Scope.Quest} 区域 {zone} 高差 {position.Y - trip.Target.Position.Y:F1} 米，释放探路者复核现场");
#endif
                EndHuntApproach(trip, now);
                return;
            }
            if (stalled != RouteStall.None)
            {
                pathfinderRetry = (trip.Scope, trip.Target, now + 30000);
#if JOURNAL
                WayJournal.Note("探路者本区行程停滞", $"任务 {trip.Scope.Quest} 区域 {zone} 类型 {stalled} " +
                    $"距终点 {Vector3.Distance(position, trip.Aim.Point):F1} 米，释放自有行程转备用路线", true);
#endif
                Recover("探路者本区行程持续没有进展，改用备用路线。", failure: false, interruptedRoute: true);
                return;
            }
            if (trip.Hunt != 0 && zone == trip.Target.Territory && !ride.Flying && !ride.Mounted &&
                !ride.Transition && !actor.IsCasting && HuntWithinReach(actor, trip.Hunt))
            {
                EndHuntApproach(trip, now);
                return;
            }
            if (now < trip.AuditAt) return;
            trip.AuditAt = now + 850;
            var item = reader.ReadJournal().FirstOrDefault(q => q.Id == trip.Scope.Quest);
            var local = driving;
            Vector3? requested = null;
            if (trip.Scope.Issuer)
            {
                if (item != null || reader.Completed(trip.Scope.Quest))
                {
                    Recover("任务接取状态已变化，正在重新核实。", failure: false, interruptedRoute: true);
                    return;
                }
                if (local && seeking is { } entry && FindIssuer(entry) is { ObjectId: not 0 } issuer)
                    requested = issuer.Position;
            }
            else
            {
                var stamp = item == null ? 0 : reader.ReadProgress(item);
                if (item == null || !run.Current(item, stamp))
                {
                    Recover("任务记录已变化，重新核实当前目标。", failure: false, interruptedRoute: true);
                    return;
                }
                if (!local) return;
                if (trip.Target.RoamingHunt)
                {
                    if (FindHunt(trip.Target, now, trip.Hunt) is not { } enemy) return;
                    trip.Hunt = enemy.Instance;
                    if (!ride.Flying && FieldCombatPolicy.HuntLanding(position, enemy.Point))
                    {
                        EndHuntApproach(trip, now);
                        return;
                    }
                    requested = enemy.Point;
                }
                else
                {
                    var updated = RouteObjectives(item, stamp, position);
                    if ((trip.Target.Probe || trip.Target.Discovered || trip.Target.Search != null) &&
                        !updated.Any(g => Expedition.Same(trip.Target, g)) &&
                        updated.Any(g => g.Discovered || g.EncounterEnemy != 0))
                    {
                        // Release this walk before changing from a search point to
                        // an actor. Only the regular dispatch path can interact.
                        if (trip.CrossZone) ReplanFromHere(now);
                        else Recheck(now, "搜索中发现当前任务对象，改按现场位置行动。");
                        return;
                    }
                    if (run.ForMode(run.Mode, updated, zone, position) is { } live &&
                        live.Territory == zone && Expedition.Same(trip.Target, live))
                        requested = live.Position;
                }
            }
            if (requested is not { } point) return;
            result = UpdatePathfinderAim(trip.Aim, zone, point, now);
        }
        if (result is PathfinderResult.Running or PathfinderResult.Busy) return;
        if (result is PathfinderResult.Interrupted or PathfinderResult.None)
        {
            Recover("探路者行程已被接管，等待占用解除后复核。", failure: false, interruptedRoute: true);
            return;
        }

        // A provider receipt alone never completes an interaction or quest.
        // Verify area and proximity, then let the original issuer/quest logic
        // re-read the journal, live object and real interaction range.
        var offset = position - trip.Aim.Point;
        var arrived = result == PathfinderResult.Arrived && zone == trip.Target.Territory &&
            (offset.Length() <= WayRoute.PathfinderPrecision(trip.Target) || huntArea);
#if JOURNAL
        WayJournal.Note("探路者行程回执", $"状态 {result} 已核实抵达 {arrived} 讨伐区地面 {huntArea} " +
            $"水平 {new Vector2(offset.X, offset.Z).Length():F1} 米 高差 {offset.Y:F1} 米", !arrived, source: "探路者");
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
