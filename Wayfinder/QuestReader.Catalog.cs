using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using NativeMap = FFXIVClientStructs.FFXIV.Client.Game.UI.Map;
using NativePlayer = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace Wayfinder;

internal sealed record CatalogQuest(uint Id, string Name, ushort Territory, int Level, uint Issuer,
    string IssuerName, Vector3 Position, bool Completed, bool Accepted, bool Repeatable, bool CanOffer,
    string Reason, string Category)
{
    internal uint IssuerLevel { get; init; }
    internal uint AvailableIcon { get; init; }
    internal bool WeaponTask { get; init; }
    // Static prerequisites can suggest where a chain continues. Only the
    // game's matching offer marker authorizes opening a new interaction.
    internal bool PendingOffer { get; init; }
    internal bool OfferCandidate => CanOffer || PendingOffer;
}

// Static data is shared across snapshots. Journal entries, completion flags and
// map markers belong to one character and are only read on the framework thread.
internal sealed unsafe partial class QuestCatalog
{
    internal readonly record struct Profile(uint Job, int Level, uint FirstClass, uint Town,
        uint Expansion, uint Company, uint Rank, ushort Area);

    internal sealed record Entry(Quest Row, CatalogQuest Item);
    private readonly Dictionary<uint, Entry> entries = [];
    private readonly List<Entry> order = [];
    private int indexed;
    private ulong owner;
    private Profile profile;
    private byte[] completion = [];
    private readonly Dictionary<uint, byte> active = [];
    private readonly HashSet<uint> done = [];
    private HashSet<uint> publishedDone = [];
    private QuestSeries? series;
    internal string SeriesName(uint id) => series?.Name(id) ?? "";
    private readonly Dictionary<uint, bool> excluded = [];
    private readonly List<CatalogQuest> staging = [];
    private Dictionary<(uint Id, uint Level), uint> markers = [];
    private readonly OfferReviews reviews = new();
    private int cursor;
    private bool scanning, markerFieldVisible, needsRefresh = true;
    private long pollAt;
    internal bool Ready { get; private set; }
    internal int Version { get; private set; }
    internal CatalogQuest[] Rows { get; private set; } = [];
    private CatalogQuest[]? automaticRows;
    internal static CatalogQuest[] WithoutWeapons(CatalogQuest[] rows) =>
        rows.Where(q=>!q.WeaponTask).ToArray();
    internal CatalogQuest[] ForAutomation(bool skipWeapons) =>
        skipWeapons ? automaticRows ??= WithoutWeapons(Rows) : Rows;
    internal void Refresh() { needsRefresh = true; pollAt = 0; }

    internal void SetOwner(ulong id)
    {
        if (owner == id) return;
        owner = id;
        Ready = scanning = false;
        Rows = [];
        automaticRows = null;
        publishedDone.Clear();
        active.Clear();
        done.Clear();
        excluded.Clear();
        staging.Clear();
        markers.Clear();
        reviews.Clear();
        completion = [];
        profile = default;
        Version++;
        Refresh();
    }

