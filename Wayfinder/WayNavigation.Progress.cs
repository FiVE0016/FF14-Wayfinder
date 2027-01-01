using System.Numerics;
using LocalToolkit;

namespace Wayfinder;

internal enum RouteStall { None, Stationary, Circling }

// Only sample an owned *movement*, never the interval spent planning or
// changing areas. A detour can increase distance to the goal for a long time.
internal struct RouteProgress
{
    private bool tracking;
    private long last, stillSince, loopSince;
    private Vector3 previous, stillOrigin, loopOrigin;
    private float stillRange, loopRange, travelled;

    internal RouteStall Observe(Vector3 player, Vector3 target, long now, bool driving)
    {
        var range = Vector3.Distance(player, target);
        if (!driving || !float.IsFinite(range))
        {
            this = default;
            return RouteStall.None;
        }
        if (!tracking || now < last || now - last > 1000)
        {
            tracking = true;
            last = stillSince = loopSince = now;
            previous = stillOrigin = loopOrigin = player;
            stillRange = loopRange = range;
            travelled = 0;
            return RouteStall.None;
        }
        last = now;
        travelled += Vector3.Distance(player, previous);
        previous = player;
        if (Vector3.DistanceSquared(player, stillOrigin) >= .09f || stillRange - range >= .18f)
        {
            stillSince = now;
            stillOrigin = player;
            stillRange = range;
        }
        else if (now - stillSince >= 1500)
            return RouteStall.Stationary;

        // Small back-and-forth steps fool a displacement-only watchdog. Count
        // them only in a bounded area, without a new best range and with a
        // long path relative to net displacement. Include altitude throughout.
        var drift = Vector3.Distance(player, loopOrigin);
        if (drift > 5 || loopRange - range >= .6f)
        {
            loopSince = now;
            loopOrigin = player;
            loopRange = range;
            travelled = 0;
        }
        else if (now - loopSince >= 4500 && travelled >= 3 && drift * 3 <= travelled)
            return RouteStall.Circling;
        return RouteStall.None;
    }

    // Submit another path query, never an unvalidated direct sidestep.
    internal static Vector3? SidePoint(Vector3 player, Vector3 target, float tolerance, int stalls, bool allowed) =>
        allowed && stalls is 1 or 2 ? WayRoute.ApproachPoint(player, target, tolerance, stalls) : null;
}

// Pathfinder reports a whole itinerary, including planning and transfers.
// Require a continuous local stall beyond the ordinary movement watchdog.
internal struct PathfinderProgress
{
    private RouteProgress movement;
    private long last, since;
    private RouteStall stalled;

    internal RouteStall Observe(Vector3 player, Vector3 target, long now, bool localMotion)
    {
        if (!localMotion || now < last || now - last > 1000) this = default;
        last = now;
        var signal = movement.Observe(player, target, now, localMotion);
        if (signal == RouteStall.None || signal != stalled)
        {
            stalled = signal;
            since = now;
            return RouteStall.None;
        }
        return now - since >= 5000 ? signal : RouteStall.None;
    }
}

internal sealed partial class WayNavigation
{
    private RouteProgress motion;
    private int stalls;

    // RealmNavigation distinguishes actual IsMoving from a reserved route
    // (which carries a detail message even though its state is Moving).
    private static bool DrivingRealm(NavigationStatus realm) =>
        realm is { State: NavigationState.Moving, Own: true, Detail: null };

    // Called only after CheckRoute has verified the MTR job and excluded
    // foreign providers. No retries of a ticket, ferry or inter-zone journey.
    internal bool StopStalledLocalLeg(Vector3 player, Vector3 destination, long now, bool localMotion)
    {
        var driving = localMotion && selected == NavigationEngine.Realm && !Stopping &&
            issuedBy != null && issuedBy == mtr && local is { IsCompleted: false } &&
            CanMeasureMotion?.Invoke() != false && DrivingRealm(realm.Read(mtr));
        if (motion.Observe(player, destination, now, driving) == RouteStall.None) return false;
        StopForInteraction(now);
        if (!Stopping && !FreeForInteraction(now))
            throw new InvalidOperationException("无法确认本区路线释放。");
        stalls = 1;
        AvoidRealmForWalk();
        return true;
    }

    private TravelState? WatchMotion(NavigationSnapshot snapshot, Vector3 player, long now, bool driving)
    {
        var stalled = motion.Observe(player, goal, now, driving && CanMeasureMotion?.Invoke() != false);
#if JOURNAL
        // Ownership and active motion are established by the caller, after
        // provider checks. A queued request alone never identifies movement.
        WayJournal.Navigation(now, zone, player, goal, !driving ? "等待导航执行" : adjusting ? "调整站位" :
            !spatial ? "地面导航" : waterPath ? "水下导航" : "飞行导航",
            source: !driving ? "来源未明" : sparrowToken != 0 ? "Sparrow" : selected == NavigationEngine.Realm ? "MTR" : GroundName);
#endif
        if (stalled == RouteStall.None) return null;
        ++stalls;
        // Keep a lone engine eligible for the opposite side. With alternatives,
        // avoid this engine on the second failure. Recheck availability after
        // the old owner has acknowledged release before submitting anything.
        var other = !skipNavex && snapshot.Navex is { State: NavigationState.Idle, CanRoute: true } ||
            !skipVnav && snapshot.Vnav is { State: NavigationState.Idle, CanRoute: true } ||
            !spatial && !skipRealm && sparrowToken == 0 && snapshot.Realm is { State: NavigationState.Idle, CanRoute: true };
        var switchEngine = stalls >= 2 && other;
        if (switchEngine && sparrowToken != 0) skipSparrow = true;
        var name = sparrowToken != 0 ? "SPARROW" : selected == NavigationEngine.Realm ? "MTR" : GroundName;
        var reason = stalled == RouteStall.Stationary ? "连续 1.5 秒几乎没有移动" : "持续来回移动，未接近目标";
        return Retry(now, $"{name} {reason}，{(switchEngine ? "尝试其他导航" : "重新选择接近路线")}", switchEngine);
    }
}
