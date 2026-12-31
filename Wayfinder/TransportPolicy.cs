using System.Numerics;

namespace Wayfinder;

// An edge is usable only in the quoted direction. A transport ID identifies
// the actual Warp / ChocoboTaxi row, not an index in a changing game menu.
internal sealed record TicketRoute(ushort From, ushort To, Vector3 Source, Vector3 Arrival,
    uint Actor, uint Id, string Name, string Destination, string Question, uint Cost,
    uint Quest = 0, uint Stand = 0, uint EndStand = 0, int Minutes = 0)
{
    internal bool Taxi => Stand != 0;
    internal bool Allowed(TravelFares fares, uint? available) =>
        !fares.Unsettled && (Cost == 0
            ? fares.AllowFreeWarps || fares.Tickets
            : fares.Tickets && Cost <= available);

    internal static string Clean(string source) => new(source.Where(c => !char.IsWhiteSpace(c)).ToArray());
    internal bool MatchesQuestion(string text)
    {
        var label = Clean(text);
        if (!Taxi) return Question.Length != 0 && label == Question;
        return Minutes > 0 && label == $"确定要前往此目的地吗？目的地：{Destination}运费：{Cost}金币所需时间：约{Minutes}分";
    }

    internal static string? DestinationName(string question, uint cost)
    {
        var prefix = new[] { "要前往", "要乘船前往", "要进入", "要离开", "要返回", "要走出" }
            .FirstOrDefault(p => question.StartsWith(p, StringComparison.Ordinal));
        var suffix = cost != 0 ? $"吗？交通费为{cost}金币。" :
            question.EndsWith("不收取任何交通费用。", StringComparison.Ordinal) ? "吗？不收取任何交通费用。" : "吗？";
        if (prefix == null || !question.EndsWith(suffix, StringComparison.Ordinal) ||
            question.Length <= prefix.Length + suffix.Length) return null;
        var place = question[prefix.Length..^suffix.Length];
        return place.Length <= 32 && place.IndexOfAny(['？', '。', '，', '！', '：']) < 0 ? place : null;
    }

    internal int Select(string[] items, bool destination)
    {
        int index = -1;
        for (var i = 0; i < items.Length; ++i)
        {
            var name = Clean(items[i]);
            var match = destination
                ? name == Destination || !Taxi && Name.Length > 0 && Clean(Name) == name ||
                    name == "前往" + Destination || Taxi &&
                    (name == $"{Destination}（{Cost}金币）" || name == $"{Destination}({Cost}金币)" ||
                     name == $"{Destination}{Cost}金币" || name == $"{Destination}{Cost}金币约{Minutes}分" ||
                     name == $"{Destination}{Cost}金币/约{Minutes}分")
                : Taxi && name is "使用陆行鸟运输" or "使用大隼房" or "使用羊驼运输" or "使用阿马罗运输";
            if (!match) continue;
            if (index != -1) return -1;
            index = i;
        }
        return index;
    }
}

internal static class TransportPolicy
{
    internal sealed record Step(ushort From, ushort To, Vector3 Point, Vector3 Exit, uint Cost, int Seconds,
        TicketRoute? Ticket = null, uint Gate = 0);

    internal sealed record Route(Step First, uint Price, float Seconds, int Hops)
    {
        internal Step? Last { get; init; }
        internal bool UsesTicket { get; init; }
    }

    // Walking the final distance matters even when the two stops are in the
    // same territory (e.g. an island). Only execute the first leg, then use
    // the player's real landing position to price the next one.
    internal static Route? Plan(IEnumerable<Step> edges, ushort from, Vector3 start, ushort to,
        Vector3 target, FareMode mode, bool failedWalk = false)
    {
        if (from == 0 || to == 0 || !Enum.IsDefined(mode)) return null;
        var next = edges.Where(e => e.From != 0 && e.To != 0 && (e.Cost == 0 || mode != FareMode.FreeOnly) &&
            float.IsFinite(e.Point.LengthSquared() + e.Exit.LengthSquared())).ToLookup(e => e.From);
        var queue = new PriorityQueue<Route, (double, double, int)>();
        var seen = new HashSet<Step>();
        void Add(Step edge, Vector3 here, uint price, float time, int hops, Route? previous)
        {
            var cost = (ulong)price + edge.Cost;
            if (cost > uint.MaxValue || hops > 12 || seen.Contains(edge)) return;
            var duration = time + Math.Max(1, edge.Seconds) + Vector3.Distance(here, edge.Point) / 6f;
            if (edge.To == to) duration += Vector3.Distance(edge.Exit, target) / 6f;
            if (!float.IsFinite(duration)) return;
            var priority = mode == FareMode.Cheapest ? ((double)cost, (double)duration, hops) :
                ((double)duration, (double)cost, hops);
            queue.Enqueue(new(previous?.First ?? edge, (uint)cost, duration, hops)
                { Last = edge, UsesTicket = previous?.UsesTicket == true || edge.Ticket != null }, priority);
        }
        foreach (var edge in next[from])
        {
            if (from == to && (edge.To != to || edge.Ticket == null ||
                Vector3.Distance(edge.Exit, target) + 12 >= Vector3.Distance(start, target))) continue;
            Add(edge, start, 0, 0, 1, null);
        }
        while (queue.TryDequeue(out var route, out _) && route.Last is { } at)
        {
            if (!seen.Add(at)) continue;
            if (at.To == to)
            {
                if (from == to && !failedWalk &&
                    (mode == FareMode.Cheapest && route.Price > 0 ||
                     route.Seconds + 8 >= Vector3.Distance(start, target) / 6f)) return null;
                return route;
            }
            foreach (var edge in next[at.To])
                if (edge.To != from && edge.From != edge.To)
                    Add(edge, at.Exit, route.Price, route.Seconds, route.Hops + 1, route);
        }
        return null;
    }
}
