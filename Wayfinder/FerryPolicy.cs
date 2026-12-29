using System.Globalization;
using System.Numerics;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// Recognize a failed, uncompleted same-map boarding step. Never infer a ferry
// just from a nearby boat or a generic "Yes" dialog.
internal sealed record FerryLeg(uint Warp, uint Npc, ushort Territory, Vector3 Source, Vector3 Arrival, uint Gil, uint Reserve,
    ushort ToTerritory = 0)
{
    internal ushort DestinationZone => ToTerritory == 0 ? Territory : ToTerritory;
    internal bool Reached(uint zone, Vector3 point) => zone == DestinationZone && AtDestination(point);
    internal bool Affordable(uint balance) => Gil == 0 || (ulong)balance >= (ulong)Gil + Reserve;

    internal bool AtDestination(Vector3 point) =>
        Vector3.DistanceSquared(point, Arrival) <= 36 && (DestinationZone != Territory || Vector3.DistanceSquared(point, Source) > 100);

    internal bool AtSource(Vector3 point) =>
        Vector3.DistanceSquared(point, Source) <= 64 && (DestinationZone != Territory || Vector3.DistanceSquared(point, Arrival) > 100);
}

internal sealed record FerryDock(uint Player, ulong Npc, Vector3 Point, uint Balance, FerryTicket Ticket);

// Observe one continuous, stationary wait at a verified departure point.
// A transient dialog, a transfer or a price change invalidates the entire
// attempt, including the failure-report fallback for this crossing.
internal sealed class FerryWatch
{
    internal const int Delay = 7500;
    internal FerryLeg? Leg { get; private set; }
    internal FerryDock? Dock { get; private set; }
    internal bool Vetoed { get; private set; }
    internal bool Pending { get; private set; }
    private long since, last;
    private ushort windowArea;
    private Vector3 anchor;
    private bool riding, consumed;

    internal void Reset()
    {
        Leg = null;
        Dock = null;
        Vetoed = Pending = consumed = false;
        since = last = 0;
        windowArea = 0;
    }

    // Only an unrelated dialog seen BEFORE a boarding observation can
    // expire, and only on a confirmed change to a different territory.
    internal void Window(ushort area, bool active)
    {
        if (active || Leg != null || area == 0) { Reject(); return; }
        if (Vetoed && windowArea == 0) return;
        Vetoed = true;
        windowArea = area;
    }

    internal void EnterArea(ushort area)
    {
        if (area != 0 && windowArea != 0 && windowArea != area && Leg == null) Reset();
    }

    internal void Reject()
    {
        windowArea = 0;
        Vetoed = true;
    }

    internal bool Start(FerryLeg leg, FerryDock dock, Vector3 point, bool mounted, long now)
    {
        if (Vetoed || Leg != null || !leg.AtSource(point) || !leg.Affordable(dock.Balance) ||
            dock.Player == 0 || dock.Npc is 0 or 0xE0000000 or ulong.MaxValue ||
            dock.Ticket.Gil != leg.Gil || !(Vector3.DistanceSquared(dock.Point, leg.Source) <= 9) ||
            !(Vector3.DistanceSquared(point, dock.Point) <= 81)) return false;
        Leg = leg;
        Dock = dock;
        anchor = point;
        riding = mounted;
        since = last = now;
        return true;
    }

    internal bool Ready(FerryLeg current, uint balance, Vector3 point, bool mounted, long now)
    {
        if (Vetoed || Pending || consumed || Leg == null || Dock == null) return false;
        if (current != Leg || balance != Dock.Balance || !Leg.AtSource(point) || now - last is < 0 or > 1000)
        {
            Reject();
            return false;
        }
        last = now;
        if (mounted != riding || Vector3.DistanceSquared(point, anchor) > .25f)
        {
            since = now;
            anchor = point;
            riding = mounted;
        }
        return now - since >= Delay;
    }

    internal bool RequestStop(FerryDock current)
    {
        if (Vetoed || Pending || consumed || Leg == null || Dock != current || last - since < Delay) return false;
        Pending = true;
        return true;
    }

    internal bool Accept(FerryDock current)
    {
        if (Vetoed || !Pending || Dock != current) return false;
        Pending = false;
        consumed = true;
        return true;
    }
}

