using System.Numerics;
using System.Text;
using Lumina;
using Lumina.Data.Files;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Site = Wayfinder.QuestReader.Site;

namespace Wayfinder.OfflineTests;

// Scope is a named quest and one nonzero ToDo sequence. No live pointers or
// player data. Classification cannot establish interactability, travel or completion.
internal static class Survey
{
    private sealed record Stage(uint Id, byte Seq, string Label, string Markers, string Reason,
        int Count, int Masks, bool Combat);

    internal static int Run(string sqpack, string? output)
    {
        using var game = new GameData(sqpack, new LuminaOptions { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var areas = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        var emotes = game.Excel.GetSheet<Emote>();
        var residents = game.Excel.GetSheet<ENpcResident>();
        var objects = game.Excel.GetSheet<EObjName>();
        string? Npc(uint id) => residents.GetRowOrDefault(id)?.Singular.ToString();
        string? Obj(uint id) => objects.GetRowOrDefault(id)?.Singular.ToString();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        var layouts = new Dictionary<string, LgbFile?>();
        LgbFile? Load(string path)
        {
            if (!layouts.TryGetValue(path, out var file))
                layouts[path] = file = QuestReader.ValidQuestLayout(game.GetFile(path)?.Data) ? game.GetFile<LgbFile>(path) : null;
            return file;
        }
        const string known = "明确可识别", nav = "只可导航", unclear = "尚不能确认";
        var run = new Expedition();
        string Classify(Site[] sites, bool duty, bool emote, bool markers)
        {
            if (duty) return unclear;
            var hints = new QuestReader.Hints();
            if (markers) foreach (var site in sites) hints.Active.Add(site.LevelId);
            var pending = QuestReader.Select(sites, hints, new byte[6]);
            if (pending.Length == 0) return unclear;
            var goals = pending.Select(s => new Objective(s.BaseId, 0, "", s.Territory, s.Position, s.Kind, s.Confidence, "",
                markers, s.AllRequired, s.ProgressVerified, EventItemId: s.EventItemId, Alternatives: s.Alternatives, RoamingHunt: s.RoamingHunt)).ToArray();
            if (goals.All(g => Expedition.CanAct(g, g.Territory)) &&
                (goals.Length == 1 || goals.All(g => g.AllRequired) || goals.All(g => g.Alternatives))) return known;
            var route = goals.Any(g => run.ForMode(RouteMode.Continuous, goals, g.Territory, Vector3.Zero) != null);
            return route ? emote ? known : nav : unclear;
        }
        string Group(Site[] sites, bool duty, bool emote, bool entrance, string result, bool hasItem, bool encounter)
        {
            if (duty) return "副本或对战区域";
            if (sites.Length == 0) return "无静态地点";
            if (result == known)
            {
                if (emote) return "情感动作";
                if (entrance) return "特殊入口";
                if (sites.Any(s => s.EventItemId != 0)) return sites.Length == 1 ? "单目标道具" : "多目标道具";
                var kind = sites[0].Kind switch
                {
                    GoalKind.Talk => "对话",
                    GoalKind.Interact => "调查",
                    GoalKind.Fight => "战斗",
                    GoalKind.TurnIn => "交付",
                    GoalKind.Visit => "到访",
                    _ => "其他"
                };
                return sites.Length == 1 ? kind : kind + (sites[0].AllRequired ? "（全部）" : "（择一）");
            }
            if (sites.Any(s => s.Kind == GoalKind.Visit)) return "触发区待标记";
            if (sites.Length > 1 && sites.All(s => s.EventItemId != 0)) return "多目标道具待现场标记";
            if (hasItem) return sites.Length > 1 ? "多目标道具监听" : "单目标道具监听";
            if (sites.Any(s => s.Kind == GoalKind.Fight)) return "战斗范围或触发";
            if (sites.Any(s => s.Kind == GoalKind.Special && s.BaseId is >= 1000000 and < 2000000)) return "特殊角色或交付";
            if (sites.Any(s => s.Kind == GoalKind.Special && s.BaseId is >= 2000000 and < 3000000)) return "特殊场景物";
            if (sites.Length > 1 && sites.Any(s => s.Kind == GoalKind.Talk)) return "多角色目标";
            if (sites.All(s => s.BaseId == 0)) return sites.Length > 1 ? "多地点区域" : "单地点区域";
            if (sites.Any(s => s.BaseId is >= 2000000 and < 3000000)) return "场景物待绑定";
            if (sites.Any(s => s.BaseId is >= 1000000 and < 2000000)) return "角色待绑定";
            return encounter ? "其他战斗相关" : "其他";
        }
        var reports = new List<Stage>();
        var named = 0;
        var noStages = 0;
        int faults = 0;
        foreach (var row in quests)
        {
            if (row.RowId < 65536 || row.Name.IsEmpty) continue;
            named++;
            var seqs = row.TodoParams.Select(t => t.ToDoCompleteSeq).Where(s => s != 0).Distinct().Order().ToArray();
            if (seqs.Length == 0) noStages++;
            foreach (var seq in seqs)
            {
                try
                {
                    var sites = QuestReader.ReadSites(row, seq, levels, areas, items, Script, Npc, Obj, Load,
                        name => game.GetFile(name)?.Data, out var entrance);
                    var duty = QuestReader.RequiresDuty(row, seq, levels, areas, Script);
                    var emote = sites is [{ Kind: GoalKind.Special }] && QuestReader.FindEmote(row, seq, sites, levels, Script, Npc, emotes) != null;
                    var label = Classify(sites, duty, emote, false);
                    var withMarkers = Classify(sites, duty, emote, true);
                    var item = row.QuestListenerParams.Any(x => x.ActorSpawnSeq == seq && x.QuestUInt8A == 8 && sites.Any(s => s.BaseId == x.Listener));
                    var combat = row.QuestListenerParams.Any(x => x.ActorSpawnSeq == seq && x.QuestUInt8A == 5 && x.ConditionType is 1 or 3);
                    var reason = Group(sites, duty, emote, entrance != null, label, item, combat);
                    var maskCount = sites.Count(s => s.CompletionMask != 0);
                    reports.Add(new(row.RowId, seq, label, withMarkers, reason, sites.Length, maskCount, combat));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"任务 {row.RowId}/{seq} {ex.GetType().Name}"); faults++;
                    reports.Add(new(row.RowId, seq, unclear, unclear, "解析异常", 0, 0, false));
                }
            }
        }
        if (output != null)
        {
            using var csv = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(true));
            csv.WriteLine("Quest,Sequence,Static,WithAllTodoMarkers,Group,Sites,Masks,CombatListener");
            foreach (var s in reports)
                csv.WriteLine($"{s.Id},{s.Seq},{s.Label},{s.Markers},{s.Reason},{s.Count},{s.Masks},{s.Combat}");
        }
        Console.WriteLine($"WAYFINDER 国服任务表。{named} 个有名任务，其中 {noStages} 个无非零阶段。{reports.Count} 个任务阶段。异常 {faults}。");
        Console.WriteLine("每个任务和阶段只计一次。空任务栏、阶段变量全零、无现场对象，从该地点所属区域评估。仅静态识别能力，不能推断实机通关率。");
        Console.WriteLine("WithAllTodoMarkers 为假设任务栏显示所有地点时的对照。并未读取游戏。");
        foreach (var title in new[] { known, nav, unclear })
        {
            var set = reports.Where(s => s.Label == title).ToArray();
            Console.WriteLine($"{title} {set.Length}，假设任务栏含所有地点时 {reports.Count(s => s.Markers == title)}");
            foreach (var g in set.GroupBy(s => s.Reason).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
                Console.WriteLine($"  {g.Key} {g.Count()}，含战斗监听 {g.Count(s => s.Combat)}，例 " + string.Join(' ', g.Take(3).Select(s => $"{s.Id}/{s.Seq}")));
        }
        foreach (var sample in reports.Where(s => (s.Id, s.Seq) is (66021, 1) or (70316, 2) or (65935, 1) or (70712, 255)))
            Console.WriteLine($"复核 {sample.Id}/{sample.Seq} {sample.Label}，{sample.Reason}，地点 {sample.Count}，有进度位 {sample.Masks}");
        return faults == 0 ? 0 : 1;
    }
}
