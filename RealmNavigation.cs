using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MeshStatus = (uint Territory, bool Ground, bool Flight, bool Jumps, bool Building, float Progress);

namespace LocalToolkit;

// Native MTR 2.0 local navigation only. PathTo and MoveTo can plan a different
// route. MoveAlongPath walks exactly the submitted points without queuing.
internal sealed class RealmNavigation(IDalamudPluginInterface pi) : INavigationDriver
{
    private sealed class Endpoint<T>(T ipc) where T : ICallGateSubscriber
    {
        internal readonly T Ipc = ipc;
        private readonly NavigationChannel channel = new(ipc);

        internal bool From<TDelegate>(Assembly provider) where TDelegate : Delegate =>
            channel.Handler is TDelegate handler && handler.Method.Module.Assembly == provider;
    }

    private const string Prefix = "MappingTheRealm.";
    private readonly Endpoint<ICallGateSubscriber<bool>> ready = new(pi.GetIpcSubscriber<bool>(Prefix + "IsReady"));
    private readonly Endpoint<ICallGateSubscriber<bool>> moving = new(pi.GetIpcSubscriber<bool>(Prefix + "IsMoving"));
    private readonly Endpoint<ICallGateSubscriber<bool>> searching = new(pi.GetIpcSubscriber<bool>(Prefix + "IsPathfinding"));
    private readonly Endpoint<ICallGateSubscriber<bool>> pathing = new(pi.GetIpcSubscriber<bool>(Prefix + "IsPathing"));
    private readonly Endpoint<ICallGateSubscriber<bool>> mine = new(pi.GetIpcSubscriber<bool>(Prefix + "IsPathingForCaller"));
    private readonly Endpoint<ICallGateSubscriber<MeshStatus>> mesh = new(pi.GetIpcSubscriber<MeshStatus>(Prefix + "GetMeshStatus"));
    private readonly Endpoint<ICallGateSubscriber<Vector3, float, float, Vector3?>> nearest =
        new(pi.GetIpcSubscriber<Vector3, float, float, Vector3?>(Prefix + "GetNearestPointOnMesh"));
    private readonly Endpoint<ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>> calculate =
        new(pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>(Prefix + "CalculatePath"));
    private readonly Endpoint<ICallGateSubscriber<Vector3[], bool, Task>> move =
        new(pi.GetIpcSubscriber<Vector3[], bool, Task>(Prefix + "MoveAlongPath"));
    private readonly Endpoint<ICallGateSubscriber<Task>> stop = new(pi.GetIpcSubscriber<Task>(Prefix + "StopAsync"));

    private sealed record Submission(Assembly Provider, List<Vector3> Route, Task Completion);
    private sealed record Query(WeakReference<Assembly> Provider, uint? Territory, Vector3 Start)
    {
        internal volatile bool Complete;
    }
    private Query? queryOrigin;
    private Submission? submitted;
    internal Func<uint>? Territory { get; init; }

    private static bool? Flag(Assembly provider, Endpoint<ICallGateSubscriber<bool>> endpoint) =>
        endpoint.From<Func<bool>>(provider) ? endpoint.Ipc.InvokeFunc() : null;

    public NavigationStatus Read(Assembly? provider)
    {
        if (provider == null) return new(NavigationState.Missing);
        try
        {
            // Read occupancy even while the current territory's ground mesh is unavailable.
            var active = Flag(provider, pathing);
            var walking = Flag(provider, moving);
            var query = Flag(provider, searching);
            var owner = active == true && Flag(provider, mine) == true;
            var available = Flag(provider, ready);
            MeshStatus? current = mesh.From<Func<MeshStatus>>(provider) ? mesh.Ipc.InvokeFunc() : null;
            var complete = active.HasValue && walking.HasValue && query.HasValue && available.HasValue && current.HasValue;
            var ground = available == true && current is { Territory: > 0, Ground: true } map &&
                (Territory == null || Territory() == map.Territory);
            var writable = complete && ground && mine.From<Func<bool>>(provider) && stop.From<Func<Task>>(provider) &&
                nearest.From<Func<Vector3, float, float, Vector3?>>(provider) &&
                calculate.From<Func<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>>(provider) &&
                move.From<Func<Vector3[], bool, Task>>(provider);
            // A route reserves movement even before the first waypoint is active.
            // Only a standalone query may be the pending CalculatePath call.
            if (active == true || walking == true)
                return new(NavigationState.Moving, walking == true ? null : "路线已占用，等待移动或收尾", writable, owner);
            if (!complete) return new(NavigationState.Unknown, "等待 MTR 状态接口");
            if (query == true) return new(NavigationState.Calculating, null, writable);
            if (!ground) return new(NavigationState.Loading, current is { Building: true } ? "正在生成地面网格" : "地面网格未就绪");
            return new(NavigationState.Idle, writable ? null : "短途移动接口不完整", writable);
        }
        catch (Exception) { return new(NavigationState.Unknown, "无法确认 MTR 状态"); }
    }

