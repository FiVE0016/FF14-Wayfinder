using System.Numerics;
using System.Buffers.Binary;
using Lumina.Excel.Sheets;
using Lumina.Data.Parsing.Layer;

namespace Wayfinder;

// Only walk-through zone lines between normal field and city territories.
// Do not infer a connection from a map icon: a ferry, a duty entrance and
// a locked NPC menu can all look like exits on a map.
internal sealed class FieldGates
{
    internal readonly record struct Exit(ushort From, ushort To, uint Id, uint Arrival, uint Return,
        Vector3 Approach, Vector3 Point);

    private readonly Queue<(ushort Area, string File)> pending = new();
    private readonly Dictionary<ushort, Exit[]> gates = [];
    private readonly Dictionary<(ushort, uint), long> failed = [];

    internal FieldGates(IEnumerable<TerritoryType> areas)
    {
        foreach (var area in areas)
        {
            if (area.RowId is 0 or > ushort.MaxValue || !area.IsInUse || area.IsPvpZone ||
                area.ContentFinderCondition.RowId != 0 || area.TerritoryIntendedUse.RowId > 1 ||
                area.Map.RowId == 0 || area.ExclusiveType != 0) continue;
            var bg = area.Bg.ToString();
            var split = bg.LastIndexOf('/');
            if (split > 0) pending.Enqueue(((ushort)area.RowId, "bg/" + bg[..(split + 1)] + "planmap.lgb"));
        }
    }

    // Incremental, on the framework thread. Retain only geometry, never
    // Lumina file contents or a live character's position/attunements.
    internal bool Load(Func<string, byte[]?> read, int budget = 6)
    {
        while (budget-- > 0 && pending.TryDequeue(out var entry))
        {
            try { gates[entry.Area] = Parse(entry.Area, read(entry.File)); }
            catch (Exception) { gates[entry.Area] = []; }
        }
        return pending.Count == 0;
    }

