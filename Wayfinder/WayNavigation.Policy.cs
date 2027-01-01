using System.Numerics;
using LocalToolkit;

namespace Wayfinder
{
    // A temporarily busy channel must not send the next frame back through
    // the route that just failed. Never carry that choice to a different task.
    internal readonly record struct PathfinderFallback(RecoveryPolicy.Scope Scope, ushort Origin,
        Objective Goal, ulong Hunt)
    {
        internal bool Matches(RecoveryPolicy.Scope scope, ushort origin, Objective goal, ulong hunt) =>
            scope == Scope && origin == Origin && hunt == Hunt && goal.Marker == Goal.Marker &&
            Expedition.Same(goal, Goal);
    }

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
            if (!sameProvider || state.Navex.Yield || state.Vnav.Yield || state.Pathfinder.Yield ||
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

    // A lift or launch pad may keep carrying the player after the event
    // flag clears. Wait for the landing instead of spending route retries
    // on paths whose starting point is already out of date.
    internal struct GroundLanding
    {
        private Vector3 anchor;
        private long until;
        internal bool Displaced(Vector3 start, Vector3 current, long now)
        {
            if (Vector3.DistanceSquared(start, current) <= 4f) return false;
            anchor = current;
            until = now + 550;
            return true;
        }

        internal bool Waiting(Vector3 current, long now)
        {
            if (until == 0) return false;
            if (Vector3.DistanceSquared(anchor, current) > .09f)
            {
                anchor = current;
                until = now + 550;
            }
            if (now < until) return true;
            this = default;
            return false;
        }
    }

    internal static class WayRoute
    {
        // GoTo cannot express a per-request stop radius. Reserve only the
        // actual final approach for the local controller.
        internal static bool Pathfinder(bool remote, float distance, bool transportAllowed,
            bool canMount, bool canFly, bool allowMount, bool allowFlight, float precision = 4.5f) =>
            (remote ? transportAllowed : float.IsFinite(distance) && distance > precision) &&
            (allowMount || !remote && !canMount) && (allowFlight || !remote && !canFly);

        internal static float PathfinderPrecision(Objective target) =>
            target.Kind is GoalKind.Talk or GoalKind.Interact or GoalKind.TurnIn ? 4.5f :
            Expedition.Tolerance(target) + 1f;

        internal static bool PathfinderHunt(Objective target, float distance, bool liveHunt, bool remote = false) =>
            target is { Kind: GoalKind.Fight, ObjectId: 0, DataId: 0, GateTo: 0 } &&
            Expedition.CanAct(target, target.Territory) &&
            (remote ? !liveHunt : float.IsFinite(distance) && distance > (liveHunt ? 5f : PathfinderPrecision(target)));

        internal static bool PathfinderChase(uint area, uint targetArea, float distance, float radius) =>
            area != 0 && area == targetArea && float.IsFinite(distance) && distance <= 45 &&
            radius > 0 && distance > radius + 1;

        internal static bool RetargetDue(Vector3 prior, Vector3 next, long now, long nextChange) =>
            now >= nextChange && Expedition.Valid(next) && next != default &&
            Vector3.DistanceSquared(prior, next) > 4;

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

        // A counter or prop can put an NPC's centre on an isolated mesh island.
        // Sample a small ring at the original height, never substitute these
        // points for the actual interaction target or append them to a path.
        internal static bool CanApproach(Objective target) =>
            target is { Kind: GoalKind.Talk or GoalKind.TurnIn, DataId: >= 1000000 and < 2000000,
                Confidence: >= 80 and <= 100, GateTo: 0 };

        internal static Vector3? ApproachPoint(Vector3 player, Vector3 target, float tolerance, int index)
        {
            ReadOnlySpan<int> turns = [0, 2, -2, 4, 1, -1, 3, -3];
            if (index < 0 || index >= turns.Length || !Valid(player, target, tolerance)) return null;
            var offset = player - target;
            var angle = MathF.Atan2(offset.Z, offset.X) + turns[index] * (MathF.PI / 4);
            var radius = MathF.Min(2.5f, tolerance * .9f);
            return target + new Vector3(MathF.Cos(angle) * radius, 0, MathF.Sin(angle) * radius);
        }

        internal static Vector3 GroundStand(Vector3 player, Vector3 target, Vector3 requested,
            Vector3? projected, float tolerance)
        {
            if (projected is not { } point || !Valid(player, point, tolerance)) return requested;
            var offset = point - requested;
            return MathF.Abs(offset.Y) <= .651f && offset.X * offset.X + offset.Z * offset.Z <= .361f &&
                   Vector3.DistanceSquared(player, point) >= .64f &&
                   Vector3.Distance(point, target) + Math.Min(.45f, tolerance * .1f) <= tolerance
                ? point : requested;
        }

        // The approach point is a pathfinding request, never a replacement
        // objective. Prefer walking closer, then try either side of a counter.
        internal static Vector3? NextStand(Vector3 player, Vector3 target, Vector3 origin, ref int index)
        {
            ReadOnlySpan<int> turns = [0, 1, -1, 2, -2, 3, -3, 4];
            if (index < 0 || !Valid(player, target, 1) || !Valid(origin, target, 1)) return null;
            // Recomputing the bearing after every move folds negative turns
            // back onto the same side. Keep the first bearing for this pass.
            var offset = origin - target;
            while (index < turns.Length)
            {
                var turn = turns[index++];
                var angle = MathF.Atan2(offset.Z, offset.X) + turn * (MathF.PI / 4);
                var radius = turn == 0 ? 1.15f : Math.Abs(turn) == 1 ? 1.65f : 2.25f;
                var candidate = target + new Vector3(MathF.Cos(angle) * radius, 0, MathF.Sin(angle) * radius);
                if (Vector3.DistanceSquared(player, candidate) >= 1) return candidate;
            }
            return null;
        }

        internal static bool RealmArrival(NavigationSnapshot state, Task? move) =>
            move is { IsCanceled: false } && !OtherBusy(state, NavigationEngine.Realm) &&
            (state.Realm is { Own: true, State: NavigationState.Moving or NavigationState.Calculating } ||
                move.IsCompleted && state.CanSubmit(NavigationEngine.Realm));

        internal static bool ReachedEnd(NavigationSnapshot state, NavigationEngine engine,
            Vector3 player, Vector3 endpoint, bool navexArrived) =>
            state.CanSubmit(engine) && (engine == NavigationEngine.Navex && navexArrived ||
                engine == NavigationEngine.Vnav && Vector3.DistanceSquared(player, endpoint) <= 1);

        // Exclude only providers that failed on this leg. Provider availability
        // may change between attempts (including loading after a zone change).
        internal static NavigationEngine Select(NavigationSnapshot snapshot, bool skipNavex, bool skipVnav,
            float distance = 0, bool skipRealm = false, bool transportFailed = false)
        {
            // A rejected flight or city itinerary is distinct from MoveTo.
            // The local MTR endpoint may still be the only available walk.
            skipRealm |= transportFailed && (!skipNavex && snapshot.CanSubmit(NavigationEngine.Navex) ||
                !skipVnav && snapshot.CanSubmit(NavigationEngine.Vnav));
            var scene = NavigationPolicy.Walk(distance);
            var next = snapshot.SelectFor(scene, NavigationMode.PreferRealm, skipNavex, skipVnav, skipRealm);
            // Keep the bounded retry for a lone ground engine. An MTR failure
            // must not immediately lead back to MTR on the same long walk.
            return next != NavigationEngine.None || !(skipNavex || skipVnav)
                ? next : snapshot.SelectFor(scene, excludeRealm: skipRealm);
        }

        // A caller must have verified flight capability and permission separately.
        // Never submit a flat path while airborne or at diving depth.
        internal static NavigationEngine Spatial(NavigationSnapshot snapshot, bool navexReady, bool vnavReady,
            bool skipNavex = false, bool skipVnav = false) =>
            !skipNavex && navexReady && snapshot.CanSubmit(NavigationEngine.Navex) ? NavigationEngine.Navex :
            !skipVnav && vnavReady && snapshot.CanSubmit(NavigationEngine.Vnav) ? NavigationEngine.Vnav : NavigationEngine.None;

        internal static bool NearLanding(Vector3 position, Vector3 target)
        {
            var delta = position - target;
            return MathF.Abs(delta.Y) <= 8 && delta.X * delta.X + delta.Z * delta.Z <= 25;
        }

        internal static bool KeepLanding(bool airborne, NavigationEngine engine, bool own, long elapsed) =>
            airborne && engine == NavigationEngine.Navex && own && elapsed is >= 0 and < 3500;

        internal static Vector3? Descent(Vector3 player, Vector3 target, Vector3 floor)
        {
            if (!NearLanding(player, target) || !Valid(player, floor, 1)) return null;
            var delta = player - floor;
            if (delta.Y is < -.2f or > 7 || delta.X * delta.X + delta.Z * delta.Z > .25f ||
                MathF.Abs(target.Y - floor.Y) > 6) return null;
            // Aim vertically, a small amount beyond the projected floor so
            // waypoint tolerance cannot end a descent just above the ground.
            return player with { Y = floor.Y - .65f };
        }

        internal static bool DescentActive(Vector3 player, Vector3 start, long elapsed) =>
            elapsed is >= 0 and < 1800 && Vector2.DistanceSquared(new(player.X, player.Z),
                new(start.X, start.Z)) <= 1 && player.Y - start.Y is >= -8 and <= .5f;

        internal static Vector3? LandingPoint(Vector3 player, Vector3 goal, int attempt)
        {
            if (!Valid(player, goal, 1) || attempt is < 0 or >= 4) return null;
            // A prop can occupy its own interaction coordinate. Plan to a new
            // point on the ring, then reacquire the real target after landing.
            var delta = player - goal;
            var angle = MathF.Atan2(delta.Z, delta.X) + (attempt + 1) * MathF.PI / 2;
            return goal + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * (attempt < 2 ? 2.2f : 3.8f);
        }

        internal static bool GroundReady(NavigationSnapshot snapshot) =>
            snapshot.CanSubmit(NavigationEngine.Sparrow) || snapshot.CanSubmit(NavigationEngine.Navex) ||
            snapshot.CanSubmit(NavigationEngine.Vnav);

        // This only chooses which planner can examine prices. TravelFares,
        // party membership and the character-bound quote still gate payment.
        internal static bool NativeTransfer(NavigationSnapshot snapshot) =>
            !snapshot.Yield && (snapshot.CanSubmit(NavigationEngine.Sparrow) ||
                snapshot.Realm.State == NavigationState.Missing);

        internal static bool LocalReady(NavigationSnapshot snapshot) =>
            GroundReady(snapshot) || snapshot.CanSubmit(NavigationEngine.Realm);

        internal static bool UseGroundRide(bool realm, bool remote, bool wet, bool flying, bool continuingRide, bool stable) =>
            !realm && !remote && !wet && !flying && continuingRide && stable;

        internal static bool DirectOnGround(bool realm, bool remote, bool ground, bool teleport,
            bool water, bool flying, bool riding, bool stable) =>
            !realm && remote && ground && teleport && !water && !flying && (!riding || stable);

        internal static bool FlightLeg(float distance, float height, bool mount, bool flight, bool prefer) =>
            prefer && mount && flight && float.IsFinite(distance) && float.IsFinite(height) &&
            (distance >= NavigationPolicy.LongDistance || distance >= 8 && MathF.Abs(height) >= 8);

        internal static bool NeedsGraph(bool remote, bool wet, bool continuingRide, bool groundReady, bool fly = false) =>
            remote || wet || continuingRide || fly || !groundReady;

        internal static bool CanSwitchToGround(NavigationSnapshot state, float remaining = 0) =>
            float.IsFinite(remaining) && remaining >= 0 && NavigationPolicy.Walk(remaining) == NavigationScene.Local &&
            state.Realm is { State: NavigationState.Moving, Own: true } &&
            GroundReady(state with { Realm = default });

        internal static bool OtherBusy(NavigationSnapshot state, NavigationEngine current) =>
            state.Pathfinder.Yield || current switch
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
