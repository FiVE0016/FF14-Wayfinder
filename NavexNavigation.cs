using System.Reflection;
using System.Numerics;
using PlanInfo = (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction,
    System.Numerics.Vector3? Destination, System.Collections.Generic.List<System.Numerics.Vector3> Waypoints);
using System.Runtime.CompilerServices;
using Dalamud.Plugin;

namespace LocalToolkit;

// Navex 1.0.4: Move.CurrentPlanID can be zero during a direct path or a separate
// query. Observe the live provider's public state instead of copying its route.
internal sealed partial class NavexNavigation(IDalamudPluginInterface pi) : INavigationDriver
{
    private readonly NavigationChannel currentPlan = new(pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID"));
    private static readonly ConditionalWeakTable<Delegate, Reader> Readers = new();
    internal static void ClearCache() => Readers.Clear();

    // Navex 1.0.7. Use caller-created IDs, never the global Move.To or Move.Stop.
    // Poll GetInfo on framework updates, not on a continuation or a worker thread.
    private readonly NavigationChannel create = new(pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create"));
    private readonly NavigationChannel info = new(pi.GetIpcSubscriber<ulong, PlanInfo>("Navex.Plan.GetInfo"));
    private readonly NavigationChannel execute = new(pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute"));
    private readonly NavigationChannel release = new(pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release"), true);
    private readonly NavigationChannel resolve = new(pi.GetIpcSubscriber<Vector2, Vector3?>("Navex.Query.ResolveWorldXZ"));
    private ulong plan;
    private WeakReference<Delegate>? endpoint;
    private TaskCompletionSource<IReadOnlyList<Vector3>>? pending;
    private CancellationToken cancellation;
    private Vector3 destination;
    private List<Vector3>? readyPath, submitted;

    private bool Supports(Assembly provider) =>
        create.Handler is Func<Vector3, Vector3, int, float, ulong> && create.Matches(provider) &&
        info.Handler is Func<ulong, PlanInfo> && info.Matches(provider) &&
        execute.Handler is Func<ulong, bool> && execute.Matches(provider) &&
        release.Handler is Action<ulong> && release.Matches(provider);

    private bool SameInstance(Assembly provider) => plan != 0 && endpoint?.TryGetTarget(out var original) == true &&
        ReferenceEquals(original, currentPlan.Handler) && currentPlan.Matches(provider);

    public NavigationStatus Read(Assembly? provider)
    {
        if (provider == null) return new(NavigationState.Missing);
        try
        {
            var state = Observe(provider, currentPlan.Handler);
            if (state.State is NavigationState.Missing or NavigationState.Unknown) return state;
            if (!Supports(provider)) return state with { Detail = "计划接口未就绪，仅观察" };
            if (plan != 0 && !SameInstance(provider)) Abandon(null);
            if (pending != null)
            {
                if (cancellation.IsCancellationRequested) Abandon(provider);
                else
                {
                    var result = ((Func<ulong, PlanInfo>)info.Handler!)(plan);
                    if (result.State != 1)
                    {
                        var task = pending;
                        pending = null;
                        if (Complete(result, destination))
                        {
                            readyPath = [.. result.Waypoints];
                            task.TrySetResult(result.Waypoints);
                        }
                        else
                        {
                            task.TrySetResult([]);
                            Abandon(provider);
                        }
                    }
                }
            }
            if (pending != null && state.State == NavigationState.Idle) state = new(NavigationState.Calculating);
            var moving = state.State == NavigationState.Moving;
            var own = submitted != null && SameInstance(provider) && ((Func<ulong>)currentPlan.Handler!)() == plan;
            return state with { CanRoute = state.State is NavigationState.Idle or NavigationState.Calculating || moving && own, Own = own };
        }
        catch (Exception) { return new(NavigationState.Unknown, "无法读取 Navex 状态"); }
    }

    private static bool Complete(PlanInfo result, Vector3 target) =>
        result is { State: 2, PathStatus: 1 or 2, CurrentStep: 0, TotalSteps: > 0 and <= 4096,
            Waypoints: { Count: > 0 } } && result.Waypoints.Count == result.TotalSteps &&
        result.Waypoints.All(static p => float.IsFinite(p.LengthSquared())) &&
        Vector3.DistanceSquared(result.Waypoints[^1], target) <= 9;

    internal Vector3? FlagPoint(Assembly provider, Vector2 xz) =>
        resolve.Matches(provider) && resolve.Handler is Func<Vector2, Vector3?> sample ? sample(xz) : null;

    public Task<IReadOnlyList<Vector3>> Calculate(Assembly provider, Vector3 start, Vector3 target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Read(provider) is not { State: NavigationState.Idle, CanRoute: true } ||
            !float.IsFinite(Vector3.DistanceSquared(start, target)))
            throw new NavigationDeclined("Navex 无法开始地面寻路。");
        if (plan != 0) Abandon(provider);
        endpoint = new(currentPlan.Handler!);
        // NavigationMode.Ground = 1. Do not let a ground request mount or fly.
        plan = ((Func<Vector3, Vector3, int, float, ulong>)create.Handler!)(start, target, 1, 0);
        if (plan == 0) throw new NavigationDeclined("Navex 地面网格未就绪。");
        destination = target;
        cancellation = token;
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return pending.Task;
    }

    public Task Move(Assembly provider, List<Vector3> route)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Read(provider) is not { State: NavigationState.Idle, CanRoute: true } ||
            !SameInstance(provider) || submitted != null || readyPath == null || !route.SequenceEqual(readyPath))
            throw new NavigationDeclined("Navex 原计划已变化或路径被截断。");
        var result = ((Func<ulong, PlanInfo>)info.Handler!)(plan);
        if (!Complete(result, destination) || !route.SequenceEqual(result.Waypoints))
            throw new NavigationDeclined("Navex 原始路径已失效。");
        if (!((Func<ulong, bool>)execute.Handler!)(plan))
            throw new NavigationDeclined("Navex 未接收本次计划。");
        submitted = route;
        return Task.CompletedTask;
    }

    public bool Owns(Assembly provider, List<Vector3> route) =>
        SameInstance(provider) && ReferenceEquals(submitted, route) &&
        currentPlan.Handler is Func<ulong> id && id() == plan;

    // Navex clears the active ID and waypoints at arrival. Only the exact
    // plan we submitted can attest its final state before Release.
    internal bool Arrived(Assembly provider, List<Vector3> route) =>
        SameInstance(provider) && ReferenceEquals(submitted, route) &&
        currentPlan.Handler is Func<ulong> current && current() == 0 &&
        info.Matches(provider) && info.Handler is Func<ulong, PlanInfo> read &&
        IsArrival(read(plan).State);

    internal static bool IsArrival(int state) => state == 5; // Arrived, distinct from Canceled / UserCanceled

    public void Stop(Assembly provider, List<Vector3> route)
    {
        if (ReferenceEquals(route, submitted)) Abandon(provider);
    }

    internal void Abandon(Assembly? provider)
    {
        var id = plan;
        var same = provider != null && SameInstance(provider) && release.Matches(provider);
        plan = 0;
        pending?.TrySetCanceled();
        pending = null;
        cancellation = default;
        endpoint = null;
        readyPath = submitted = null;
        // The provider also cancels an outstanding query, or stops execution only
        // when its current plan is this exact ID. A replacement route is untouched.
        if (same && release.Handler is Action<ulong> forget) forget(id);
    }

    private static NavigationStatus Observe(Assembly provider, Delegate? source)
    {
        if (source is not Func<ulong> || source.Method.Module.Assembly != provider)
            return new(NavigationState.Unknown, "等待 Navex 接口");
        // Do not pin old providers after unload or reuse a stale reader on reload.
        var reader = Readers.GetValue(source, static handler => new Reader(handler));
        return reader.Sample?.Invoke() ?? new(NavigationState.Unknown, "Navex 状态接口不匹配");
    }

    private sealed class Reader
    {
        internal readonly Func<NavigationStatus>? Sample;

        internal Reader(Delegate handler)
        {
            var owner = handler.Target;
            if (owner == null || owner.GetType().FullName != "Navex.Integration.PluginIPC" ||
                owner.GetType().Assembly.GetName().Name != "Navex" || handler.Method.DeclaringType != owner.GetType()) return;
            try
            {
                // Resolve by type; the captured constructor field names are compiler generated.
                var assembly = owner.GetType().Assembly;
                object Service(string name)
                {
                    var type = assembly.GetType("Navex.Runtime." + name, true)!;
                    return owner.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                        .Single(f => f.FieldType == type).GetValue(owner) ?? throw new InvalidOperationException();
                }
                static Func<bool> Flag(object obj, string name) =>
                    obj.GetType().GetProperty(name)!.GetMethod!.CreateDelegate<Func<bool>>(obj);

                var executor = Service("NavigationMoveExecutor");
                var get = executor.GetType().GetMethod("GetState", Type.EmptyTypes)!;
                var state = get.ReturnType;
                if (state != assembly.GetType("Navex.Movement.NavigationMoveState") ||
                    Enum.GetUnderlyingType(state) != typeof(int) ||
                    !Enum.GetNames(state).SequenceEqual(["Idle", "Planning", "Moving", "Unstucking", "Paused"]) ||
                    !Enum.GetValuesAsUnderlyingType(state).Cast<int>().SequenceEqual([0, 1, 2, 3, 4])) return;
                var movement = get.CreateDelegate<Func<int>>(executor);
                var queries = Flag(Service("NavigationService"), "HasActiveQueries");
                var loader = Service("NavDataLoader");
                var ground = Flag(loader, "IsGroundReady");
                var ready = Flag(loader, "IsReady");
                var building = Flag(loader, "IsBuilding");
                Sample = () => movement() switch
                {
                    1 => new(NavigationState.Calculating),
                    2 => new(NavigationState.Moving),
                    3 => new(NavigationState.Moving, "正在脱困"),
                    4 => new(NavigationState.Paused, "保留当前路线"),
                    0 when queries() => new(NavigationState.Calculating, "有路径查询"),
                    0 when ready() => new(NavigationState.Idle),
                    0 when ground() => new(NavigationState.Idle, "地面就绪，飞行未就绪"),
                    0 => new(NavigationState.Loading, building() ? "正在生成导航网格" : "地面网格未就绪"),
                    _ => new(NavigationState.Unknown, "未知移动状态"),
                };
            }
            catch (Exception) { /* A different contract must never look idle. */ }
        }
    }
}