    // Read only the two fixed-size records we use. Some regional layouts
    // have a different chunk header. Reject these BEFORE reading a count.
    internal static bool ValidLayout(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 36 or > 8388608 || !bytes[..4].SequenceEqual("LGB1"u8) ||
            !bytes[12..16].SequenceEqual("LGP1"u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != bytes.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]) != 16) return false;
        var layers = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
        return layers is > 0 and <= 4096 && 36 + 4 * layers <= bytes.Length;
    }

    internal static Exit[] Parse(ushort area, byte[]? bytes)
    {
        if (area == 0 || bytes == null || !ValidLayout(bytes)) return [];
        int I(int offset) => BitConverter.ToInt32(bytes, offset);
        float F(int offset) => BitConverter.ToSingle(bytes, offset);
        Vector3 At(int p) => new(F(p), F(p + 4), F(p + 8));
        var count = I(32);
        Dictionary<uint, Vector3> returns = [];
        List<(uint Id, ushort To, uint Arrival, uint Return, Vector3 Center, float Height)> exits = [];
        var budget = 65536;
        for (var i = 0; i < count; ++i)
        {
            var layer = 36 + I(36 + i * 4);
            if (layer < 36 || layer > bytes.Length - 32) return [];
            var table = layer + I(layer + 8);
            var n = I(layer + 12);
            if (n < 0 || n > budget || table < layer || table > bytes.Length - 4 * n) return [];
            budget -= n;
            if (I(layer + 24) != 0 || bytes[layer + 28] != 0 || bytes[layer + 29] != 0) continue;
            for (var j = 0; j < n; ++j)
            {
                var p = table + I(table + j * 4);
                if (p < table || p > bytes.Length - 48) return [];
                var kind = (LayerEntryType)I(p);
                if (kind is not (LayerEntryType.PopRange or LayerEntryType.ExitRange)) continue;
                var id = (uint)I(p + 4);
                var center = At(p + 12);
                if (id == 0 || !Expedition.Valid(center)) continue;
                if (kind == LayerEntryType.PopRange) { returns[id] = center; continue; }
                if (p > bytes.Length - 88 || bytes[p + 54] != 1 || I(p + 60) != 1) continue;
                var to = BitConverter.ToUInt16(bytes, p + 66);
                if (to == 0 || to == area || I(p + 72) == 0 || I(p + 76) == 0) continue;
                exits.Add((id, to, (uint)I(p + 72), (uint)I(p + 76), center, Math.Abs(F(p + 40))));
            }
        }
        List<Exit> result = [];
        foreach (var e in exits)
        {
            if (!returns.TryGetValue(e.Return, out var approach) ||
                Vector3.DistanceSquared(approach, e.Center) > 200 * 200 ||
                !float.IsFinite(e.Height) || MathF.Abs(e.Center.Y - approach.Y) > e.Height + 8) continue;
            // The exit region's centre can be dozens of metres above the road.
            // Its paired return spawn gives the road elevation, not the map marker.
            result.Add(new(area, e.To, e.Id, e.Arrival, e.Return, approach, e.Center with { Y = approach.Y }));
        }
        return [.. result];
    }

    internal IEnumerable<(ushort From, ushort To, uint Id, Vector3 Approach, Vector3 Landing, Exit Gate)> Available(long now)
    {
        foreach (var exits in gates.Values)
        foreach (var g in exits)
        {
            if (failed.GetValueOrDefault((g.From, g.Id)) > now || !gates.TryGetValue(g.To, out var reverse)) continue;
            foreach (var back in reverse)
            {
                if (back.To != g.From || back.Arrival != g.Return || back.Return != g.Arrival) continue;
                yield return (g.From, g.To, g.Id, g.Approach, back.Approach, g);
                break;
            }
        }
    }

    internal void Failed(Exit exit, long now) => failed[(exit.From, exit.Id)] = now + 120_000;

    // Reverse BFS keeps the count strictly decreasing after each area change.
    // Only use entrances with a matching return spawn in the destination.
    internal Dictionary<ushort, int> Distances(ushort target, long now)
    {
        Dictionary<ushort, int> steps = new() { [target] = 0 };
        Queue<ushort> queue = new();
        queue.Enqueue(target);
        while (queue.TryDequeue(out var next))
        {
            if (steps[next] >= 12 || !gates.TryGetValue(next, out var candidates)) continue;
            foreach (var back in candidates)
            {
                if (steps.ContainsKey(back.To) || !gates.TryGetValue(back.To, out var entrances)) continue;
                foreach (var gate in entrances)
                {
                    if (gate.To != next || gate.Arrival != back.Return || back.Arrival != gate.Return ||
                        failed.GetValueOrDefault((gate.From, gate.Id)) > now) continue;
                    steps[back.To] = steps[next] + 1;
                    queue.Enqueue(back.To);
                    break;
                }
            }
        }
        return steps;
    }

    internal Exit? Next(ushort area, Vector3 position, Dictionary<ushort, int> steps, long now,
        (int Status, uint Next, uint Gate, Vector3 Approach, Vector3 Point) hint = default)
    {
        if (!gates.TryGetValue(area, out var candidates) || !steps.TryGetValue(area, out var n) ||
            n == 0 || !Expedition.Valid(position)) return null;
        Exit? result = null;
        var best = float.MaxValue;
        foreach (var gate in candidates)
        {
            if (!steps.TryGetValue(gate.To, out var remaining) || remaining >= n ||
                failed.GetValueOrDefault((area, gate.Id)) > now || !gates.TryGetValue(gate.To, out var reverse) ||
                !reverse.Any(r => r.To == area && r.Return == gate.Arrival && r.Arrival == gate.Return)) continue;
            // Use SPARROW's first hop only after verifying the reciprocal
            // gate, decreasing distance, failure blacklist and both anchors.
            if (hint.Status == 1 && hint.Next == gate.To && hint.Gate == gate.Id &&
                Vector3.DistanceSquared(hint.Approach, gate.Approach) <= .01f &&
                Vector3.DistanceSquared(hint.Point, gate.Point) <= .01f) return gate;
            var score = Vector3.DistanceSquared(position, gate.Approach);
            if (score >= best) continue;
            result = gate;
            best = score;
        }
        return result;
    }

    internal static AetheryteQuote? Via(IEnumerable<AetheryteQuote> quotes, Dictionary<ushort, int> steps,
        ushort origin, FareMode mode, bool party, bool teleport)
    {
        if (!teleport || party || !Enum.IsDefined(mode) || steps.ContainsKey(origin)) return null;
        var eligible = quotes.Where(q => q.Origin == origin && q.Territory != origin &&
            steps.TryGetValue(q.Territory, out var n) && n > 0 && (mode != FareMode.FreeOnly || q.Cost == 0));
        return (mode == FareMode.Cheapest
            ? eligible.OrderBy(q => q.Cost).ThenBy(q => steps[q.Territory])
            : eligible.OrderBy(q => steps[q.Territory]).ThenBy(q => q.Cost)).ThenBy(q => q.Id).FirstOrDefault();
    }
}
