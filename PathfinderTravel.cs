using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace LocalToolkit;

internal enum PathfinderResult { None, Busy, Running, Arrived, Failed, Interrupted }

// Pathfinder owns complete trips. A combat driver also needs a cancellable mesh query
// and the ability to follow an approved prefix. Never emulate that with GoTo.
internal class PathfinderMonitor(IDalamudPluginInterface pi)
{
    // All clients run on the same framework thread, but in different assembly
    // load contexts. Keep only weak core-library values in the shared slot.
    // The provider may not publish Travelling until after the IPC call returns.
    private static readonly LocalDataStoreSlot Dispatch = Thread.GetNamedDataSlot("FF14.LocalToolkit.FF14.Pathfinder.Dispatch.v1");
    protected readonly NavigationChannel endpoint = new(pi.GetIpcSubscriber<bool>("Pathfinder.Travelling"));
    protected string Caller => pi.InternalName;
    protected bool Reserved => Thread.GetData(Dispatch) is
        ValueTuple<WeakReference<Delegate>, WeakReference<object>, long> value &&
        value.Item3 > Environment.TickCount64 && value.Item1.TryGetTarget(out var gate) &&
        ReferenceEquals(gate, endpoint.Handler);

    internal bool Releasing => Reserved && Thread.GetData(Dispatch) is
        ValueTuple<WeakReference<Delegate>, WeakReference<object>, long> hold &&
        hold.Item2.TryGetTarget(out var client) && ReferenceEquals(client, this) &&
        Read().State == NavigationState.Calculating;

    protected void Reserve(Delegate gate) => Thread.SetData(Dispatch,
        (new WeakReference<Delegate>(gate), new WeakReference<object>(this), Environment.TickCount64 + 2000));

    protected void ReleaseReservation(int grace)
    {
        if (Thread.GetData(Dispatch) is ValueTuple<WeakReference<Delegate>, WeakReference<object>, long> value &&
            value.Item2.TryGetTarget(out var client) && ReferenceEquals(client, this))
            Thread.SetData(Dispatch, grace == 0 ? null : (value.Item1, value.Item2, Environment.TickCount64 + grace));
    }

    protected bool Loaded(string id) => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == id);
    protected readonly ICallGateSubscriber<bool> Travelling = pi.GetIpcSubscriber<bool>("Pathfinder.Travelling");
    private readonly ICallGateSubscriber<int> version = pi.GetIpcSubscriber<int>("Pathfinder.Version");
    private readonly ICallGateSubscriber<bool> ready = pi.GetIpcSubscriber<bool>("Pathfinder.Ready");

    internal bool Busy => Read().Yield;
    protected bool AcceptsTrips => version.HasFunction && version.InvokeFunc() == 1 &&
        ready.HasFunction && ready.InvokeFunc();

    // Ready excludes duties but does not imply idle. Check movement first, even
    // if the player has disabled new IPC requests since starting a trip.
    internal NavigationStatus Read()
    {
        try
        {
            if (!Travelling.HasFunction)
                return Loaded("TanLuZhe")
                    ? new(NavigationState.Unknown, "等待探路者接口") : default;
            if (Travelling.InvokeFunc()) return new(NavigationState.Moving);
            if (Reserved) return new(NavigationState.Calculating, "等待行程交接");
        }
        catch (Exception) { return new(NavigationState.Unknown, "读取探路者状态失败"); }
        // Occupancy is known idle. A broken readiness endpoint should only
        // disqualify this provider, not suppress a healthy ground driver.
        try
        {
            if (AcceptsTrips)
                return new(NavigationState.Idle, CanRoute: true);
        }
        catch (Exception) { }
        return new(NavigationState.Idle, "暂不可接收行程");
    }
}

