using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

using Lumina.Excel;
using Lumina.Excel.Sheets;


namespace Wayfinder;

// Called from the framework thread only. Do not retain any client pointers,
// marker vectors, object wrappers, UI labels or references across frames.
internal sealed unsafe partial class QuestReader(IDataManager data, IObjectTable objects)
{
    private readonly Dictionary<uint, string> titles = [];
    private (uint Quest, byte Sequence) cached;
    private Site[] cachedSites = [];
    private long retrySitesAt;
    private Quest? cachedRow;
    private StoryEntrance? entrance;

    internal QuestEntry[] ReadJournal()
    {
        var manager = QuestManager.Instance();
        if (manager == null) return [];
        var quests = data.GetExcelSheet<Quest>();
        List<QuestEntry> accepted = [];
        foreach (ref readonly var work in manager->NormalQuests)
        {
            if (work.QuestId == 0 || work.Sequence == 0) continue;
            var id = 0x10000u | work.QuestId;
            if (!titles.TryGetValue(id, out var name))
            {
                name = quests.GetRowOrDefault(id)?.Name.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) name = $"任务 {id}";
                if (titles.Count >= 128) titles.Clear();
                titles[id] = name;
            }
            accepted.Add(new(id, name, work.Sequence));
        }
        return accepted.ToArray();
    }

    internal bool Completed(uint id) => id is > 0x10000 and <= 0x1FFFF &&
        QuestManager.Instance() != null && QuestManager.MemberFunctionPointers.IsQuestComplete != null &&
        QuestManager.IsQuestComplete((ushort)id);

    // Distinguish same-sequence changes without mixing in tracking preferences,
    // hidden/icon flags, nearby object availability or map overlay changes.
    internal ulong ReadProgress(QuestEntry quest)
    {
        var manager = QuestManager.Instance();
        if (manager == null) return 0;
        foreach (ref readonly var work in manager->NormalQuests)
        {
            if (work.QuestId == 0 || (0x10000u | work.QuestId) != quest.Id || work.Sequence == 0) continue;
            return Progress(work.Sequence, work.Variables);
        }
        return 0;
    }

    internal static ulong Progress(byte sequence, ReadOnlySpan<byte> values)
    {
        ulong token = sequence;
        foreach (var value in values) token = unchecked(token * 257 + value);
        return token == 0 ? 1 : token;
    }

    internal Objective[] ReadObjectives(QuestEntry quest, ushort territory, Vector3 player)
    {
        if (quest.Id is <= 0x10000 or > 0x1FFFF || quest.Sequence == 0 || territory == 0 ||
            !Valid(player) || QuestManager.Instance() == null) return [];
        Span<byte> variables = stackalloc byte[6];
        var active = false;
        foreach (ref readonly var work in QuestManager.Instance()->NormalQuests)
        {
            if (work.QuestId != (ushort)quest.Id || work.Sequence != quest.Sequence) continue;
            if (active || work.Variables.Length != variables.Length) return [];
            work.Variables.CopyTo(variables);
            active = true;
        }
        if (!active) return [];
        var now = Environment.TickCount64;
        if (cached != (quest.Id, quest.Sequence) || now >= retrySitesAt)
        {
            cachedRow = data.GetExcelSheet<Quest>().GetRowOrDefault(quest.Id);
            cachedSites = [];
            EmoteIssue = null;
            entrance = null;
            if (cachedRow is { } row)
            {
                cachedSites = ReadSites(row, quest.Sequence, data.GetExcelSheet<Level>(),
                    data.GetExcelSheet<TerritoryType>(), data.GetExcelSheet<EventItem>(),
                    name => data.GetExcelSheet<Lumina.Excel.RawRow>(null, name),
                    id => data.GetExcelSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString(),
                    id => data.GetExcelSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString(),
                    ReadLayout, name => data.GetFile(name)?.Data, out entrance);
                ResolveEmote(row, quest.Sequence);
            }
            cached = (quest.Id, quest.Sequence);
            // The first read after loading can miss a layout or a quest resource.
            // Re-read incomplete static evidence slowly. Live progress is never cached.
            retrySitesAt = EmoteIssue != null || cachedSites.Length == 0 || cachedSites.Any(s =>
                s.Confidence < 80 && (s.Search == null || s.Search.Any(t => t.Placement == null)) ||
                s.Drop == null && (s.AllRequired || s.RewardItemId != 0) && s.CompletionMask == 0) ? now + 6000 : long.MaxValue;
        }
        var hints = ReadHints(quest);
        var candidates = cachedSites.Length > 0 ? cachedSites :
            Recover(quest, cachedRow, hints, data.GetExcelSheet<Level>());
        var sites = Select(candidates, hints, variables);
        if (candidates.Any(s => s.InstructionOrder > 0))
            sites = OrderedSites(candidates, sites, hints, variables);
        List<Objective> result = [];
        foreach (var site in sites)
        {
            var source = hints.Active.Contains(site.LevelId) ? "任务栏" :
                hints.Map.Contains(site.LevelId) ? "地图标记" : "任务表";
            var obj = MakeObjective(site, territory, source, quest);
            if (entrance is { } gate && obj.Kind == GoalKind.Talk && obj.Confidence >= 80)
                obj = obj with { GateTo = gate.Destination, GatePrompt = gate.Question };
            result.Add(obj);
        }
        return result.OrderByDescending(x => x.Territory == territory).ThenByDescending(x => x.Confidence)
            .ThenBy(x => Vector3.DistanceSquared(player, x.Position)).ToArray();
    }

    // Shared with the offline survey. Live marker filtering, inventory and scene
    // checks remain in the framework-thread path and cannot be inferred here.
    internal static Site[] ReadSites(Quest row, byte sequence, ExcelSheet<Level> levels, ExcelSheet<TerritoryType> zones,
        ExcelSheet<EventItem> items, Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npc,
        Func<uint, string?> scenery, Func<string, Lumina.Data.Files.LgbFile?> layout, Func<string, byte[]?> load,
        out StoryEntrance? gate)
    {
        var sites = Resolve(row, sequence, levels, script, npc);
        sites = WithFieldCombat(row, sequence, sites, levels, script, items);
        sites = WithEventObjects(row, sequence, sites, levels, zone => zones.GetRowOrDefault(zone)?.Bg.ToString(), layout, script);
        sites = WithNamedTalkers(row, sequence, sites, script, npc);
        sites = WithInterviews(row, sequence, sites, levels, zones, layout, script);
        sites = WithSearchAreas(row, sequence, sites, levels, zones, layout, script, npc, scenery, items);
        sites = WithEventItem(row, sequence, sites, levels, script, items,
            id => id is >= 1000000 and < 2000000 ? npc(id) : scenery(id));
        sites = WithDelivery(row, sequence, sites, levels, script, npc);
        sites = WithInstructions(row, sequence, sites, script, npc, scenery);
        sites = WithStageLinks(row, sequence, sites, levels, zones, layout, script, npc, scenery);
        gate = FindEntrance(row, sequence, sites, levels, zones, script);
        return WithProgressFlags(row, sequence, sites, load);
    }

    // The CN client also ships a second layout header. With that header,
    // Lumina would read the LGP1 marker as a very large layer count. Check
    // bounds on the raw resource before requesting the typed parser.
    private Lumina.Data.Files.LgbFile? ReadLayout(string path) =>
        ValidQuestLayout(data.GetFile(path)?.Data) ? data.GetFile<Lumina.Data.Files.LgbFile>(path) : null;

    internal static bool ValidQuestLayout(ReadOnlySpan<byte> bytes)
    {
        if (!FieldGates.ValidLayout(bytes)) return false;
        var count = BitConverter.ToInt32(bytes[32..]);
        var remaining = 65536;
        for (var i = 0; i < count; ++i)
        {
            var offset = BitConverter.ToInt32(bytes[(36 + 4 * i)..]);
            if (offset < 4 * count || offset > bytes.Length - 68) return false;
            var layer = bytes[(36 + offset)..];
            var table = BitConverter.ToInt32(layer[8..]);
            var size = BitConverter.ToInt32(layer[12..]);
            if (size < 0 || size > remaining || table < 0 || table > layer.Length - size * 4) return false;
            remaining -= size;
        }
        return true;
    }

    // The event item and scenery must independently belong to this quest.
    // A search-circle center or an ordinary targeted action cannot be used as an aim point.
    internal static GroundItem? GroundAction(QuestEntry quest, Site site, EventItem item, EObj scenery,
        Lumina.Excel.Sheets.Action action) =>
        quest.Sequence is > 0 and < 255 && site is { Kind: GoalKind.Interact, AllRequired: true,
            ProgressVerified: true, Confidence: >= 80 and <= 100, CompletionMask: > 0,
            SearchRadius: 0, LevelId: > 0, Territory: > 0, BaseId: >= 2000000 and < 3000000,
            EventItemId: >= 2000000 and < 3000000 } && Valid(site.Position) && site.Position != default &&
        item.RowId == site.EventItemId && item.Quest.RowId == quest.Id &&
        scenery.RowId == site.BaseId && scenery.Data.RowId == quest.Id && item.Action.RowId == action.RowId &&
        action.TargetArea && action.Range > 0 && action.EffectRange > 0
            ? new(quest.Id, quest.Sequence, action.RowId, action.Range, site.Position) : null;

    private Objective MakeObjective(Site site, ushort territory, string source, QuestEntry quest)
    {
        var title = site.BaseId switch
        {
            >= 1000000 and < 2000000 => data.GetExcelSheet<ENpcResident>().GetRowOrDefault(site.BaseId)?.Singular.ToString(),
            >= 2000000 and < 3000000 => data.GetExcelSheet<EObjName>().GetRowOrDefault(site.BaseId)?.Singular.ToString(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(title)) title = site.BaseId != 0 ? $"目标 {site.BaseId}" : "任务区域";
        var evidence = $"{source} · {site.Reason}";
        var best = site.Position;
        var score = site.Confidence;
        var ambiguous = false;
        ulong id = 0;
        GroundItem? ground = null;
        if (site.EventItemId != 0 &&
            data.GetExcelSheet<EventItem>().GetRowOrDefault(site.EventItemId) is { } item &&
            data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(item.Action.RowId) is { TargetArea: true } action)
        {
            if (data.GetExcelSheet<EObj>().GetRowOrDefault(site.BaseId) is { } scenery)
                ground = GroundAction(quest, site, item, scenery, action);
            if (ground == null) score = Math.Min(score, 65);
            else evidence += " · 已核实对地道具和物件布置";
        }
        else if (site.Territory == territory && (site.Kind is GoalKind.Talk or GoalKind.TurnIn or GoalKind.Interact ||
            site.Emote is { Aim: EmoteAim.Npc or EmoteAim.Scenery }))
        {
            var kind = site.Emote?.Aim == EmoteAim.Scenery ||
                site.Kind == GoalKind.Interact && !Objective.UsesNpc(site.BaseId, site.EventItemId)
                ? ObjectKind.EventObj : ObjectKind.EventNpc;
            foreach (var actor in objects)
            {
                if (actor.ObjectKind != kind || actor.BaseId != site.BaseId || !actor.IsTargetable ||
                    actor.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue || !Valid(actor.Position) ||
                    Vector3.DistanceSquared(actor.Position, site.Position) > 36) continue;
                if (id != 0)
                {
                    if (site.Emote == null) score = 55;
                    else ambiguous = true;
                    id = 0;
                    best = site.Position;
                    evidence = "同一地点存在多个相同对象，等待确认";
                    break;
                }
                id = actor.GameObjectId;
                best = actor.Position;
            }
            if (id != 0)
            {
                evidence += " · 现场已确认";
                if (score == 65 && site.Kind is GoalKind.Talk or GoalKind.Interact) score = 84;
            }
        }
        return new(site.BaseId, id, title, site.Territory, best, site.Kind, score, evidence,
            source is "任务栏" or "地图标记", site.AllRequired, site.ProgressVerified,
            EventItemId: site.EventItemId, Alternatives: site.Alternatives, RoamingHunt: site.RoamingHunt,
            RewardItemId: site.RewardItemId, Drop: site.Drop, SearchRadius: site.SearchRadius, DropTally: site.DropTally)
            { Emote = site.Emote, AmbiguousEmote = ambiguous, Marker = site.LevelId,
              InstructionOrder = site.InstructionOrder, Search = site.Search, GroundUse = ground };
    }
}