    internal void Update(IDataManager data, IPlayerState player, ulong ownerContentId, ushort area,
        long now, bool visible, bool fieldVisible = true)
    {
        SetOwner(ownerContentId);
        if (owner == 0 || !visible || area == 0 || now < pollAt || !player.IsLoaded ||
            player.ContentId != owner) return;
        var manager = QuestManager.Instance();
        var state = NativePlayer.Instance();
        if (manager == null || state == null || QuestManager.MemberFunctionPointers.IsQuestComplete == null ||
            manager->CompletedQuests.IsEmpty || player.Level <= 0 || player.ClassJob.RowId == 0) return;
        var sheet = data.GetExcelSheet<Quest>();
        if (indexed < sheet.Count)
        {
            var npcs = data.GetExcelSheet<ENpcResident>();
            var objects = data.GetExcelSheet<EObjName>();
            var end = Math.Min(indexed + 160, sheet.Count);
            for (; indexed < end; indexed++)
            {
                if (Describe(sheet.GetRowAt(indexed), npcs, objects) is not { } e) continue;
                entries.Add(e.Item.Id, e);
                order.Add(e);
            }
            return;
        }

        series ??= new QuestSeries(data.GetExcelSheet<QuestRedo>(), data.GetExcelSheet<QuestRedoChapterUI>(),
            data.GetExcelSheet<QuestAcceptAdditionCondition>(), sheet);
        var company = player.GrandCompany;
        var current = new Profile(player.ClassJob.RowId, player.Level, player.FirstClass.RowId,
            player.StartTown.RowId, state->MaxExpansion, company.RowId, company.RowId != 0 &&
            company.ValueNullable is { } gc ? player.GetGrandCompanyRank(gc) : 0u, area);
        if (current != profile || !manager->CompletedQuests.SequenceEqual(completion) || Changed(manager))
        {
            if (current != profile) reviews.Clear();
            profile = current;
            completion = manager->CompletedQuests.ToArray();
            active.Clear();
            foreach (ref readonly var work in manager->NormalQuests)
                if (work.QuestId != 0 && work.Sequence != 0) active[0x10000u | work.QuestId] = work.Sequence;
            needsRefresh = true;
        }
        if (fieldVisible != markerFieldVisible) needsRefresh = true;
        if (!scanning || needsRefresh)
        {
            var local = ReadMarkers(area);
            markerFieldVisible = fieldVisible;
            if (!needsRefresh && local.Count == markers.Count &&
                local.All(pair => markers.TryGetValue(pair.Key, out var icon) && pair.Value == icon))
            {
                pollAt = now + 750;
                return;
            }
            markers = local;
            done.Clear();
            staging.Clear();
            excluded.Clear();
            cursor = 0;
            scanning = true;
            needsRefresh = false;
        }
        // Read all completion flags before resolving prerequisite chains. No
        // half-built character snapshot is exposed to the UI or batch runner.
        if (cursor < sheet.Count)
        {
            var end = Math.Min(cursor + 768, sheet.Count);
            for (; cursor < end; cursor++)
            {
                var id = sheet.GetRowAt(cursor).RowId;
                if (id is > 0x10000 and <= 0x1FFFF && QuestManager.IsQuestComplete((ushort)id)) done.Add(id);
            }
            return;
        }
        var stop = Math.Min(cursor + 320, sheet.Count + order.Count);
        for (; cursor < stop; cursor++)
        {
            var e = order[cursor - sheet.Count];
            var icon = e.Item.Territory == area ? markers.GetValueOrDefault((e.Item.Id, e.Item.IssuerLevel)) : 0;
            if (Evaluate(e, profile, entries, done, active, excluded, icon) is { } item)
            {
                if (item.OfferCandidate && !series.Ready(item.Id, done))
                    item = item with { CanOffer = false, PendingOffer = false, Reason = "系列前置任务未完成" };
                if (item.Territory == area) item = reviews.Apply(item, icon, markerFieldVisible);
                staging.Add(item);
            }
        }
        if (cursor < sheet.Count + order.Count) return;
        publishedDone = [.. done];
        Rows = staging.ToArray();
        automaticRows = null;
        Version++;
        Ready = true;
        scanning = false;
        pollAt = now + 750;
    }

    private bool Changed(QuestManager* manager)
    {
        var count = 0;
        foreach (ref readonly var work in manager->NormalQuests)
        {
            if (work.QuestId == 0 || work.Sequence == 0) continue;
            if (active.GetValueOrDefault(0x10000u | work.QuestId) != work.Sequence) return true;
            count++;
        }
        return count != active.Count;
    }

    internal void ReviewOffer(CatalogQuest entry, string reason)
    {
        reviews.Record(entry.Id, reason);
        // Invalidate the in-flight scan as well. A rejected offer must not
        // return via an older staged row or the filtered automation cache.
        Refresh();
    }

    internal static Entry? Describe(Quest q, ExcelSheet<ENpcResident> npcs, ExcelSheet<EObjName> objects)
    {
        // Three retired quests still have populated CN location and name rows.
        if (q.RowId is <= 0x10000 or > 0x1FFFF || (ushort)q.RowId is 487 or 1428 or 1429 ||
            q.Name.IsEmpty || q.IssuerStart.RowId == 0 || q.IssuerLocation.RowId == 0 ||
            q.IssuerLocation.ValueNullable is not { } location || location.Territory.RowId is 0 or > ushort.MaxValue)
            return null;
        var name = QuestInteraction.DisplayTitle(q.Name.ToString());
        if (name.Length == 0) return null;
        var issuer = q.IssuerStart.RowId;
        var actor = location.Type switch
        {
            8 => npcs.GetRowOrDefault(issuer)?.Singular.ToString(),
            45 => objects.GetRowOrDefault(issuer)?.Singular.ToString(),
            _ => null,
        };
        var category = q.JournalGenre.ValueNullable?.JournalCategory.ValueNullable?.Name.ToString();
        var icon = q.EventIconType.ValueNullable?.MapIconAvailable ?? 0;
        var item = new CatalogQuest(q.RowId, name, (ushort)location.Territory.RowId, q.ClassJobLevel[0],
            issuer, actor?.Trim() ?? "", new(location.X, location.Y, location.Z), false, false,
            q.IsRepeatable, false, "", string.IsNullOrWhiteSpace(category) ? "其他任务" : category.Trim())
        { IssuerLevel = location.RowId, AvailableIcon = icon, WeaponTask = WeaponQuests.Includes(q) };
        return new(q, item);
    }

