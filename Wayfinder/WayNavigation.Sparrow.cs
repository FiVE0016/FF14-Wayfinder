using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using LocalToolkit;
using ExitHint = (int Status, uint Next, uint Gate, System.Numerics.Vector3 Approach, System.Numerics.Vector3 Point);

namespace Wayfinder;

internal sealed partial class WayNavigation
{
    private readonly SparrowLink sparrow;
    private ulong sparrowToken;
    private bool skipSparrow;
    private long sparrowRetryAfter;
    private uint failedArea;
    private Vector3 failedDestination;
    private RouteIntent failedIntent;

    // The task runner recreates legs after checking progress. A technical failure
    // should not poison other destinations or be forgotten on that first recheck.
    private bool RecentSparrowFailure(long now) => now < sparrowRetryAfter &&
        zone == failedArea && failedIntent == routeIntent &&
        Vector3.DistanceSquared(goal, failedDestination) <= 9f;

    // Only the caller that just exhausted its own local leg may bypass a
    // healthy SPARROW. Never infer a failure from an idle frame or a stop.
    internal bool CanUsePathfinder(long now, bool localExhausted)
    {
        if (disposed || Running || GroundLeg || Stopping || ManualMovement) return false;
        Scan(now);
        return (localExhausted || !sparrow.Ready(sp)) && !sparrow.Busy(sp) && Pathfinder.Ready;
    }

    // Keep token ownership separate from the other providers' occupancy.
    // Optional calls are bound to the same assembly as the active lease.
    private enum SparrowState { Unknown, Active, Arrived, Failed, Cancelled }

    private sealed class SparrowLink(IDalamudPluginInterface pi)
    {
        private readonly NavigationChannel ready = new(pi.GetIpcSubscriber<bool>("Sparrow.Ready"));
        private readonly NavigationChannel busy = new(pi.GetIpcSubscriber<bool>("Sparrow.Busy"));
        private readonly NavigationChannel driving = new(pi.GetIpcSubscriber<ulong, bool>("Sparrow.Driving"));
        private readonly NavigationChannel start = new(pi.GetIpcSubscriber<Vector3, float, int, ulong>("Sparrow.Start"));
        private readonly NavigationChannel direct = new(pi.GetIpcSubscriber<Vector3, float, ulong>("Sparrow.Direct"));
        private readonly NavigationChannel exit = new(pi.GetIpcSubscriber<uint, ExitHint>("Sparrow.Exit"));
        private readonly NavigationChannel nearest = new(pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("Sparrow.Nearest"));
        private readonly NavigationChannel state = new(pi.GetIpcSubscriber<ulong, int>("Sparrow.State"));
        private readonly NavigationChannel stop = new(pi.GetIpcSubscriber<ulong, bool>("Sparrow.Stop"));
        private WeakReference<Delegate>? original;

        private static T? Handler<T>(NavigationChannel channel, Assembly provider) where T : Delegate =>
            channel.Handler is T callback && callback.Method.Module.Assembly == provider ? callback : null;

        // Ready only describes external control. A disabled provider may still
        // be moving for its own user, so occupancy is checked independently.
        internal bool Busy(Assembly? provider)
        {
            if (provider == null) return false;
            try { return Handler<Func<bool>>(busy, provider)?.Invoke() ?? true; }
            catch (Exception) { return true; }
        }

        internal bool Ready(Assembly? provider)
        {
            if (provider == null) return false;
            try
            {
                return Handler<Func<bool>>(ready, provider)?.Invoke() == true &&
                    Handler<Func<Vector3, float, int, ulong>>(start, provider) != null &&
                    Handler<Func<ulong, int>>(state, provider) != null &&
                    Handler<Func<ulong, bool>>(stop, provider) != null;
            }
            catch (Exception) { return false; }
        }

        internal ulong Start(Assembly provider, Vector3 destination, float tolerance, int mode)
        {
            if (Busy(provider) || Handler<Func<ulong, int>>(state, provider) is not { } read ||
                Handler<Func<Vector3, float, int, ulong>>(start, provider) is not { } send) return 0;
            original = new(read);
            return send(destination, tolerance, mode);
        }

        internal bool HasDirect(Assembly? provider) => Ready(provider) &&
            Handler<Func<Vector3, float, ulong>>(direct, provider!) != null;

        internal ulong Enter(Assembly provider, FactoryLink link)
        {
            if (Busy(provider) || Handler<Func<ulong, int>>(state, provider) is not { } read ||
                Handler<Func<Vector3, float, ulong>>(direct, provider) is not { } send) return 0;
            original = new(read);
            return send(link.End, .2f);
        }

        internal ExitHint Exit(Assembly provider, ushort target)
        {
            try { return Handler<Func<uint, ExitHint>>(exit, provider)?.Invoke(target) ?? default; }
            catch (Exception) { return default; } // Optional on older builds.
        }

        internal Vector3? Ground(Assembly provider, Vector3 at, float horizontal = .6f, float vertical = .65f)
        {
            try { return Handler<Func<Vector3, float, float, Vector3?>>(nearest, provider)?.Invoke(at, horizontal, vertical); }
            catch (Exception) { return null; }
        }

        internal SparrowState State(Assembly? provider, ulong token)
        {
            if (provider == null || token == 0 || original == null || !original.TryGetTarget(out var read) ||
                !ReferenceEquals(read, state.Handler) || read.Method.Module.Assembly != provider)
                return SparrowState.Unknown;
            return (SparrowState)((Func<ulong, int>)read)(token);
        }

