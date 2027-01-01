using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed partial class ProcurementVendor
{
    internal readonly record struct Offer(uint Item, uint Price, uint Shop, uint Npc, ushort Zone, Vector3 Position, string Name)
    {
        internal Access Path { get; init; }
        internal uint Quest1 { get; init; }
        internal uint Quest2 { get; init; }
    }

    internal readonly record struct Access(uint Entry, uint Via, string Menu, string Label, uint Unlock, uint ShopQuest);
    private readonly record struct Location(ushort Zone, Vector3 Point);
    private readonly record struct Stock(uint Item, uint Price, uint Quest1, uint Quest2);
    private readonly CancellationTokenSource lifetime = new();
    private Task<Dictionary<uint, Offer[]>>? catalog;
    private bool indexReported;

    // Only immutable game data is read off-thread. Character progress and every
    // native pointer remain on the framework thread.
    internal bool TryOffers(uint item, out Offer[] offers)
    {
        offers = [];
        if (item == 0 || disposed) return true;
        if (catalog == null)
        {
            var token = lifetime.Token;
            catalog = Task.Run(() => Index(data, token), token);
        }
        if (!catalog.IsCompleted) return false;
        if (!catalog.IsCompletedSuccessfully)
        {
            if (!indexReported && catalog.Exception is { } error)
                log.Warning(error.GetBaseException(), "[采购] 无法读取金币商店目录。");
            indexReported = true;
            return true;
        }
        if (catalog.Result.TryGetValue(item, out var listings))
            offers = listings.Where(Unlocked).ToArray();
        return true;
    }

    private static bool Unlocked(Offer offer)
    {
        static bool Done(uint id) => id == 0 || id is > 0x10000 and <= 0x1FFFF &&
            FFXIVClientStructs.FFXIV.Client.Game.QuestManager.IsQuestComplete((ushort)id);
        return Done(offer.Path.Unlock) && Done(offer.Path.ShopQuest) && Done(offer.Quest1) && Done(offer.Quest2);
    }

    private static Dictionary<uint, Offer[]> Index(IDataManager source, CancellationToken cancellation)
    {
        var shops = source.GetExcelSheet<GilShop>();
        var items = source.GetExcelSheet<Item>();
        var stock = new Dictionary<uint, List<Stock>>();
        foreach (var group in source.GetSubrowExcelSheet<GilShopItem>())
        {
            cancellation.ThrowIfCancellationRequested();
            if (shops.GetRowOrDefault(group.RowId) is not { FestivalId: 0 }) continue;
            foreach (var row in group)
            {
                // PriceMid alone is not evidence of an actual sale.
                if (row.IsHQ || row.AchievementRequired.RowId != 0 || row.Item.RowId == 0 ||
                    items.GetRowOrDefault(row.Item.RowId) is not { PriceMid: > 0, StackSize: > 0 } item ||
                    item.Name.IsEmpty || row.QuestRequired.Count != 2) continue;
                if (!stock.TryGetValue(group.RowId, out var list)) stock[group.RowId] = list = [];
                list.Add(new(item.RowId, item.PriceMid, row.QuestRequired[0].RowId, row.QuestRequired[1].RowId));
            }
        }

        var topics = source.GetExcelSheet<TopicSelect>();
        var gates = source.GetExcelSheet<PreHandler>();
        var names = source.GetExcelSheet<ENpcResident>();
        var sellers = new Dictionary<uint, Dictionary<uint, Access>>();
        foreach (var actor in source.GetExcelSheet<ENpcBase>())
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var link in actor.ENpcData)
            {
                var entry = link.RowId;
                if (entry == 0) continue;
                if (topics.GetRowOrDefault(entry) is { } topic)
                {
                    foreach (var child in topic.Shop)
                        if (child.RowId != 0) Add(actor.RowId, entry, child.RowId, topic.Name.ToString());
                }
                else Add(actor.RowId, entry, entry, "");
            }
        }

        void Add(uint actor, uint entry, uint via, string menu)
        {
            var gate = gates.GetRowOrDefault(via);
            var id = gate?.Target.RowId ?? via;
            if (!stock.ContainsKey(id)) return;
            var shop = shops.GetRow(id);
            var path = new Access(entry, via, menu, shop.Name.ToString(), gate?.UnlockQuest.RowId ?? 0, shop.Quest.RowId);
            if (!sellers.TryGetValue(actor, out var links)) sellers[actor] = links = [];
            if (entry == id || !links.ContainsKey(id)) links[id] = path;
        }

        var places = new Dictionary<uint, List<Location>>();
        void Place(uint actor, ushort zone, Vector3 p)
        {
            if (!sellers.ContainsKey(actor) || p == default || !float.IsFinite(p.LengthSquared()) ||
                MathF.Abs(p.X) > 4096 || MathF.Abs(p.Y) > 4096 || MathF.Abs(p.Z) > 4096) return;
            if (!places.TryGetValue(actor, out var rows)) places[actor] = rows = [];
            if (!rows.Any(l => l.Zone == zone && Vector3.DistanceSquared(l.Point, p) < 4))
                rows.Add(new(zone, p));
        }

        HashSet<ushort> zones = [];
        foreach (var area in source.GetExcelSheet<TerritoryType>())
        {
            if (area.RowId is 0 or > ushort.MaxValue || area.IsPvpZone || area.Map.RowId == 0 ||
                area.ContentFinderCondition.RowId != 0 || area.TerritoryIntendedUse.RowId is not (0 or 1 or 13))
                continue;
            var zone = (ushort)area.RowId;
            zones.Add(zone);
            var bg = area.Bg.ToString();
            var split = bg.LastIndexOf('/');
            if (split <= 0) continue;
            foreach (var file in new[] { "planlive.lgb", "planevent.lgb", "planner.lgb" })
            {
                cancellation.ThrowIfCancellationRequested();
                var path = "bg/" + bg[..(split + 1)] + file;
                try
                {
                    if (!QuestReader.ValidQuestLayout(source.GetFile(path)?.Data) ||
                        source.GetFile<LgbFile>(path) is not { } map) continue;
                    foreach (var layer in map.Layers)
                    foreach (var instance in layer.InstanceObjects)
                    {
                        if (instance.Object is not LayerCommon.ENPCInstanceObject npc) continue;
                        var position = instance.Transform.Translation;
                        Place(npc.ParentData.ParentData.BaseId, zone, new(position.X, position.Y, position.Z));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A missing or incompatible optional layer still permits exact Level placements.
                }
            }
        }
        foreach (var level in source.GetExcelSheet<Level>())
        {
            if (level.Type != 8 || level.EventId.RowId != 0 || level.Territory.RowId > ushort.MaxValue ||
                !zones.Contains((ushort)level.Territory.RowId)) continue;
            Place(level.Object.RowId, (ushort)level.Territory.RowId, new(level.X, level.Y, level.Z));
        }

        var result = new Dictionary<uint, List<Offer>>();
        foreach (var (npc, locations) in places)
        {
            cancellation.ThrowIfCancellationRequested();
            var name = names.GetRowOrDefault(npc)?.Singular.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (var (shop, route) in sellers[npc])
            foreach (var entry in stock[shop])
            foreach (var loc in locations)
            {
                if (!result.TryGetValue(entry.Item, out var offers)) result[entry.Item] = offers = [];
                offers.Add(new(entry.Item, entry.Price, shop, npc, loc.Zone, loc.Point, name)
                    { Path = route, Quest1 = entry.Quest1, Quest2 = entry.Quest2 });
            }
        }
        return result.ToDictionary(p => p.Key, p => p.Value.Distinct().ToArray());
    }
}
