using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LocalToolkit;

namespace Wayfinder;

internal enum FareMode { Fastest, Cheapest, FreeOnly }

// Derive a fresh policy for each request. An unresolved transfer also rules
// out a nominally free crystal, which could repeat the same ticket prompt.
internal readonly record struct TravelFares(FareMode Requested, bool Enabled, bool AutoPay, bool Unsettled)
{
    internal FareMode Strategy => Unsettled ? FareMode.FreeOnly : Requested;
    internal bool Teleport => Enabled && !Unsettled;
    internal bool NativeCrystals(bool canTeleport, bool grouped) => canTeleport && Teleport && !grouped;
    internal bool Tickets => Teleport && AutoPay && Strategy != FareMode.FreeOnly;
    // Both of the player's transport switches govern NPC entrances. A hold
    // on spending must not itself revoke permission for a zero-gil entrance.
    internal bool AllowFreeWarps => Enabled && AutoPay && Strategy == FareMode.FreeOnly;
    internal bool MayCharge(bool remote, bool grouped) =>
        remote && Teleport && Strategy != FareMode.FreeOnly && (!grouped || AutoPay);
}

// Let MTR search its own transport graph with the current character's unlocks,
// fares, accessible exits and flight data. Only per-request overrides are sent.
internal sealed class TravelGraph
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICallGateSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task> area;
    private readonly NavigationChannel channel, pointChannel;
    private readonly ICallGateSubscriber<uint, Vector3, Dictionary<string, object>, Task> pointRoute;

    internal TravelGraph(IDalamudPluginInterface pi)
    {
        this.pi = pi;
        area = pi.GetIpcSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task>(
            "MappingTheRealm.PathToArea");
        channel = new(area);
        pointRoute = pi.GetIpcSubscriber<uint, Vector3, Dictionary<string, object>, Task>("MappingTheRealm.PathTo");
        pointChannel = new(pointRoute);
    }

    internal bool Available(Assembly provider)
    {
        if (pi.GetPlugin(provider) is not { IsLoaded: true, InternalName: "MappingTheRealm" } ||
            channel.Handler?.Method is not { } method || method.Module.Assembly != provider ||
            method.ReturnType != typeof(Task)) return false;
        var args = method.GetParameters();
        return args.Length == 5 && args[0].ParameterType == typeof(uint) && args[1].ParameterType == typeof(Vector3) &&
            args[2].ParameterType == typeof(float) && args[3].ParameterType == typeof(bool) &&
            Compatible(provider, args[4].ParameterType);
    }

    // JSON conversion ignores unknown keys. Fail closed if an option that
    // constrains route ownership or spending has been renamed or removed.
    internal static bool Compatible(Assembly provider, Type type)
    {
        if (type.Assembly != provider || type.FullName != "MappingTheRealm.Ipc.MovementOptions") return false;
        foreach (var (key, value) in Options(FareMode.FreeOnly, true, false, true, false, mountId: 1))
        {
            var property = type.GetProperty(key);
            if (property?.SetMethod is not { IsPublic: true } ||
                Nullable.GetUnderlyingType(property.PropertyType) != value.GetType()) return false;
        }
        return true;
    }

    // Use only BCL types on the caller side of the IPC boundary. Retaining
    // MTR's record type or serializing a plugin-defined DTO can pin old builds.
    internal static Dictionary<string, object> Options(FareMode fare, bool mount, bool flight,
        bool localOnly, bool teleport, bool afterFerry = false, uint mountId = 0, bool roulette = false, bool autoPayFares = true,
        bool cityNetwork = false, bool party = false, bool allowFreeWarps = false)
    {
        if (cityNetwork && !localOnly) throw new ArgumentException("城内行程不得跨区。");
        if (!Enum.IsDefined(fare)) throw new ArgumentOutOfRangeException(nameof(fare));
        if (afterFerry && (fare != FareMode.FreeOnly || localOnly || teleport))
            throw new ArgumentException("渡船后仅允许免费跨区续程。");
        var paid = !localOnly && teleport && fare != FareMode.FreeOnly;
        // MTR groups free area entrances with paid NPC travel. Only enable
        // those edges under a zero budget when permitted for this request.
        var freeWarps = !localOnly && fare == FareMode.FreeOnly && allowFreeWarps;
        Dictionary<string, object> result = new(StringComparer.Ordinal)
        {
            ["QueueIfBusy"] = false,
            ["ReplaceOwnRoute"] = false,
            ["StayInZone"] = localOnly,
            ["PreferCheapest"] = fare == FareMode.Cheapest,
            ["PreferFastest"] = fare != FareMode.Cheapest,
            ["UseMount"] = mount,
            ["UseFlight"] = mount && flight,
            ["LandAndDismount"] = true,
            ["UseAethernet"] = !localOnly || cityNetwork,
            // The standard teleport can prompt the rest of a party, even
            // when the destination is free. Keep individual tickets available.
            ["UseAetherytes"] = paid && !party,
            ["UseWarps"] = paid && autoPayFares || afterFerry || freeWarps,
            ["UseChocoboPorter"] = paid && autoPayFares,
        };
        // Unset means inherit the provider's preferences for this trip.
        if (mount && (mountId != 0 || roulette))
        {
            result["UseMountRoulette"] = mountId == 0;
            result["MountId"] = mountId;
        }
        // Keep MTR's reserve, excluded crystals and ticket settings on paid
        // routes. A free route additionally blocks all gil-bearing graph edges.
        if (!paid) result["MinimumGilReserve"] = 999_999_999;
        return result;
    }

    internal static float ArrivalRadius(float tolerance) =>
        tolerance is >= 0.5f and <= 10f ? tolerance - .25f : throw new ArgumentOutOfRangeException(nameof(tolerance));

    // Open water has no landable floor. Use a one-zone, no-fee path to the
    // actual XYZ, never the shore or the floor below a suspended objective.
    internal Task Swim(Assembly provider, uint territory, Vector3 point)
    {
        if (territory is 0 or > ushort.MaxValue || !float.IsFinite(point.LengthSquared()) ||
            point == Vector3.Zero || Math.Abs(point.X) >= 10000 || Math.Abs(point.Y) >= 10000 ||
            Math.Abs(point.Z) >= 10000 || !Available(provider) || pointChannel.Handler?.Method is not { } method ||
            method.Module.Assembly != provider || method.ReturnType != typeof(Task) || method.GetParameters() is not
                [var zone, var target, var options] || zone.ParameterType != typeof(uint) ||
                target.ParameterType != typeof(Vector3) || !Compatible(provider, options.ParameterType))
            throw new NavigationDeclined("MTR 的水中三维接口暂不可用。");
        return pointRoute.InvokeFunc(territory, point, SwimOptions());
    }

    internal static Dictionary<string, object> SwimOptions()
    {
        var options = Options(FareMode.FreeOnly, false, false, true, false);
        options["LandAndDismount"] = false;
        return options;
    }

    internal Task Start(Assembly provider, uint territory, Vector3 point, FareMode fare,
        bool mount, bool flight, bool localOnly, bool teleport, float tolerance = 2.85f, bool afterFerry = false,
        uint mountId = 0, bool roulette = false, bool autoPayFares = true, bool cityNetwork = false, bool party = false,
        bool allowFreeWarps = false)
    {
        if (territory is 0 or > ushort.MaxValue || !float.IsFinite(point.LengthSquared()) ||
            point == Vector3.Zero || Math.Abs(point.X) >= 10000 || Math.Abs(point.Y) >= 10000 ||
            Math.Abs(point.Z) >= 10000) throw new ArgumentException("任务目标或地图无效。");
        if (!Available(provider)) throw new NavigationDeclined("MTR 跨区接口或费用限制不兼容。");
        // PathTo does not implement LandAndDismount. PathToArea verifies the
        // floor, includes height and lands before the caller rechecks the NPC.
        return area.InvokeFunc(territory, point, ArrivalRadius(tolerance), true,
            Options(fare, mount, flight, localOnly, teleport, afterFerry, mountId, roulette,
                autoPayFares, cityNetwork, party, allowFreeWarps));
    }
}