    // The early storyline uses separate variants for the three starting
    // cities and eight starting classes. Exclude only impossible branches.
    private static bool DifferentStart(Quest row, Profile p)
    {
        if (row.Expansion.RowId > p.Expansion) return true;
        var id = (ushort)row.RowId;
        var town = id switch { 107 => 1, 39 => 2, 594 => 3, _ => 0 };
        if (town != 0 && p.Town != 0 && p.Town != town) return true;
        if (p.FirstClass == 0) return false;
        var initial = id switch
        {
            568 or 253 => 1, 569 or 533 => 2, 108 or 311 => 3, 85 or 23 => 4,
            123 or 21 => 5, 124 or 22 => 6, 570 or 345 => 7, 109 or 453 => 26, _ => 0,
        };
        if (initial != 0) return p.FirstClass != initial;
        return id is >= 177 and <= 183 && p.FirstClass == id - 176 || id == 451 && p.FirstClass == 26;
    }

    private static bool Excluded(Entry e, Profile p, Dictionary<uint, Entry> entries, HashSet<uint> done,
        Dictionary<uint, byte> active, Dictionary<uint, bool> cache)
    {
        var q = e.Row;
        if (cache.TryGetValue(q.RowId, out var known)) return known;
        if (done.Contains(q.RowId) || active.ContainsKey(q.RowId)) return false;
        if (DifferentStart(q, p)) return cache[q.RowId] = true;
        int locks = 0, taken = 0;
        foreach (var prerequisite in q.QuestLock)
        {
            if (prerequisite.RowId == 0) continue;
            locks++;
            if (active.ContainsKey(prerequisite.RowId) || done.Contains(prerequisite.RowId)) taken++;
        }
        if (locks > 0 && (q.QuestLockJoin == 2 ? taken > 0 : taken == locks))
            return cache[q.RowId] = true;

        cache[q.RowId] = false; // A cycle cannot prove permanent exclusion.
        int count = 0, impossible = 0;
        foreach (var prev in q.PreviousQuest)
        {
            if (prev.RowId == 0) continue;
            count++;
            if (entries.TryGetValue(prev.RowId, out var parent) && Excluded(parent, p, entries, done, active, cache))
                impossible++;
        }
        return cache[q.RowId] = count > 0 && (q.PreviousQuestJoin == 2 ? impossible == count : impossible > 0);
    }

    internal static bool Prerequisites(Quest q, HashSet<uint> done, Dictionary<uint, byte> active)
    {
        int count = 0, matched = 0;
        for (int i = 0; i < q.PreviousQuest.Count; i++)
        {
            var id = q.PreviousQuest[i].RowId;
            if (id == 0) continue;
            count++;
            if (done.Contains(id) || i == 0 && q.Unknown7 != 0 && active.GetValueOrDefault(id) >= q.Unknown7)
                matched++;
        }
        return count == 0 || (q.PreviousQuestJoin == 2 ? matched > 0 : count == matched);
    }

    internal static CatalogQuest? Evaluate(Entry e, Profile p, Dictionary<uint, Entry> entries,
        HashSet<uint> done, Dictionary<uint, byte> active, Dictionary<uint, bool> excluded, uint icon)
    {
        var row = e.Row;
        var item = e.Item;
        if (Excluded(e, p, entries, done, active, excluded)) return null;
        var completed = done.Contains(item.Id);
        var accepted = active.ContainsKey(item.Id);
        var reason = completed ? "已完成" : accepted ? "已接取" : OfferReason(e, p, done, active, icon);
        var pending = reason.Length == 0 && (item.Territory != p.Area || icon == 0);
        return item with { Completed = completed, Accepted = accepted,
            CanOffer = reason.Length == 0 && !pending, PendingOffer = pending,
            Reason = !pending ? reason : item.Territory != p.Area ? "需在接取地图核实" : "尚未确认该任务的可接标记" };
    }

