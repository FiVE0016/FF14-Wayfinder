using System.Globalization;
using System.Numerics;
using System.Reflection;

namespace Wayfinder;

// MTR 2.0.0.5 and 2.0.0.6 have a public status IPC but no IPC for the fare on the active
// command. Read the same view the travel UI uses, without retaining any
// third-party instance, type, method or delegate after the call.
internal sealed class BoardingEvidence
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly record struct Step(int Number, int Count, uint Zone, uint Warp, uint Npc,
        Vector3 Source, Vector3 Arrival, ulong Fare);
    private WeakReference<object>? previous;
    private FerryLeg? cached;
    private Step prior;

    private static object? Get(object value, string key) =>
        value.GetType().GetProperty(key, Instance)?.GetValue(value);

    internal bool Read(Assembly provider, Delegate handler, uint zone, out FerryLeg leg)
    {
        leg = null!;
        if (provider.GetName() is not { Name: "MappingTheRealm", Version: { Major: 2, Minor: 0, Build: 0, Revision: 5 or 6 } } ||
            handler is not Func<string> || handler.Method.Module.Assembly != provider ||
            handler.Method.Name != "NavigationStatus" || handler.Target is not { } host ||
            host.GetType().FullName != "MappingTheRealm.TravelHost" || host.GetType().Assembly != provider ||
            Get(host, "Stopping") is not false || Get(host, "RouteOwner") is not "Wayfinder" ||
            Get(host, "UiCurrentCommand") is not { } command ||
            Get(host, "UiRouteStepIndex") is not int index || Get(host, "UiRouteSteps") is not Array steps ||
            Get(host, "LatestReport") is not { } report || Get(report, "Owner") is not "Wayfinder" ||
            Get(report, "Title") is not string title || !title.StartsWith("PathToArea · T", StringComparison.Ordinal) ||
            report.GetType().GetMethod("Read", Instance, Type.EmptyTypes)?.Invoke(report, null) is not { } snapshot)
            return false;
        return Current(command, steps, index, snapshot, zone, out leg);
    }

    private bool Current(object command, Array steps, int index, object snapshot, uint zone, out FerryLeg leg)
    {
        leg = null!;
        if (zone is 0 or > ushort.MaxValue || steps.Rank != 1 || (uint)index >= steps.Length ||
            Get(snapshot, "Active") is not true || Get(command, "Type")?.ToString() != "UseWarp" ||
            Get(command, "FromTerritoryId") is not uint origin || origin != zone ||
            Get(command, "TargetTerritoryId") is not uint destination || destination != zone ||
            Get(command, "Flags") is not 0u || Get(command, "TertiaryId") is not 0u ||
            Get(command, "PrimaryId") is not uint warp || warp is < 131072 or > 196607 ||
            Get(command, "SecondaryId") is not uint npc || npc is < 1000000 or >= 2000000 ||
            Get(command, "Position") is not Vector3 arrival || Get(command, "FallbackPosition") is not Vector3 source ||
            !Valid(source) || !Valid(arrival) || Vector3.DistanceSquared(source, arrival) < 400 ||
            steps.GetValue(index) is not { } step || Get(step, "Mode")?.ToString() != "Warp" ||
            !Equals(Get(step, "FromTerritoryId"), zone) || !Equals(Get(step, "ToTerritoryId"), zone) ||
            !Equals(Get(step, "From"), source) || !Equals(Get(step, "To"), arrival) ||
            Get(step, "MetadataId") as string != $"{warp}:{npc}:npc" ||
            Get(step, "GilCost") is not ulong fare || fare > 999_999_999) return false;

        // MTR replaces this immutable snapshot when it appends an event. Never
        // walk the history repeatedly while the same warp is awaiting a reply.
        var key = new Step(index + 1, steps.Length, zone, warp, npc, source, arrival, fare);
        if (prior == key && previous?.TryGetTarget(out var seen) == true && ReferenceEquals(seen, snapshot))
        {
            leg = cached!;
            return cached != null;
        }
        previous = new(snapshot);
        prior = key;
        cached = null;
        if (!Quote(snapshot, key, out var reserve) ||
            reserve + fare > 999_999_999) return false;
        leg = cached = new(warp, npc, (ushort)zone, source, arrival, (uint)fare, reserve);
        return true;
    }

    private static bool Valid(Vector3 p) => p.LengthSquared() is > 0 and < 100_000_000;

    private static bool Quote(object snapshot, Step key, out uint reserve)
    {
        reserve = 0;
        var (number, count, zone, warp, npc, source, arrival, fare) = key;
        if (Get(snapshot, "Entries") is not Array { Rank: 1, Length: >= 2 and <= 250 } entries ||
            Get(snapshot, "Status") is not string status ||
            !status.StartsWith($"Using warp to T{zone} (", StringComparison.Ordinal)) return false;
        var area = status["Using warp to ".Length..];
        var commandFound = false;
        for (var i = entries.Length - 1; i >= 0; --i)
        {
            if (entries.GetValue(i) is not { } entry || Get(entry, "Summary") is not string summary) return false;
            if (!commandFound && summary == status)
            {
                if (Get(entry, "Detail") as string !=
                    $"Leg {number}/{count}, from {area}, position {arrival}, fallback {source}, IDs {warp}/{npc}/0, flags 0x0") return false;
                commandFound = true;
            }
            if (!summary.StartsWith("Planned route (", StringComparison.Ordinal)) continue;
            if (!commandFound || summary != $"Planned route ({count} legs)" ||
                Get(entry, "Detail") is not string plan || plan.Length > 512_000) return false;
            var lines = plan.ReplaceLineEndings("\n").Split('\n');
            if (lines.Length != count + 3 || !lines[0].Contains(", warps True,", StringComparison.Ordinal)) return false;
            var quoted = lines[number + 2];
            if (!quoted.StartsWith(FormattableString.Invariant(
                    $"{number}. Warp {area} {source} to {area} {arrival}, cost "), StringComparison.Ordinal) ||
                !quoted.EndsWith($", fare {fare} gil, metadata {warp}:{npc}:npc", StringComparison.Ordinal)) return false;
            const string marker = ", minimum gil reserve ";
            var pos = lines[1].IndexOf(marker, StringComparison.Ordinal);
            if (pos < 0) return false;
            var price = lines[1].AsSpan(pos + marker.Length);
            var end = price.IndexOf(',');
            return end > 0 && uint.TryParse(price[..end], NumberStyles.None, CultureInfo.InvariantCulture, out reserve);
        }
        return false;
    }
}