    private bool Current(Assembly provider) =>
        pi.GetPlugin(provider) is { IsLoaded: true, InternalName: "MappingTheRealm" };

    private void RequireIdle(Assembly provider)
    {
        if (Volatile.Read(ref submitted) is { Completion.IsCompleted: false } || !Current(provider) ||
            Read(provider) is not { State: NavigationState.Idle, CanRoute: true })
            throw new InvalidOperationException("MTR 忙碌或地面导航接口未就绪。");
    }

    public async Task<IReadOnlyList<Vector3>> Calculate(Assembly provider, Vector3 start, Vector3 destination,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireIdle(provider);
        var current = queryOrigin = new(new(provider), Territory?.Invoke(), start);
        var points = await calculate.Ipc.InvokeFunc(start, destination, false, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        current.Complete = true;
        return points;
    }

    public Task Move(Assembly provider, List<Vector3> route)
    {
        RequireIdle(provider);
        var query = queryOrigin;
        queryOrigin = null;
        if (query is not { Complete: true } || !query.Provider.TryGetTarget(out var owner) || owner != provider ||
            query.Territory != Territory?.Invoke() || !HasGround(query.Start, route))
            throw new NavigationDeclined("无法确认 MTR 路线的地面连续性，已放弃移动");
        // CombatApproach already bounded the ground route. Keep the caller's list
        // as a submission identity, never hand it to the other plugin.
        var task = move.Ipc.InvokeFunc(route.ToArray(), false);
        var issued = new Submission(provider, route, task);
        Volatile.Write(ref submitted, issued);
        _ = task.ContinueWith(done =>
        {
            _ = done.Exception;
            Interlocked.CompareExchange(ref submitted, null, issued);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    // CalculatePath exports positions without transfer metadata. Do not walk a
    // jump or a drop as a straight segment. Sample only the already bounded
    // route, once before submitting it, allowing normal stairs and slopes.
    private bool HasGround(Vector3 start, List<Vector3> route)
    {
        Vector3? previous = null;
        bool OnGround(Vector3 point)
        {
            if (!float.IsFinite(point.LengthSquared()) ||
                nearest.Ipc.InvokeFunc(point, 0.2f, 0.8f) is not { } hit || !float.IsFinite(hit.LengthSquared()) ||
                MathF.Abs(hit.Y - point.Y) > 0.8f ||
                new Vector2(hit.X - point.X, hit.Z - point.Z).LengthSquared() > 0.04f ||
                (previous is { } last && MathF.Abs(last.Y - hit.Y) > 0.7f)) return false;
            previous = hit;
            return true;
        }

        if (route.Count == 0 || !OnGround(start)) return false;
        var distance = 0f;
        var next = 0.5f;
        foreach (var point in route)
        {
            var length = Vector3.Distance(start, point);
            // CombatApproach clips at 10 m; allow for sub-metre motion during the query.
            if (!float.IsFinite(length) || distance + length > 10.75f) return false;
            while (next < distance + length)
            {
                if (!OnGround(Vector3.Lerp(start, point, (next - distance) / length))) return false;
                next += 0.5f;
            }
            distance += length;
            start = point;
        }
        return OnGround(start);
    }

    public bool Owns(Assembly provider, List<Vector3> route) =>
        Volatile.Read(ref submitted) is { Completion.IsCompleted: false } current &&
        current.Provider == provider && ReferenceEquals(current.Route, route) &&
        Current(provider) && Flag(provider, mine) == true;

    public void Stop(Assembly provider, List<Vector3> route)
    {
        if (!stop.From<Func<Task>>(provider) || !Owns(provider, route)) return;
        // MTR scopes StopAsync to the IPC caller. Never use a global stop command.
        _ = stop.Ipc.InvokeFunc().ContinueWith(static done => _ = done.Exception, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
}
