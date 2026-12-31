using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using LocalToolkit;

namespace Wayfinder;

internal sealed partial class WayNavigation
{
    private readonly SparrowLink sparrow;
    private ulong sparrowToken;
    private bool skipSparrow;
    private long sparrowRetryAfter;
    private uint failedArea;
    private Vector3 failedDestination;
    private bool failedSpatial, failedWater;

    // The task runner recreates legs after checking progress. A technical failure
    // should not poison other destinations or be forgotten on that first recheck.
    private bool RecentSparrowFailure(long now) => now < sparrowRetryAfter &&
        zone == failedArea && failedSpatial == spatial && failedWater == waterPath &&
        Vector3.DistanceSquared(goal, failedDestination) <= 9f;

    // Local movement only. The shared three-provider policy still owns mesh
    // selection and the MTR transport itinerary.
    private enum SparrowState { Unknown, Active, Arrived, Failed, Cancelled }

    private sealed class SparrowLink(IDalamudPluginInterface pi)
    {
        private readonly NavigationChannel ready = new(pi.GetIpcSubscriber<bool>("Sparrow.Ready"));
        private readonly NavigationChannel busy = new(pi.GetIpcSubscriber<bool>("Sparrow.Busy"));
        private readonly NavigationChannel start = new(pi.GetIpcSubscriber<Vector3, float, int, ulong>("Sparrow.Start"));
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

        internal SparrowState State(Assembly? provider, ulong token)
        {
            if (provider == null || token == 0 || original == null || !original.TryGetTarget(out var read) ||
                !ReferenceEquals(read, state.Handler) || read.Method.Module.Assembly != provider)
                return SparrowState.Unknown;
            return (SparrowState)((Func<ulong, int>)read)(token);
        }

        internal bool Stop(Assembly provider, ulong token) =>
            State(provider, token) != SparrowState.Active ||
            Handler<Func<ulong, bool>>(stop, provider)?.Invoke(token) == true;
    }

    private TravelState StartSparrow(Vector3 requested, float tolerance, long now)
    {
        var mode = !spatial ? 0 : waterPath ? 2 : 1;
        sparrowToken = sparrow.Start(sp!, requested, adjusting ? Math.Min(.45f, tolerance) : tolerance, mode);
        if (sparrowToken == 0) return SparrowFailed(now);
        issuedBy = sp;
        Status = adjusting ? $"SPARROW 正在调整交互站位（{standIndex}）" : $"SPARROW 正在规划{MovementKind}路线";
        if (Diagnostics?.Invoke() != false) log.Information("[寻路] {Status}", Status);
        return TravelState.Waiting;
    }

    private TravelState FollowSparrow(NavigationSnapshot others, Vector3 destination, bool adjust, long now)
    {
        if (others.Yield || issuedBy != sp) return Halt("导航已暂停、被接管或 SPARROW 实例已更换。");
        var state = sparrow.State(sp, sparrowToken);
        var occupied = sparrow.Busy(sp);
        if (state == SparrowState.Active && occupied)
        {
            Status = $"SPARROW 正在沿{MovementKind}路线导航";
            return TravelState.Moving;
        }
        if (!occupied && state == SparrowState.Failed) return SparrowFailed(now);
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
        failedSpatial = spatial;
        failedWater = waterPath;
        sparrowRetryAfter = now + 30000;
        // Do not consume one of the original providers' two retries.
        Release();
        skipSparrow = true;
        standIndex = 0;
        waitStart = now;
        retryAt = now + 250;
        Status = "SPARROW 未能完成本段，正在检查其他可用导航。";
        return TravelState.Waiting;
    }
}
