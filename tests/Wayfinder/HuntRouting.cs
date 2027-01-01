using System.Numerics;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void HuntRouting(GameData game)
    {
        var row = game.Excel.GetSheet<Quest>().GetRow(66264);
        var levels = game.Excel.GetSheet<Level>();
        var items = game.Excel.GetSheet<EventItem>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        var sites = QuestReader.ReadSites(row, 1, levels, game.Excel.GetSheet<TerritoryType>(), items,
            Script, _ => null, _ => null, _ => null, path => game.GetFile(path)?.Data, out _);
        Check(sites is [{ Kind: GoalKind.Fight, RoamingHunt: true, AllRequired: true, SearchRadius: > 0 },
                        { Kind: GoalKind.Fight, RoamingHunt: true, AllRequired: true, SearchRadius: > 0 }] &&
            sites[0].Drop == new HuntDrop(4309123, 0, 3, 2000582) &&
            sites[1].Drop == new HuntDrop(4309134, 1, 23, 2000583),
            "两组监听、怪物和掉落物严格绑定到各自搜索圈");
        Check(QuestReader.EnemyBaseIds(row, 1, 153, levels, Script, items).Order().SequenceEqual([3u, 23u]) &&
            QuestReader.EnemyBaseIds(row, 1, 128, levels, Script, items).Length == 0 &&
            QuestReader.EnemyBaseIds(row, 2, 153, levels, Script, items).Length == 0 &&
            QuestReader.EnemyBaseIds(row, 1, 153, levels, _ => Script("quest/010/GaiUsc611_01011"), items).Length == 0,
            "不跨区、跨阶段或借其他任务文本绑定战斗目标");
        var hints = new QuestReader.Hints();
        hints.Active.UnionWith([4309123, 4309134]);
        hints.ByMarker[4309123] = (4, 4);
        hints.ByMarker[4309134] = (1, 2);
        var remaining = QuestReader.Select(sites, hints);
        Check(remaining is [{ Drop: { Enemy: 23 } }] && remaining[0].DropTally == (1, 2),
            "只保留尚缺花瓣的目标和该组自己的数量");
        hints.ByMarker[4309123] = (1, 4);
        hints.ByMarker[4309134] = (2, 2);
        Check(QuestReader.Select(sites, hints) is [{ Drop: { Enemy: 3 } }], "任意完成顺序均按该条进度排除");
        hints.Done.Add(4309123);
        Check(QuestReader.Select(sites, hints).Length == 0, "两条都完成后停止选怪");
        var bindings = new[] { sites[0] with { HuntTotal = 4, UpperCount = false },
            sites[1] with { HuntTotal = 2, UpperCount = true } };
        Check(QuestReader.Select(bindings, new(), [0x14, 0, 0, 0, 0, 0]) is [{ Drop: { Enemy: 23 } }] &&
              QuestReader.Select(bindings, new(), [0x21, 0, 0, 0, 0, 0]) is [{ Drop: { Enemy: 3 } }],
            "独立计数绑定不混用上下半字节");

        var goals = sites.Select(s => new Objective(0, 0, "", s.Territory, s.Position, s.Kind,
            s.Confidence, "", Marked: true, AllRequired: s.AllRequired, RoamingHunt: true, Drop: s.Drop,
            SearchRadius: s.SearchRadius)).ToArray();
        var run = new Expedition { CrossZones = true };
        var quest = new QuestEntry(66264, "", 1);
        run.Start(quest, 1, 128, RouteMode.Continuous, 0);
        Check(run.Tick(quest, 1, false, 128, Vector3.UnitX, goals, 1000).Intent == Intent.Travel &&
            run.Locked?.Drop == goals[0].Drop, "外区两个任务圈可派发同一地图的行程");
        var second = goals[1];
        var ground = new Vector3(-72.71146f, 4.125211f, -50.711468f);
        Check(!Expedition.Same(goals[0] with { Position = second.Position }, second) &&
              Expedition.Choose(goals, 153, ground) == second, "同坐标不同掉落组不串用，进入目标地图按当前位置选圈");
        var local = new Expedition();
        local.Start(quest, 1, 153, RouteMode.Continuous, 0);
        Check(local.Tick(quest, 1, false, 153, ground, goals, 1000, onHuntGround: true).Intent == Intent.Wait &&
              local.State == Journey.AwaitProgress && local.Locked?.Drop == second.Drop,
            "实际已进入搜索区时交给现场搜索，不追入地下中心");
        local.ObserveHuntContact(second, 1200);
        Check(local.Tick(quest, 1, false, 153, ground, goals, 1300, onHuntGround: true).Intent == Intent.Travel &&
              local.Tick(quest, 1, false, 153, ground, goals, 1950, onHuntGround: true).Intent == Intent.Wait,
            "发现远处真实目标时接近，失去现场依据后恢复搜索");
        Check(!Expedition.AtSearchArea(second with { Kind = GoalKind.Talk, DataId = 123 }, 153, ground) &&
              !Expedition.AtSearchArea(second with { RoamingHunt = false }, 153, ground) &&
              !Expedition.AtSearchArea(second, 153, ground + Vector3.UnitX * 24) &&
              !Expedition.AtSearchArea(second, 153, ground - Vector3.UnitY * 30),
            "普通 NPC、精确触发区、超出中心范围和过低楼层保持原判定");
        var unknown = goals.Select(g => g with { Kind = GoalKind.Unknown, Drop = null,
            AllRequired = false, RoamingHunt = false, Confidence = 75 }).ToArray();
        var travel = new Expedition { CrossZones = true };
        Check(travel.ForMode(RouteMode.Continuous, unknown, 128, ground) != null &&
              travel.ForMode(RouteMode.Continuous, [unknown[0], unknown[1] with { Territory = 150 }], 128, ground) == null &&
              travel.ForMode(RouteMode.Continuous, [unknown[0], unknown[1] with { Marked = false }], 128, ground) == null,
            "多个已标记搜索区只在同一外区时共同授权带路");

        PathfinderProgress watch = default;
        for (int i = 0; i <= 6000; i += 500)
            Check(watch.Observe(ground, second.Position, i, true) == RouteStall.None, "短时待机不判停滞");
        Check(watch.Observe(ground, second.Position, 6500, false) == RouteStall.None &&
              watch.Observe(ground, second.Position, 7000, true) == RouteStall.None,
            "换区、读条和过场停止计时");
        RouteStall stall = default;
        for (int i = 7500; i <= 14000; i += 500)
            stall = watch.Observe(ground, second.Position, i, true);
        Check(stall == RouteStall.Stationary &&
              watch.Observe(ground + Vector3.UnitX, second.Position, 14500, true) == RouteStall.None &&
              watch.Observe(ground, second.Position, 20000, true) == RouteStall.None,
            "真实停滞触发切换，移动或长期没有位置采样后重新计时");
        watch = default;
        for (int i = 0; i <= 10000; i += 500)
            stall = watch.Observe(ground + Vector3.UnitX * ((i / 500) % 2), ground + 100 * Vector3.UnitY, i, true);
        Check(stall == RouteStall.Circling, "长时间原地折返也切到备用路线");
    }
}