    private static string OfferReason(Entry e, Profile p, HashSet<uint> done, Dictionary<uint, byte> active, uint icon)
    {
        var q = e.Row;
        var item = e.Item;
        if (item.IssuerName.Length == 0 || item.Position == default || !float.IsFinite(item.Position.LengthSquared()) ||
            q.IssuerLocation.ValueNullable is not { Type: 8 or 45 } level || level.Object.RowId != item.Issuer)
            return "待确认发放人";
        if (icon != 0 && icon == item.AvailableIcon) return "";
        if (!Prerequisites(q, done, active)) return "前置任务未满足";
        // LevelMax is the scaling cap of level-synced quests, not an acceptance limit.
        if (p.Level < item.Level) return "等级不符";
        if (q.ClassJobCategory0.RowId != 0 &&
            q.ClassJobCategory0.ValueNullable is { } category && !Includes(category, p.Job)) return "职业不符";
        if (q.GrandCompany.RowId != 0 && q.GrandCompany.RowId != p.Company ||
            q.GrandCompanyRank.RowId > p.Rank) return "军队或军衔不符";
        if (icon != 0) return "地图标记不可接";
        if (q.Festival.RowId != 0 || q.FestivalBegin != 0 || q.FestivalEnd != 0) return "待确认活动开放";
        if (q.DailyQuestPool != 0 || q.BeastTribe.RowId != 0 || q.RepeatIntervalType != 0 ||
            q.IsHouseRequired || q.BellStart != 0 || q.BellEnd != 0 || q.SatisfactionNpc.RowId != 0 ||
            q.InstanceContent.Any(x => x.RowId != 0)) return "待确认特殊条件";
        return "";
    }

    internal static uint MarkerId(uint group, uint item)
    {
        static uint Full(uint id) => id switch
        {
            > 0 and <= 0xFFFF => 0x10000u | id,
            > 0x10000 and <= 0x1FFFF => id,
            _ => 0,
        };
        var id = Full(group == 0 ? item : group);
        return item == 0 || id == Full(item) ? id : 0;
    }

    internal static bool AvailableHere(CatalogQuest quest, ushort area) =>
        area != 0 && quest.Territory == area && quest.AvailableIcon != 0 &&
        ReadMarkers(area).GetValueOrDefault((quest.Id, quest.IssuerLevel)) == quest.AvailableIcon;

    internal static string MarkerReport(ushort area)
    {
        var map = NativeMap.Instance();
        if (map == null || area == 0) return "地图尚未就绪";
        var active = ReadMarkers(area);
        var examples = string.Join("、", active.Take(4).Select(x => $"{x.Key.Id}/{x.Key.Level}/{x.Value}"));
        return $"区域 {area} 原生未接标记组 {map->UnacceptedQuestMarkers.LongCount} 可核对 {active.Count} 任务/地点/图标 {examples}";
    }

    private static Dictionary<(uint Id, uint Level), uint> ReadMarkers(ushort area)
    {
        Dictionary<(uint Id, uint Level), uint> result = [];
        var map = NativeMap.Instance();
        if (map == null) return result;
        ref var groups = ref map->UnacceptedQuestMarkers;
        if (groups.LongCount is <= 0 or > 512 || groups.First.IsNull || groups.Last.IsNull) return result;
        var node = groups.First;
        for (int i = 0; i < groups.LongCount && !node.IsNull; i++, node = node.Value->Next)
        {
            ref var group = ref node.Value->Value;
            ref var list = ref group.MarkerData;
            if (!group.ShouldRender || list.First == null || list.Last < list.First ||
                list.Last > list.End || list.Count is <= 0 or > 8) continue;
            for (int j = 0; j < list.Count; j++)
            {
                ref var m = ref list[j];
                if (m.LevelId == 0 || m.IconId == 0 || m.TerritoryTypeId != 0 && m.TerritoryTypeId != area) continue;
                var id = MarkerId(group.ObjectiveId, m.ObjectiveId);
                if (id != 0) result[(id, m.LevelId)] = m.IconId;
            }
        }
        return result;
    }

    private static bool Includes(ClassJobCategory c, uint job) => job switch
    {
        1 => c.GLA, 2 => c.PGL, 3 => c.MRD, 4 => c.LNC, 5 => c.ARC, 6 => c.CNJ, 7 => c.THM,
        8 => c.CRP, 9 => c.BSM, 10 => c.ARM, 11 => c.GSM, 12 => c.LTW, 13 => c.WVR, 14 => c.ALC,
        15 => c.CUL, 16 => c.MIN, 17 => c.BTN, 18 => c.FSH, 19 => c.PLD, 20 => c.MNK, 21 => c.WAR,
        22 => c.DRG, 23 => c.BRD, 24 => c.WHM, 25 => c.BLM, 26 => c.ACN, 27 => c.SMN, 28 => c.SCH,
        29 => c.ROG, 30 => c.NIN, 31 => c.MCH, 32 => c.DRK, 33 => c.AST, 34 => c.SAM, 35 => c.RDM,
        36 => c.BLU, 37 => c.GNB, 38 => c.DNC, 39 => c.RPR, 40 => c.SGE, 41 => c.VPR, 42 => c.PCT,
        _ => false,
    };
}
