using System.Numerics;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// Read only field layouts and the client's transport sheets. No provider or
// character data is retained. Restrict work per frame while the index warms up.
internal sealed class TransportCatalog
{
    private readonly Queue<(ushort Zone, string Path)> files = [];
    private readonly Dictionary<(ushort, uint), Vector3> landings = [];
    private readonly HashSet<(ushort, uint, Vector3)> sources = [];
    private readonly List<(uint Actor, ushort Zone, Vector3 Point, ChocoboTaxiStand Stand)> stops = [];
    private readonly List<(uint Actor, ushort Zone, Vector3 Point, Warp Warp)> portals = [];
    private readonly ExcelSheet<ENpcBase> actors;
    private readonly ExcelSheet<ChocoboTaxiStand> stands;
    private readonly ExcelSheet<Warp> warps;
    internal readonly List<TicketRoute> Routes = [];
    internal bool Ready { get; private set; }

    internal TransportCatalog(IEnumerable<TerritoryType> fields, ExcelSheet<ENpcBase> actors,
        ExcelSheet<ChocoboTaxiStand> stands, ExcelSheet<Warp> warps)
    {
        this.actors = actors;
        this.stands = stands;
        this.warps = warps;
        foreach (var area in fields)
        {
            if (area.RowId is 0 or > ushort.MaxValue || !area.IsInUse || area.IsPvpZone ||
                area.ContentFinderCondition.RowId != 0 || area.Map.RowId == 0 || area.ExclusiveType != 0 ||
                area.TerritoryIntendedUse.RowId > 1) continue;
            var bg = area.Bg.ToString();
            var end = bg.LastIndexOf('/');
            if (end <= 0) continue;
            foreach (var file in new[] { "planevent", "planner", "planmap" })
                files.Enqueue(((ushort)area.RowId, "bg/" + bg[..(end + 1)] + file + ".lgb"));
        }
    }

    internal bool Load(Func<string, byte[]?> read, int budget = 5)
    {
        if (Ready) return true;
        while (budget-- > 0 && files.TryDequeue(out var file))
        {
            try { Parse(file.Zone, read(file.Path)); }
            catch (Exception) { /* Missing regional layout. Never guess the missing stop. */ }
        }
        if (files.Count > 0) return false;
        Build();
        landings.Clear();
        sources.Clear();
        stops.Clear();
        portals.Clear();
        return Ready = true;
    }

    private void Parse(ushort zone, byte[]? bytes)
    {
        if (bytes == null || !FieldGates.ValidLayout(bytes)) return;
        int Int(int i) => BitConverter.ToInt32(bytes, i);
        float Num(int i) => BitConverter.ToSingle(bytes, i);
        int count = Int(32), left = 65536;
        for (int i = 0; i < count; i++)
        {
            int layer = 36 + Int(36 + i * 4);
            if (layer < 36 || layer > bytes.Length - 32) return;
            int table = layer + Int(layer + 8), n = Int(layer + 12);
            if (n < 0 || n > left || table < layer || table > bytes.Length - n * 4) return;
            left -= n;
            for (int j = 0; j < n; j++)
            {
                int p = table + Int(table + j * 4);
                if (p < table || p > bytes.Length - 48) return;
                var kind = (LayerEntryType)Int(p);
                if (kind is not (LayerEntryType.PopRange or LayerEntryType.EventNPC)) continue;
                var point = new Vector3(Num(p + 12), Num(p + 16), Num(p + 20));
                if (!Expedition.Valid(point) || point == default) continue;
                if (kind == LayerEntryType.PopRange)
                {
                    landings.TryAdd((zone, (uint)Int(p + 4)), point);
                    continue;
                }
                if (p > bytes.Length - 52) return;
                var id = (uint)Int(p + 48);
                if (!sources.Add((zone, id, point)) || actors.GetRowOrDefault(id) is not { } actor) continue;
                foreach (var key in actor.ENpcData)
                {
                    if (key.RowId is >= 0x120000 and < 0x130000 && stands.GetRowOrDefault(key.RowId) is { } stop)
                        stops.Add((id, zone, point, stop));
                    if (key.RowId is >= 0x20000 and < 0x30000 && warps.GetRowOrDefault(key.RowId) is { } warp &&
                        warp.WarpLogic.RowId == 1 && warp.PopRange.RowId != 0)
                        portals.Add((id, zone, point, warp));
                }
            }
        }
    }

    private void Build()
    {
        foreach (var (actor, zone, point, w) in portals)
        {
            if (w.TerritoryType.RowId is 0 or > ushort.MaxValue ||
                w.WarpCondition.ValueNullable is not { } condition || condition.QuestReward != 0 ||
                !landings.TryGetValue(((ushort)w.TerritoryType.RowId, w.PopRange.RowId), out var arrival)) continue;
            var question = TicketRoute.Clean(w.Question.ToString());
            if (TicketRoute.DestinationName(question, condition.Gil) is not { } place) continue;
            Routes.Add(new(zone, (ushort)w.TerritoryType.RowId, point, arrival, actor, w.RowId, w.Name.ToString(),
                place, question, condition.Gil, condition.RequiredQuest1.RowId));
        }
        var byStand = stops.ToLookup(x => x.Stand.RowId);
        foreach (var (actor, zone, point, source) in stops)
        foreach (var key in source.TargetLocations)
        {
            if (key.RowId == 0 || key.ValueNullable is not { } trip || trip.TimeRequired == 0 ||
                trip.Location.RowId == source.RowId || trip.Location.ValueNullable is not { } dest) continue;
            var label = TicketRoute.Clean(dest.PlaceName.ToString());
            if (label.Length == 0) continue;
            foreach (var stop in byStand[dest.RowId])
                Routes.Add(new(zone, stop.Zone, point, stop.Point, actor, trip.RowId, "", label, "",
                    trip.Fare, Stand: source.RowId, EndStand: dest.RowId, Minutes: trip.TimeRequired));
        }
    }
}