internal sealed record FerryTicket(string Destination, string Prompt, uint Gil)
{
    internal bool Exact(string? prompt) =>
        prompt != null && string.Equals(Prompt, Clean(prompt), StringComparison.Ordinal);

    internal static string Clean(string value) => new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());

    internal static FerryTicket? Resolve(FerryLeg leg, ENpcResident npc, ENpcBase owner,
        Warp warp, bool paidAllowed)
    {
        if (npc.RowId != leg.Npc || owner.RowId != leg.Npc || warp.RowId != leg.Warp ||
            warp.TerritoryType.RowId != leg.DestinationZone || warp.WarpLogic.RowId != 1 ||
            warp.PopRange.RowId == 0 || warp.WarpCondition.ValueNullable is not { } price) return null;
        var name = npc.Singular.ToString();
        if (!name.Contains("船头") && !name.Contains("船员") && !name.Contains("船长")) return null;
        var owns = false;
        foreach (var eventId in owner.ENpcData)
            if (eventId.RowId == leg.Warp) owns = true;
        if (!owns || price.Gil != leg.Gil || !paidAllowed && price.Gil != 0) return null;

        var question = Clean(warp.Question.ToString());
        var prefix = question.StartsWith("要乘船前往", StringComparison.Ordinal) ? "要乘船前往" : "要前往";
        var suffix = price.Gil == 0 ? "吗？" : $"吗？交通费为{price.Gil}金币。";
        if (!question.StartsWith(prefix, StringComparison.Ordinal) || !question.EndsWith(suffix, StringComparison.Ordinal)
            || question.Length <= prefix.Length + suffix.Length) return null;
        return new(question[prefix.Length..^suffix.Length], question, price.Gil);
    }
}

internal enum TicketSource { Missing, Conflict, Native, Route, Interaction }

internal static class FerryPolicy
{
    // Only called after checking the active itinerary, original actor, exact
    // Chinese Warp question, balance and fare. Never infer a ticket by price.
    internal static TicketSource Source(uint warp, uint first, uint second, bool foreignScene, bool linked,
        nint current, nint handedOff, nint openedAfterInteraction, long elapsed)
    {
        static bool Other(uint id, uint expected) => id is >= 0x20000 and <= 0x2FFFF && id != expected;
        if (Other(first, warp) || Other(second, warp) || foreignScene) return TicketSource.Conflict;
        if (current == 0 || handedOff != 0 && current != handedOff ||
            openedAfterInteraction != 0 && current != openedAfterInteraction) return TicketSource.Conflict;
        if (linked) return TicketSource.Native;
        if (elapsed is < 0 or > 6000) return TicketSource.Missing;
        if (handedOff == current) return TicketSource.Route;
        return openedAfterInteraction == current ? TicketSource.Interaction : TicketSource.Missing;
    }

    // Latch before calling the native UI, which can synchronously close
    // the addon or trigger another plugin's callback.
    internal static bool TryConsume(ref long confirmed, long asked, long now, bool daily, bool enabled)
    {
        if (confirmed != 0 || !enabled || asked <= 0 || now - asked < (daily ? 1300 : 700)) return false;
        confirmed = now;
        return true;
    }

    internal static bool CanAdopt(nint window, ushort shownArea, ushort currentArea, long shown, long input, long now) =>
        window != 0 && shownArea != 0 && shownArea == currentArea && shown > 0 && now - shown is >= 0 and <= 3500 &&
        (input == 0 || input < shown - 1200);

    internal static bool SameRoute(string report, ushort destination, Vector3 target)
    {
        if (destination == 0 || string.IsNullOrEmpty(report) || report.Length > 512_000) return false;
        var header = report.ReplaceLineEndings("\n").Split('\n', 7);
        if (header.Length != 7 || !header[5].StartsWith($"To: T{destination} (", StringComparison.Ordinal)) return false;
        var start = header[5].IndexOf('<');
        var end = header[5].IndexOf(">, radius ", StringComparison.Ordinal);
        return start > 0 && end > start && TryPoint(header[5][start..(end + 1)], out var arrival) &&
            Vector3.DistanceSquared(target, arrival) <= .01f;
    }