// One per independent controller. All calls, including Stop, go through Dalamud
// IPC so the provider can enforce its caller identity. Never parse status text.
internal sealed class PathfinderTravel(IDalamudPluginInterface pi) : PathfinderMonitor(pi), IDisposable
{
    private readonly ICallGateSubscriber<bool> sparrow = pi.GetIpcSubscriber<bool>("Sparrow.Busy");
    private readonly ICallGateSubscriber<string> asker = pi.GetIpcSubscriber<string>("Pathfinder.Asker");
    private readonly ICallGateSubscriber<string> stop = pi.GetIpcSubscriber<string>("Pathfinder.Stop");
    private readonly ICallGateSubscriber<bool, string, object?> finished =
        pi.GetIpcSubscriber<bool, string, object?>("Pathfinder.Finished");
    private readonly ICallGateSubscriber<string> flag = pi.GetIpcSubscriber<string>("Pathfinder.GoToFlag");
    private readonly ICallGateSubscriber<uint, Vector3, string> point = pi.GetIpcSubscriber<uint, Vector3, string>("Pathfinder.GoTo");
    private readonly ICallGateSubscriber<uint, Vector2, string> flat = pi.GetIpcSubscriber<uint, Vector2, string>("Pathfinder.GoToPoint");
    private readonly ICallGateSubscriber<uint, int, int, uint, string> plot = pi.GetIpcSubscriber<uint, int, int, uint, string>("Pathfinder.GoToPlot");
    private readonly ICallGateSubscriber<uint, string> world = pi.GetIpcSubscriber<uint, string>("Pathfinder.GoToWorld");
    private WeakReference<Delegate>? submitted;
    private string? owner;
    private bool disposed, subscribed;
    private bool? arrived;
    private long idleSince;
    internal bool Active => submitted != null;

    private bool SparrowOccupied()
    {
        try
        {
            return sparrow.HasFunction ? sparrow.InvokeFunc() :
                Loaded("Sparrow");
        }
        catch (Exception) { return true; }
    }

    internal bool Ready => !disposed && !Active && Read().CanRoute && !SparrowOccupied();
    internal PathfinderResult GoToFlag() => Start(flag.InvokeFunc);
    internal PathfinderResult GoTo(uint area, Vector3 target) => area > 0 && float.IsFinite(target.LengthSquared())
        ? Start(() => point.InvokeFunc(area, target)) : PathfinderResult.Failed;
    internal PathfinderResult GoToPoint(uint area, Vector2 target) => area > 0 && float.IsFinite(target.LengthSquared())
        ? Start(() => flat.InvokeFunc(area, target)) : PathfinderResult.Failed;
    internal PathfinderResult GoToWorld(uint server) => server != 0
        ? Start(() => world.InvokeFunc(server)) : PathfinderResult.Failed;
    internal PathfinderResult GoToPlot(uint area, int ward, int number, uint server) =>
        area > 0 && ward is >= 1 and <= 30 && number is >= 0 and <= 60
            ? Start(() => plot.InvokeFunc(area, ward, number, server)) : PathfinderResult.Failed;

    private PathfinderResult Start(Func<string> send)
    {
        if (disposed) return PathfinderResult.None;
        if (Active || SparrowOccupied()) return PathfinderResult.Busy;
        var status = Read();
        if (status.Yield) return PathfinderResult.Busy;
        if (!status.CanRoute) return PathfinderResult.None;
        try
        {
            if (endpoint.Handler is not { } binding || !asker.HasFunction || !stop.HasFunction)
                return PathfinderResult.None;
            if (!subscribed)
            {
                finished.Subscribe(OnFinished);
                subscribed = true;
            }
            if (Travelling.InvokeFunc() || SparrowOccupied() || Reserved) return PathfinderResult.Busy;
            Reserve(binding);
            // An old trip can finish synchronously inside a replacement call.
            // Only arm the new receipt once the provider actually accepts it.
            if (send() != "")
            {
                ReleaseReservation(0);
                return Busy ? PathfinderResult.Busy : PathfinderResult.Failed;
            }
            submitted = new(binding);
            if (Travelling.InvokeFunc() && asker.InvokeFunc() is { Length: > 0 } identity) owner = identity;
            return PathfinderResult.Running;
        }
        catch (Exception)
        {
            if (Active) return PathfinderResult.Running;
            ReleaseReservation(0);
            return Busy ? PathfinderResult.Busy : PathfinderResult.Failed;
        }
    }