        // Older releases expose no distinction between planning and driving.
        // Keep their own timeout instead of cancelling a still valid search.
        internal bool Driving(Assembly provider, ulong token)
        {
            try { return Handler<Func<ulong, bool>>(driving, provider)?.Invoke(token) == true; }
            catch (Exception) { return false; }
        }

        internal bool Stop(Assembly provider, ulong token) =>
            State(provider, token) != SparrowState.Active ||
            Handler<Func<ulong, bool>>(stop, provider)?.Invoke(token) == true;
    }

    internal ExitHint SuggestedExit(ushort from, ushort target, long now)
    {
        if (disposed || Running || Stopping || ManualMovement || Territory?.Invoke() != from ||
            target == 0 || from == target || Snapshot(now).Yield || !sparrow.Ready(sp) || sparrow.Busy(sp))
            return default;
        return sparrow.Exit(sp!, target);
    }

    internal Vector3? Shore(Vector3 player, long now)
    {
        if (disposed || Running || Stopping || ManualMovement || Snapshot(now).Yield ||
            !sparrow.Ready(sp) || sparrow.Busy(sp)) return null;
        // At most 32 vertical probes. A dry anchor is a navigation request
        // only. The caller waits for the live swimming flag to clear.
        foreach (var at in WaterPassage.Search(player).Skip(1))
            if (sparrow.Ground(sp!, at, 0, 4) is { } floor && WaterPassage.Shore(player, at, floor))
                return floor;
        return null;
    }

    private TravelState StartSparrow(Vector3 requested, float tolerance, long now)
    {
        var mode = !spatial ? 0 : waterPath ? 2 : 1;
        sparrowToken = sparrow.Start(sp!, requested, adjusting ? Math.Min(.45f, tolerance) : tolerance, mode);
#if JOURNAL
        if (sparrowToken == 0) WayJournal.Note("快雀未接受路线", $"模式 {mode}", true);
#endif
        if (sparrowToken == 0) return SparrowFailed(now);
        issuedBy = sp;
#if JOURNAL
        WayJournal.Link(sparrowToken, adjusting ? "快雀调整站位" : mode == 2 ? "快雀水下" : mode == 1 ? "快雀飞行" : "快雀步行");
#endif
        Status = adjusting ? $"SPARROW 正在调整交互站位（{standIndex}）" : $"SPARROW 正在规划{MovementKind}路线";
        if (Diagnostics?.Invoke() != false) log.Information("[寻路] {Status}", Status);
        return TravelState.Waiting;
    }

    private TravelState FollowSparrow(NavigationSnapshot others, Vector3 player, Vector3 destination,
        bool approach, bool adjust, long now)
    {
        if (others.Yield || issuedBy != sp) return Halt("导航已暂停、被接管或 SPARROW 实例已更换。");
        var state = sparrow.State(sp, sparrowToken);
        var occupied = sparrow.Busy(sp);
#if JOURNAL
        if (state != SparrowState.Active || !occupied)
            WayJournal.Note("快雀路线反馈", $"{state} 占用 {occupied}", state != SparrowState.Arrived);
#endif
        if (state == SparrowState.Active && occupied)
        {
            if (WatchMotion(others, player, now, sparrow.Driving(issuedBy!, sparrowToken)) is { } recovery)
                return recovery;
            Status = $"SPARROW 正在沿{MovementKind}路线导航";
            return TravelState.Moving;
        }
        if (!occupied && state == SparrowState.Failed)
        {
            // Keep the same physical interaction target. A failed query to
            // its centre does not rule out a standing point beside a counter.
            if (adjust && adjusting && standIndex < 8) return ChangeStand(now, "快雀站位路线失败");
            if (!adjust && !spatial && approach && approachIndex < 3)
            {
                Release();
                ++approachIndex;
                retryAt = now + 250;
                Status = $"SPARROW 正在核对目标附近的接近位置（{approachIndex}/3）。";
                return TravelState.Waiting;
            }
            return SparrowFailed(now);
        }
        if (!occupied && state == SparrowState.Arrived)
        {
            // Actual arrival was checked against the current player and target
            // before polling. The target may have moved during the last frame.
            if (adjust) return ChangeStand(now);
            goal = destination;
            return Retry(now, "SPARROW 路线结束后目标已移动", providerFailed: false);
        }
        return Halt(state == SparrowState.Cancelled ? "SPARROW 路线已取消。" : "无法确认 SPARROW 路线所有权，已让出控制。");
    }

    private TravelState SparrowFailed(long now)
    {
        if (sparrow.Busy(sp)) return Halt("SPARROW 正在执行其他路线，已让出控制。");
        failedArea = zone;
        failedDestination = goal;
        failedIntent = routeIntent;
#if JOURNAL
        if (Diagnostics?.Invoke() == true)
            WayJournal.Motion("记录快雀路线失败", $"{MovementKind} · " +
                (routeIntent.LiveHunt ? "现场讨伐目标" : routeIntent.Kind == GoalKind.Fight ? "讨伐区" : "当前目标") +
                "，仅同目标同方式附近优先检查备用导航");
#endif
        sparrowRetryAfter = now + 30000;
        // A technical failure allows a different local engine. Never start a
        // separate MTR itinerary or treat a cancellation as a failed query.
        Release();
        skipSparrow = true;
        standIndex = 0;
        waitStart = now;
        retryAt = now + 250;
        Status = "SPARROW 未能完成本段，正在检查其他可用导航。";
        return TravelState.Waiting;
    }
}