    internal static FerryLeg? Parse(string? report, string? message, ushort territory, DateTimeOffset current,
        bool prompt = false, bool observeOnly = false)
    {
        if (territory == 0 || string.IsNullOrEmpty(message) || string.IsNullOrEmpty(report) || report.Length > 512_000 ||
            !message.StartsWith("Step ", StringComparison.Ordinal) ||
            !message.EndsWith(prompt ? " showed an unexpected confirmation prompt." :
                "): The step did not complete.", StringComparison.Ordinal)) return null;
        var lines = report.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < 10 || lines[2] != "Request: PathToArea" || lines[3] != "Caller: Wayfinder" ||
            lines[6] != "Status: Route failed" || !lines[1].StartsWith("Started ", StringComparison.Ordinal) ||
            !DateTimeOffset.TryParseExact(lines[1][8..], "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var stamp) || (current - stamp).TotalSeconds is < -1 or > 605) return null;
        var failed = Array.FindLastIndex(lines, x => x == message);
        if (failed > 1 && lines[failed - 1].EndsWith("] Route failed", StringComparison.Ordinal)) failed -= 2;
        if (failed < 9) return null;
        var index = Array.FindLastIndex(lines, failed - 1, x =>
            x.StartsWith("Leg ", StringComparison.Ordinal) && x.Contains(", IDs ", StringComparison.Ordinal));
        if (index < 8) return null;
        var parts = lines[index].Split([", from ", ", position ", ", fallback ", ", IDs ", ", flags "],
            StringSplitOptions.None);
        if (parts.Length != 6 || !parts[1].StartsWith($"T{territory} (", StringComparison.Ordinal) ||
            parts[5] != "0x0") return null;
        const string to = "] Using warp to ";
        var split = lines[index - 1].IndexOf(to, StringComparison.Ordinal);
        if (split < 1) return null;
        var destinationArea = lines[index - 1][(split + to.Length)..];
        var label = destinationArea.IndexOf(" (", StringComparison.Ordinal);
        if (label < 2 || destinationArea[0] != 'T' || !destinationArea.EndsWith(')') ||
            !ushort.TryParse(destinationArea.AsSpan(1, label - 1), NumberStyles.None, CultureInfo.InvariantCulture,
                out var arrivalArea) || arrivalArea == 0 || (!prompt || arrivalArea == territory) && destinationArea != parts[1])
            return null;
        var number = parts[0][4..];
        var pair = number.Split('/');
        if (pair.Length != 2 || !uint.TryParse(pair[0], out var step) || !uint.TryParse(pair[1], out var total) ||
            step == 0 || step > total || !lines[failed - 1].EndsWith($"] Leg {step} interrupted", StringComparison.Ordinal)) return null;

        var ids = parts[4].Split('/');
        if (ids.Length != 3 || !uint.TryParse(ids[0], out var warp) || warp is < 131072 or > 196607 ||
            !uint.TryParse(ids[1], out var npc) || npc is < 1000000 or >= 2000000 || ids[2] != "0" ||
            !TryPoint(parts[2], out var destination)) return null;
        var cause = prompt ? $"Warp {warp} showed an unexpected confirmation prompt." : "The step did not complete.";
        if (message != $"Step {number} (Using warp, {parts[1]} -> {destinationArea}): {cause}") return null;
        var plan = Array.FindLastIndex(lines, index, x => x.Contains("] Planned route (", StringComparison.Ordinal));
        if (plan < 7 || plan + 3 >= index || !lines[plan + 1].Contains(", warps True,", StringComparison.Ordinal)) return null;
        const string reserveKey = ", minimum gil reserve ";
        var start = lines[plan + 2].IndexOf(reserveKey, StringComparison.Ordinal);
        if (start < 0 || !uint.TryParse(lines[plan + 2][(start + reserveKey.Length)..].Split(',')[0], out var reserve))
            return null;
        // Cross-zone commands may omit fallback. Recover the departure from
        // the quoted step, never from a similarly named NPC or another plan.
        var prefix = $"{step}. Warp {parts[1]} ";
        var warpLine = Array.FindLastIndex(lines, index, x => x.StartsWith(prefix, StringComparison.Ordinal));
        if (warpLine <= plan || prompt && !lines[plan].EndsWith($"] Planned route ({total} legs)", StringComparison.Ordinal)) return null;
        var line = lines[warpLine];
        var end = line.IndexOf($" to {destinationArea} {parts[2]}, cost ", StringComparison.Ordinal);
        if (end <= prefix.Length || !TryPoint(line[prefix.Length..end], out var source) ||
            (parts[3] != "" || arrivalArea == territory) && parts[3] != line[prefix.Length..end] ||
            arrivalArea == territory && Vector3.DistanceSquared(destination, source) < 400) return null;
        var fare = line.Split([", fare ", " gil, metadata "], StringSplitOptions.None);
        if (fare.Length != 3 || !uint.TryParse(fare[1], out var gil) || fare[2] != $"{warp}:{npc}:npc") return null;

        var stop = lines[failed - 1];
        var secondsPos = stop.IndexOf("s]", StringComparison.Ordinal);
        if (secondsPos < 2 || !double.TryParse(stop[1..secondsPos], NumberStyles.Float,
            CultureInfo.InvariantCulture, out var elapsed) || elapsed is not (>= 0 and <= 605) ||
            !prompt && elapsed < 9 || ((current - stamp).TotalSeconds - elapsed) < -1 ||
            (current - stamp).TotalSeconds - elapsed > (prompt && !observeOnly ? 3 : 12)) return null;
        return new(warp, npc, territory, source, destination, gil, reserve, arrivalArea == territory ? (ushort)0 : arrivalArea);
    }

    // Only continue to another paid boat if it was a later, distinct quote
    // in this same plan. Routing to the next pier itself must be free.
    internal static FerryLeg[] Connections(string report, FerryLeg first)
    {
        if (report.Length > 512_000) return [];
        var lines = report.ReplaceLineEndings("\n").Split('\n');
        var plan = Array.FindLastIndex(lines, x => x.Contains("] Planned route (", StringComparison.Ordinal));
        if (plan < 7) return [];
        var index = Array.FindIndex(lines, plan, x => x.EndsWith(
            $", fare {first.Gil} gil, metadata {first.Warp}:{first.Npc}:npc", StringComparison.Ordinal));
        if (index < plan + 4 || !lines[index].StartsWith($"{index - plan - 3}. Warp ", StringComparison.Ordinal)) return [];
        HashSet<uint> seen = [first.Warp];
        List<FerryLeg> rest = [];
        for (var i = index + 1; i < lines.Length && lines[i].StartsWith($"{i - plan - 3}. ", StringComparison.Ordinal); ++i)
        {
            var parts = lines[i].Split([", fare ", " gil, metadata "], StringSplitOptions.None);
            if (parts.Length != 3 || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var gil))
                return [];
            if (gil == 0) continue;
            var match = System.Text.RegularExpressions.Regex.Match(parts[0],
                @"^\d+\. Warp T(\d+) \([^()]+\) (<[^<>]+>) to T(\d+) \([^()]+\) (<[^<>]+>), cost [0-9.]+$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(75));
            var ids = parts[2].Split(':');
            if (!match.Success || !ushort.TryParse(match.Groups[1].Value, out var from) || from == 0 ||
                !ushort.TryParse(match.Groups[3].Value, out var to) || to == 0 ||
                !TryPoint(match.Groups[2].Value, out var source) || !TryPoint(match.Groups[4].Value, out var arrival) ||
                ids.Length != 3 || ids[2] != "npc" || !uint.TryParse(ids[0], out var warp) ||
                warp is < 131072 or > 196607 || !seen.Add(warp) || !uint.TryParse(ids[1], out var npc) ||
                npc is < 1000000 or >= 2000000 || (ulong)first.Reserve + gil > 999_999_999 ||
                from == to && Vector3.DistanceSquared(source, arrival) < 400 || rest.Count >= 4) return [];
            rest.Add(new(warp, npc, from, source, arrival, gil, first.Reserve, to));
        }
        return rest.ToArray();
    }

    private static bool TryPoint(string text, out Vector3 value)
    {
        value = default;
        if (text.Length is < 7 or > 150 || text[0] != '<' || text[^1] != '>') return false;
        var fields = text[1..^1].Split(',', StringSplitOptions.TrimEntries);
        if (fields.Length != 3 ||
            !float.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !float.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) return false;
        value = new(x, y, z);
        return float.IsFinite(value.LengthSquared()) && value != Vector3.Zero && value.LengthSquared() < 10000 * 10000;
    }
}