    private void OnFinished(bool success, string _)
    {
        if (Active) arrived ??= success;
    }

    private bool SameProvider => submitted != null && submitted.TryGetTarget(out var old) &&
        ReferenceEquals(old, endpoint.Handler);

    // v1 delivers Finished(false, ...) for the old destination *inside* GoTo.
    // Only the controller with the original receipt may replace that destination.
    // Do not use Ready/Start here: they deliberately reject occupied routes.
    internal PathfinderResult TryRetarget(uint area, Vector3 target)
    {
        var state = Poll();
        if (state != PathfinderResult.Running) return state;
        try
        {
            if (!SameProvider || endpoint.Handler is not { } binding)
                return Clear(PathfinderResult.Interrupted);
            if (!Travelling.InvokeFunc()) return PathfinderResult.Busy;
            if (arrived != null || asker.InvokeFunc() is not { Length: > 0 } current ||
                current != (owner ?? Caller)) return Clear(PathfinderResult.Interrupted);
            if (SparrowOccupied()) { Stop(); return PathfinderResult.Interrupted; }
            if (area > 0 && float.IsFinite(target.LengthSquared()) && AcceptsTrips && point.HasFunction)
            {
                Reserve(binding);
                if (point.InvokeFunc(area, target) == "")
                {
                    // The old callback is consumed. Keep the provider, caller and
                    // subscription, and await a distinct receipt for the new leg.
                    arrived = null;
                    idleSince = 0;
                    return PathfinderResult.Running;
                }
            }
        }
        catch (Exception) { /* Retire our old destination before falling back. */ }
        Stop();
        return PathfinderResult.Failed;
    }

    internal PathfinderResult Poll()
    {
        if (!Active) return PathfinderResult.None;
        try
        {
            if (!SameProvider) return Clear(Busy ? PathfinderResult.Interrupted : PathfinderResult.Failed);
            if (Travelling.InvokeFunc())
            {
                idleSince = 0;
                var current = asker.InvokeFunc();
                if (arrived != null || string.IsNullOrEmpty(current) || current != (owner ?? Caller))
                    return Clear(PathfinderResult.Interrupted);
                owner = current;
                return PathfinderResult.Running;
            }
            if (arrived is { } ok) return Clear(ok ? PathfinderResult.Arrived : PathfinderResult.Failed);
            // Allow a delayed completion report. Never infer arrival from inactivity.
            var now = Environment.TickCount64;
            if (idleSince == 0) idleSince = now;
            return now - idleSince < 600 ? PathfinderResult.Running : Clear(PathfinderResult.Failed);
        }
        catch (Exception)
        {
            if (Busy) return PathfinderResult.Running;
            return Clear(PathfinderResult.Failed);
        }
    }

    private PathfinderResult Clear(PathfinderResult result)
    {
        ReleaseReservation(result == PathfinderResult.None ? 600 : 80);
        submitted = null;
        owner = null;
        arrived = null;
        idleSince = 0;
        return result;
    }

    internal void Stop()
    {
        if (!Active) return;
        try
        {
            if (arrived == null && SameProvider && Travelling.InvokeFunc() &&
                asker.InvokeFunc() is { Length: > 0 } current && current == (owner ?? Caller)) stop.InvokeFunc();
        }
        catch (Exception) { /* The global occupancy check still protects subsequent dispatches. */ }
        finally { Clear(PathfinderResult.None); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        if (subscribed) finished.Unsubscribe(OnFinished);
    }
}
