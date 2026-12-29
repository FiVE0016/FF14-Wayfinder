using System.Numerics;
using System.Reflection;

namespace LocalToolkit;

internal enum NavigationState { Missing, Loading, Idle, Calculating, Moving, Paused, Unknown }
internal enum NavigationMode { PreferRealm, RealmOnly, VnavOnly }
internal enum NavigationEngine { None, Realm, Vnav, Navex }

internal sealed class NavigationDeclined(string reason) : InvalidOperationException(reason);

internal readonly record struct NavigationStatus(NavigationState State, string? Detail = null, bool CanRoute = false, bool Own = false)
{
    internal bool Active => State is NavigationState.Moving or NavigationState.Calculating || Own;
    internal bool Yield => Active || State is NavigationState.Unknown or NavigationState.Paused;
}

internal readonly record struct NavigationSnapshot(NavigationStatus Realm, NavigationStatus Vnav, NavigationStatus Navex)
{
    internal NavigationStatus Get(NavigationEngine engine) => engine switch
    {
        NavigationEngine.Realm => Realm,
        NavigationEngine.Vnav => Vnav,
        NavigationEngine.Navex => Navex,
        _ => default,
    };

    internal bool Active => Realm.Active || Vnav.Active || Navex.Active;
    internal bool Yield => Realm.Yield || Vnav.Yield || Navex.Yield;

    // Never bypass a busy engine, a pause or an unreadable provider by trying a different engine.
    // The legacy numeric value zero remains automatic for existing configurations.
    internal NavigationEngine Select(NavigationMode mode) => Select(mode, false, false);

    internal NavigationEngine Select(NavigationMode mode, bool excludeNavex, bool excludeVnav)
    {
        if (Yield) return NavigationEngine.None;
        if (mode == NavigationMode.PreferRealm && !excludeNavex && CanSubmit(NavigationEngine.Navex))
            return NavigationEngine.Navex;
        if (mode is NavigationMode.PreferRealm or NavigationMode.VnavOnly &&
            !excludeVnav && CanSubmit(NavigationEngine.Vnav)) return NavigationEngine.Vnav;
        if (mode is NavigationMode.PreferRealm or NavigationMode.RealmOnly &&
            CanSubmit(NavigationEngine.Realm)) return NavigationEngine.Realm;
        return NavigationEngine.None;
    }

    internal bool CanSubmit(NavigationEngine engine) => !Yield &&
        Get(engine) is { State: NavigationState.Idle, CanRoute: true };

    internal bool CanContinue(NavigationEngine engine, bool calculating, bool ownsRoute)
    {
        if (engine != NavigationEngine.Navex && Navex.Yield ||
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
