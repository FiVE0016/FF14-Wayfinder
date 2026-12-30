using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Shard = Wayfinder.AetheryteTravel.Shard;

namespace Wayfinder;

// Map coordinates rank routes. Only the current town menu can supply an index.
internal readonly record struct AetheryteHop(uint From, uint To, ushort Area)
{
    internal static AetheryteHop? Best(ReadOnlySpan<Shard> sources, ReadOnlySpan<Shard> destinations,
        ushort here, ushort area, Vector3 player, Vector3 target)
    {
        if (here == 0 || area == 0 || !float.IsFinite(player.LengthSquared()) ||
            !float.IsFinite(target.LengthSquared())) return null;
        var a = new Vector2(player.X, player.Z);
        var b = new Vector2(target.X, target.Z);
        var cost = here == area ? Vector2.Distance(a, b) : float.PositiveInfinity;
        AetheryteHop? best = null;
        foreach (var source in sources)
        foreach (var dest in destinations)
        {
            if (source.Group == 0 || source.Id == 0 || dest.Id == 0 ||
                source.Group != dest.Group || source.Id == dest.Id) continue;
            var via = Vector2.Distance(a, source.Point) + 18 + Vector2.Distance(dest.Point, b);
            if (!float.IsFinite(via) || via >= cost) continue;
            cost = via;
            best = new(source.Id, dest.Id, area);
        }
        return best;
    }

    internal int Index(ReadOnlySpan<AgentTelepotTownData.AetheryteEntry> entries)
    {
        var result = -1;
        var current = false;
        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var node = ref entries[i];
            if (node.IsCurrent)
            {
                if (current || node.AetheryteId != From) return -1;
                current = true;
            }
            if (node.AetheryteId != To) continue;
            if (result != -1 || node.IsCurrent || node.IsUnusable || node.IsLocked ||
                node.TerritoryTypeId != Area || i > byte.MaxValue) return -1;
            result = i;
        }
        return current ? result : -1;
    }
}
