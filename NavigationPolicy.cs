using System.Numerics;
using System.Reflection;

namespace LocalToolkit;

internal enum NavigationState { Missing, Loading, Idle, Calculating, Moving, Paused, Unknown }
internal enum NavigationMode { PreferRealm, RealmOnly, VnavOnly }
internal enum NavigationEngine { None, Realm, Vnav, Navex, Sparrow }

internal enum NavigationScene { Local, LongWalk, Combat, Transport, Direct }

internal static class NavigationPolicy
{
    internal const float LongDistance = 50f;

    internal static NavigationScene Walk(float distance) =>
        float.IsFinite(distance) && distance >= LongDistance ? NavigationScene.LongWalk : NavigationScene.Local;
}

internal sealed class NavigationDeclined(string reason) : InvalidOperationException(reason);

internal readonly record struct NavigationStatus(NavigationState State, string? Detail = null, bool CanRoute = false, bool Own = false)
{
    internal bool Active => State is NavigationState.Moving or NavigationState.Calculating || Own;
    internal bool Yield => Active || State is NavigationState.Unknown or NavigationState.Paused;
}

internal readonly record struct NavigationSnapshot(NavigationStatus Realm, NavigationStatus Vnav, NavigationStatus Navex,
    NavigationStatus Sparrow = default, NavigationStatus Pathfinder = default)
{
    internal NavigationStatus Get(NavigationEngine engine) => engine switch
    {
        NavigationEngine.Realm => Realm,
        NavigationEngine.Vnav => Vnav,
        NavigationEngine.Navex => Navex,
        NavigationEngine.Sparrow => Sparrow,
        _ => default,
    };

    internal bool Active => Realm.Active || Vnav.Active || Navex.Active || Sparrow.Active || Pathfinder.Active;
    internal bool Yield => Realm.Yield || Vnav.Yield || Navex.Yield || Sparrow.Yield || Pathfinder.Yield;

    // Never bypass a busy engine, a pause or an unreadable provider by trying a different engine.
    // The legacy numeric value zero remains automatic for existing configurations.
    internal NavigationEngine Select(NavigationMode mode) => Select(mode, false, false);

    internal NavigationEngine Select(NavigationMode mode, bool excludeNavex, bool excludeVnav) =>
        SelectFor(NavigationScene.Local, mode, excludeNavex, excludeVnav);

    internal NavigationEngine SelectFor(NavigationScene scene, NavigationMode mode = NavigationMode.PreferRealm,
        bool excludeNavex = false, bool excludeVnav = false, bool excludeRealm = false, bool excludeSparrow = false)
    {
        if (Yield) return NavigationEngine.None;
        var automatic = mode == NavigationMode.PreferRealm;
        var realm = (automatic || mode == NavigationMode.RealmOnly) && !excludeRealm && CanSubmit(NavigationEngine.Realm);
        var vnav = (automatic || mode == NavigationMode.VnavOnly) && !excludeVnav && CanSubmit(NavigationEngine.Vnav);
        // A free-form segment and a transport itinerary are not interchangeable
        // with a ground query. Their callers also check the exact IPC contract.
        if (scene == NavigationScene.Direct) return vnav ? NavigationEngine.Vnav : NavigationEngine.None;
        if (scene == NavigationScene.Transport) return realm ? NavigationEngine.Realm : NavigationEngine.None;
        if (automatic && !excludeSparrow && CanSubmit(NavigationEngine.Sparrow)) return NavigationEngine.Sparrow;
        if (scene == NavigationScene.LongWalk && realm) return NavigationEngine.Realm;
        if (automatic && !excludeNavex && CanSubmit(NavigationEngine.Navex)) return NavigationEngine.Navex;
        if (vnav) return NavigationEngine.Vnav;
        return realm ? NavigationEngine.Realm : NavigationEngine.None;
    }

    // World travel uses a separate set of IPCs. Do not mistake a functioning
    // short-range MTR driver for a compatible flag or aetheryte endpoint.
    internal NavigationEngine LocalTravel(float distance, bool travelReady, bool preferMount = false)
    {
        var scene = preferMount ? NavigationScene.LongWalk : NavigationPolicy.Walk(distance);
        var travel = this with { Realm = Realm with { CanRoute = travelReady } };
        return travel.SelectFor(scene);
    }

    internal bool WaitForGround(bool triedNavex, bool triedVnav, bool triedSparrow = false) =>
        !Yield && SelectFor(NavigationScene.Local, excludeNavex: triedNavex, excludeVnav: triedVnav,
            excludeSparrow: triedSparrow) == NavigationEngine.None &&
        (!triedNavex && Navex.State == NavigationState.Loading || !triedVnav && Vnav.State == NavigationState.Loading ||
         !triedSparrow && Sparrow.State == NavigationState.Loading);

    internal bool CanSubmit(NavigationEngine engine) => !Yield &&
        Get(engine) is { State: NavigationState.Idle, CanRoute: true };

    internal bool CanContinue(NavigationEngine engine, bool calculating, bool ownsRoute)
    {
        if (Pathfinder.Yield || engine != NavigationEngine.Sparrow && Sparrow.Yield ||
            engine != NavigationEngine.Navex && Navex.Yield ||
            engine != NavigationEngine.Realm && Realm.Yield ||
            engine != NavigationEngine.Vnav && Vnav.Yield) return false;
        var current = Get(engine);
        if (!current.CanRoute) return false;
        if (calculating) return !current.Own && current.State is NavigationState.Idle or NavigationState.Calculating;
        return ownsRoute && current.State == NavigationState.Moving;
    }
}

internal interface INavigationDriver
{
    NavigationStatus Read(Assembly? provider);
    Task<IReadOnlyList<Vector3>> Calculate(Assembly provider, Vector3 start, Vector3 destination, CancellationToken token);
    Task Move(Assembly provider, List<Vector3> route);
    bool Owns(Assembly provider, List<Vector3> route);
    void Stop(Assembly provider, List<Vector3> route);
}

// Pin the channel, never a provider's delegate. Reloading a plugin replaces the latter.
internal sealed class NavigationChannel
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly Func<Delegate?>? handler;
    internal NavigationChannel(object ipc, bool action = false)
    {
        var channel = ipc.GetType().GetProperty("Channel", Instance)?.GetValue(ipc);
        var property = channel?.GetType().GetProperty(action ? "Action" : "Func", Instance);
        if (property?.GetMethod is { } getter && typeof(Delegate).IsAssignableFrom(property.PropertyType))
            handler = getter.CreateDelegate<Func<Delegate?>>(channel);
    }
    internal Delegate? Handler => handler?.Invoke();
    internal bool Matches(Assembly provider) => Handler?.Method.Module.Assembly == provider;
}
