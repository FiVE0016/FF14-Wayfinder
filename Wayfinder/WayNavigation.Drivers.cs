using System.Numerics;
using System.Reflection;

namespace LocalToolkit;

// Only WAYFINDER builds these overloads. The ordinary ground drivers keep
// their contract, including the caller-owned plan and cancellation checks.
internal sealed partial class NavexNavigation
{
    private readonly NavigationChannel airReady = new(pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady"));
    private readonly NavigationChannel submerged = new(pi.GetIpcSubscriber<Vector3, bool>("Navex.Query.IsUnderwater"));

    internal bool SpatialReady(Assembly provider) =>
        airReady.Matches(provider) && airReady.Handler is Func<bool> ready && ready();

    internal bool? IsUnderwater(Assembly provider, Vector3 point) =>
        submerged.Matches(provider) && submerged.Handler is Func<Vector3, bool> sample ? sample(point) : null;

    internal Task<IReadOnlyList<Vector3>> CalculateSpatial(Assembly provider, Vector3 start, Vector3 target,
        CancellationToken token, bool water)
    {
        token.ThrowIfCancellationRequested();
        if (!SpatialReady(provider) || Read(provider) is not { State: NavigationState.Idle, CanRoute: true } ||
            !float.IsFinite(Vector3.DistanceSquared(start, target)))
            throw new NavigationDeclined("Navex 三维网格尚未就绪。");
        if (plan != 0) Abandon(provider);
        endpoint = new(currentPlan.Handler!);
        // Navex Hybrid handles entry/exit of a dive volume. Explicit Flight
        // requests a flying route even when the ground walk looks shorter.
        plan = ((Func<Vector3, Vector3, int, float, ulong>)create.Handler!)(start, target, water ? 0 : 2, 0);
        if (plan == 0) throw new NavigationDeclined("Navex 暂无可用三维路线。");
        destination = target;
        cancellation = token;
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return pending.Task;
    }
}

internal sealed partial class VnavNavigation
{
    internal async Task<IReadOnlyList<Vector3>> CalculateSpatial(Assembly provider, Vector3 start,
        Vector3 target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireIdle(provider);
        return await calculate.InvokeFunc(start, target, true, token).ConfigureAwait(false);
    }

    internal void MoveSpatial(Assembly provider, List<Vector3> path)
    {
        RequireIdle(provider);
        var executor = Live(provider)!;
        submitted = null;
        submittedPlan = null;
        move.InvokeAction([.. path], true);
        if (executor.Current is not { } current) throw new NavigationDeclined("vnavmesh 未接收三维路线。");
        submittedPlan = new(current);
        submitted = path;
    }
}
