using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace LocalToolkit;

internal sealed partial class VnavNavigation : INavigationDriver
{
    private readonly ICallGateSubscriber<bool> ready, finding, simple, running, allowed;
    private readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> calculate;
    private readonly ICallGateSubscriber<List<Vector3>, bool, object> move;
    private readonly ICallGateSubscriber<List<Vector3>> remaining;
    private readonly ICallGateSubscriber<object> stop;
    private readonly NavigationChannel stopChannel, flagPoint;
    private readonly NavigationChannel[] observation, routing;
    private WeakReference<object>? submittedPlan;
    private List<Vector3>? submitted;
    private static readonly ConditionalWeakTable<Delegate, Executor> Executors = new();
    internal static void ClearCache() => Executors.Clear();

    internal VnavNavigation(IDalamudPluginInterface pi)
    {
        ready = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        finding = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.PathfindInProgress");
        simple = pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        running = pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        allowed = pi.GetIpcSubscriber<bool>("vnavmesh.Path.GetMovementAllowed");
        calculate = pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>("vnavmesh.Nav.PathfindCancelable");
        move = pi.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
        remaining = pi.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints");
        stop = pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        stopChannel = new(stop, true);
        flagPoint = new(pi.GetIpcSubscriber<Vector3?>("vnavmesh.Query.Mesh.FlagToPoint"));
        observation = [new(ready), new(finding), new(simple), new(running)];
        routing = [new(allowed), new(calculate), new(move, true), new(remaining), stopChannel];
    }

    // vnavmesh 0.9.5's IsRunning IPC builds a copy of all remaining waypoints.
    // Use its read-only executor flag when available and identify a replaced plan even at identical coordinates.
    private sealed class Executor
    {
        private readonly object? target;
        private readonly FieldInfo? plan;
        internal readonly Func<bool>? Running;
        internal object? Current => plan?.GetValue(target);
        internal bool Verified => plan != null && Running != null;
        internal Executor(Delegate handler)
        {
            target = handler.Target;
            if (target?.GetType() is not { FullName: "vnavmesh.Movement.Execution.MovementPlanExecutor" } type ||
                type.Assembly != handler.Method.Module.Assembly || handler.Method.Name != "Stop") return;
            plan = type.GetField("activePlan", BindingFlags.Instance | BindingFlags.NonPublic);
            if (plan?.FieldType.FullName == "vnavmesh.Movement.Planning.MovementPlan" && !plan.FieldType.IsValueType &&
                type.GetProperty("IsRunning") is { GetMethod: { } getter, PropertyType: { } result } && result == typeof(bool))
                Running = getter.CreateDelegate<Func<bool>>(target);
        }
    }

    private Executor? Live(Assembly provider) =>
        stopChannel.Handler is { } fn && fn.Method.Module.Assembly == provider
            ? Executors.GetValue(fn, static value => new Executor(value)) : null;

    private static bool Matches(Assembly provider, NavigationChannel[] channels)
    {
        foreach (var channel in channels)
            if (!channel.Matches(provider)) return false;
        return true;
    }

    public NavigationStatus Read(Assembly? provider)
    {
        if (provider == null) return new(NavigationState.Missing);
        if (!Matches(provider, observation)) return new(NavigationState.Unknown, "等待原生接口");
        var executor = Live(provider);
        var hasRoute = executor?.Running?.Invoke() ?? running.InvokeFunc();
        var other = simple.InvokeFunc();
        var query = finding.InvokeFunc();
        var supported = executor?.Verified == true && Matches(provider, routing);
        var available = ready.InvokeFunc();
        var permitted = supported && allowed.InvokeFunc();
        if (hasRoute)
            return new(NavigationState.Moving, CanRoute: available && permitted && !other && !query);
        if (query || other)
            return new(NavigationState.Calculating, CanRoute: available && permitted && !other);
        if (!available) return new(NavigationState.Loading, "地面网格未就绪");
        if (!supported) return new(NavigationState.Idle, "移动接口不匹配，仅观察");
        if (!permitted) return new(NavigationState.Paused, "移动许可已关闭");
        return new(NavigationState.Idle, CanRoute: true);
    }

    private void RequireIdle(Assembly provider)
    {
        if (Read(provider) is not { State: NavigationState.Idle, CanRoute: true } ||
            remaining.InvokeFunc() is not { Count: 0 }) throw new InvalidOperationException("vnavmesh 已被占用。");
    }

    public async Task<IReadOnlyList<Vector3>> Calculate(Assembly provider, Vector3 start, Vector3 destination, CancellationToken token)
    {
        RequireIdle(provider);
        return await calculate.InvokeFunc(start, destination, false, token).ConfigureAwait(false);
    }

    public Task Move(Assembly provider, List<Vector3> route)
    {
        RequireIdle(provider);
        var executor = Live(provider)!;
        submitted = null;
        submittedPlan = null;
        move.InvokeAction([.. route], false);
        if (executor.Current is { } plan)
        {
            submittedPlan = new(plan);
            submitted = route;
        }
        // The legacy action is synchronous. Monitor its plan on later frames.
        return Task.CompletedTask;
    }

    public bool Owns(Assembly provider, List<Vector3> route) =>
        ReferenceEquals(submitted, route) && submittedPlan?.TryGetTarget(out var plan) == true &&
        ReferenceEquals(plan, Live(provider)?.Current) && Matches(provider, routing) &&
        remaining.InvokeFunc() is { } points && CombatApproach.MatchesSuffix(route, points);

    public void Stop(Assembly provider, List<Vector3> route)
    {
        if (!Owns(provider, route)) return;
        submitted = null;
        submittedPlan = null;
        stop.InvokeAction();
    }

    internal Vector3? FlagPoint(Assembly provider) =>
        flagPoint.Matches(provider) && flagPoint.Handler is Func<Vector3?> sample ? sample() : null;

    internal int Count(Assembly provider) => Matches(provider, routing) ? remaining.InvokeFunc()?.Count ?? -1 : -1;
}
