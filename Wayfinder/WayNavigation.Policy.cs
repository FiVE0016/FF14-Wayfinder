using System.Numerics;
using LocalToolkit;

namespace Wayfinder
{
    // MTR's StopAsync acknowledges removal from its queue. A route can still
    // be reported as ours for a frame after the stop request was issued.
    internal sealed class ArrivalStop(Task reply, long started)
    {
        internal const int TimeoutMs = 1500;
        internal const string WaitMessage = "已请求停止自有路线，等待 MTR 释放导航。";
        internal long Started => started;

        internal TravelState Check(long now, NavigationSnapshot state, bool sameProvider, out string reason)
        {
            // Realm reports Loading only after it has ruled out movement, a route
            // and a pending query. Its new ground mesh may still be building
            // when a cross-zone trip hands the remaining walk to another engine.
            if (!sameProvider || state.Navex.Yield || state.Vnav.Yield ||
                state.Realm.State is not (NavigationState.Idle or NavigationState.Moving or NavigationState.Loading) ||
                state.Realm.Yield && !state.Realm.Own)
            {
                reason = "导航实例变化、其他路线占用或状态未明，已放弃交互。";
                return TravelState.Blocked;
            }
            if (reply.IsCanceled || reply.IsFaulted || now - started is < 0 or >= TimeoutMs)
            {
                reason = reply.IsCanceled || reply.IsFaulted
                    ? "自有路线停止回执异常，未交互。"
                    : "等待自有路线停止超时，未交互。";
                return TravelState.Blocked;
            }
            if (now == started || !reply.IsCompletedSuccessfully || state.Realm.Yield)
            {
                reason = WaitMessage;
                return TravelState.Waiting;
            }
            reason = $"MTR 已确认停止自有路线，复核导航空闲（{now - started} 毫秒）。";
            return TravelState.Arrived;
        }
    }

    internal static class WayRoute
    {
        internal static bool Valid(Vector3 player, Vector3 destination, float tolerance) =>
            float.IsFinite(player.LengthSquared()) && float.IsFinite(destination.LengthSquared()) &&
            tolerance is > 0 and <= 100 && Vector3.DistanceSquared(player, destination) <= 8192f * 8192;

        internal static bool ValidPath(IReadOnlyList<Vector3>? points, Vector3 goal, float tolerance)
        {
            if (points == null || points.Count is 0 or > 4096 ||
                !Valid(points[^1], goal, tolerance) ||
                Vector3.DistanceSquared(points[^1], goal) > tolerance * tolerance) return false;
            foreach (var point in points)
                if (!float.IsFinite(point.LengthSquared())) return false;
            return true;
        }

        // Exclude only providers that failed on this leg. Provider availability
        // may change between attempts (including loading after a zone change).
        internal static NavigationEngine Select(NavigationSnapshot snapshot, bool skipNavex, bool skipVnav)
        {
            var next = snapshot.Select(NavigationMode.PreferRealm, skipNavex, skipVnav);
            // Retain bounded retries when there is only one usable navigator.
            return next != NavigationEngine.None || !(skipNavex || skipVnav)
                ? next : snapshot.Select(NavigationMode.PreferRealm);
        }

        internal static bool GroundReady(NavigationSnapshot snapshot) =>
            snapshot.CanSubmit(NavigationEngine.Navex) || snapshot.CanSubmit(NavigationEngine.Vnav);

        internal static bool FlightLeg(float distance, float height, bool mount, bool flight, bool prefer) =>
            prefer && mount && flight && float.IsFinite(distance) && float.IsFinite(height) &&
            (distance >= 50 || distance >= 8 && MathF.Abs(height) >= 8);

        internal static bool NeedsGraph(bool remote, bool wet, bool continuingRide, bool groundReady, bool fly = false) =>
            remote || wet || continuingRide || fly || !groundReady;

        internal static bool CanSwitchToGround(NavigationSnapshot state) =>
            state.Realm is { State: NavigationState.Moving, Own: true } &&
            GroundReady(state with { Realm = default });

        internal static bool OtherBusy(NavigationSnapshot state, NavigationEngine current) => current switch
        {
            NavigationEngine.Navex => state.Vnav.Yield || state.Realm.Yield,
            NavigationEngine.Vnav => state.Navex.Yield || state.Realm.Yield,
            NavigationEngine.Realm => state.Navex.Yield || state.Vnav.Yield,
            _ => true,
        };
    }
}

namespace LocalToolkit
{
    // Pure predicate consumed by the linked vnavmesh driver. Do not import the
    // combat approach controller or depend on the AETHER GHOST plugin at runtime.
    internal static class CombatApproach
    {
        internal static bool MatchesSuffix(IReadOnlyList<Vector3> submitted, IReadOnlyList<Vector3> remaining)
        {
            if (remaining.Count == 0 || remaining.Count > submitted.Count) return false;
            var skip = submitted.Count - remaining.Count;
            for (var i = 0; i < remaining.Count; ++i)
                if (submitted[skip + i] != remaining[i]) return false;
            return true;
        }
    }
}
