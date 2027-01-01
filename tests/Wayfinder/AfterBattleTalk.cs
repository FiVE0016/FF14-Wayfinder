using System.Numerics;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void AfterBattleTalkChecks(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var zones = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? Npc(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        string? Obj(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        QuestReader.Site[] Read(uint id, byte sequence) => QuestReader.ReadSites(quests.GetRow(id), sequence,
            levels, zones, items, Script, Npc, Obj, path => QuestReader.ValidQuestLayout(game.GetFile(path)?.Data)
                ? game.GetFile<Lumina.Data.Files.LgbFile>(path) : null, path => game.GetFile(path)?.Data, out _);

        var rescue = Read(66353, 1);
        Check(rescue is [{ Kind: GoalKind.Fight, LevelId: 4292866, Search: [{ Actor: 1006284,
            Slot: 0, Kind: GoalKind.Talk, Named: true, AfterBattle: { Trigger: 4292885, Spawns.Length: 2 } }] }],
            "异国的芳香按本阶段目标和监听识别战后对话，保留触发区和两处生成点");
        var site = rescue.Single();
        var link = site.Search!.Single();
        var area = link.AfterBattle!;
        var marker = new Objective(0, 0, "", site.Territory, site.Position, GoalKind.Fight,
            site.Confidence, "", Marked: true, SearchRadius: site.SearchRadius)
            { Marker = site.LevelId, Search = site.Search };
        var sight = new QuestReader.Sight(link.Actor, 77, new(-228.5978f, 8.512815f, 641.1992f), GoalKind.Talk);
        Check(area.Matches(13, area.Spawns[1].Position) && !area.Matches(41, area.Center) &&
            !area.Matches(13, area.Center + Vector3.UnitX * 30) &&
            !area.Matches(13, area.Center + Vector3.UnitY * 11),
            "保留生成点附近的任务怪，排除同表号远处或其他楼层的目标");
        var search = new QuestSearch();
        var visit = new QuestReader.BattleVisit();
        var offset = area.Center + 8 * Vector3.UnitX;
        Check(!visit.Ready(search, area, offset, 100, true, false) &&
            !visit.Ready(search, area, area.Center, 200, false, false) &&
            !visit.Ready(search, area, area.Center, 2200, true, false) &&
            !visit.Ready(search, area, area.Center, 2400, true, false),
            "尚未进入触发区、飞过和刚到现场未刷新时不抢对话");
        Check(!visit.Ready(search, area, offset, 5100, true, true) &&
            visit.Ready(search, area, offset, 5900, true, false) &&
            !visit.Ready(new QuestSearch(), area, offset, 6200, true, false),
            "战斗中保留讨伐，脱战后容许短距离位移，新角色或新行程不得继承旧到场记录");
        Check(QuestReader.BindSight(marker, link, [sight]) == null &&
            QuestReader.BindSight(marker, link, [], true) == null &&
            QuestReader.BindSight(marker, link, [sight, sight with { Instance = 81 }], true) == null &&
            QuestReader.BindSight(marker, link, [sight with { Actor = 1006285 }], true) == null &&
            QuestReader.BindSight(marker, link, [sight with { Position = area.Center + Vector3.UnitX * 40 }], true) == null &&
            QuestReader.BindSight(marker with { Marked = false }, link, [sight], true) == null,
            "敌人未清、对象缺失、多实例、错误对象、仅在大圈内和标记失效均不交互");
        var talk = QuestReader.BindSight(marker, link, [sight], true);
        Check(talk is { Kind: GoalKind.Talk, ObjectId: 77, DataId: 1006284, Discovered: true, Marker: 4292866 }
            && Expedition.CanAct(talk, marker.Territory), "现场可交互唯一商人出现后转为真实对话目标");
        var q = new QuestEntry(66353, "", 1);
        var run = new Expedition();
        run.Start(q, 78, marker.Territory, RouteMode.Continuous, 1);
        run.Tick(q, 78, false, marker.Territory, area.Center, [marker], 1000);
        Check(run.State == Journey.AwaitProgress &&
            run.Tick(q, 78, false, marker.Territory, area.Center, [talk!], 3500).Intent == Intent.Wait &&
            run.State == Journey.Planning && run.Steps == 0,
            "同阶段未变也解除原战斗等待，不把抵达当完成");
        run.Tick(q, 78, false, marker.Territory, area.Center, [talk!], 5000);
        Check(run.Locked is { Kind: GoalKind.Talk, DataId: 1006284 } && run.Steps == 0,
            "战后改锁商人，继续等待游戏确认进度");
        var raw = site with { Search = null };
        var row = quests.GetRow(66353);
        Check(QuestReader.WithStageLinks(row, 1, [raw], levels, zones, _ => null, Script,
                _ => "其他人", Obj)[0].Search == null &&
            QuestReader.WithStageLinks(row, 1, [raw with { Position = offset }], levels, zones, _ => null,
                Script, Npc, Obj)[0].Search == null &&
            Read(66353, 255).All(s => s.Kind != GoalKind.Fight),
            "点名不符、并非触发点和阶段切换均不沿用战后对话");
        Check(Read(66278, 1).All(s => s.Search is [{ Kind: GoalKind.Interact, Enemy: > 0, AfterBattle: null }]) &&
            Read(66546, 1) is [{ Kind: GoalKind.Fight, RoamingHunt: true, Search: null }],
            "原调查后触战与普通野怪掉落保留原分支");
    }
}
