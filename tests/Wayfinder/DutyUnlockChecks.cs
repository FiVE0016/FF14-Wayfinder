using Lumina;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void DutyUnlockChecks(GameData game)
    {
        var rows = game.Excel.GetSheet<OpenContent>();
        var instances = game.Excel.GetSheet<InstanceContent>();
        var scripts = game.Excel.GetSheet<CustomTalk>();
        var npcs = game.Excel.GetSheet<ENpcBase>();
        var catalog = new DutyUnlockCatalog(rows, id => instances.GetRowOrDefault(id));
        // Independent fixtures. Each row names one handler and its source, not a fixed menu index.
        (uint Group, uint Event, uint Source)[] fixtures =
        [
            (2, 721518, 1030390), (3, 721519, 1031365), (4, 721549, 1022622),
            (5, 721552, 1032764), (6, 721563, 1032902), (7, 721565, 2008488),
            (8, 721624, 1040956), (9, 721628, 1041257), (10, 721686, 1043775),
            (11, 721747, 1050467), (12, 721793, 1048548),
        ];
        HashSet<uint> covered = [];
        foreach (var (group, eventId, source) in fixtures)
        {
            if (source < 2000000)
                Check(npcs.GetRow(source).ENpcData.ToArray().Any(link => link.RowId == eventId),
                    $"解锁事件 {eventId} 属于现场 NPC");
            else
            {
                var array = game.Excel.GetSheet<EObj>().GetRow(source).Data.RowId;
                Check(array == 853562 && game.Excel.GetSheet<ArrayEventHandler>().GetRow(array)
                    .Data.ToArray().Any(link => link.RowId == eventId), "欧米茄终端由场景物件经数组事件关联");
            }

            var expected = rows.GetRow(group).OpenContentData.ToArray().Where(x => x.Content.RowId != 0).ToArray();
            var options = catalog.For(scripts.GetRow(eventId));
            Check(options.Length == expected.Length && options.Length > 0, $"事件 {eventId} 关联完整的解锁候选组");
            foreach (var candidate in expected)
            {
                var finder = candidate.Content.Value;
                var label = candidate.CandidateName.Value.Name.ToString();
                var match = new DutyOption(group, finder.RowId, finder.Content.RowId, label, finder.Name.ToString());
                Check(covered.Add(finder.RowId) && options.Count(x => x == match) == 1,
                    $"副本 {finder.RowId} 使用对应的候选标题、任务搜索器与实例编号");
                Check(DutyUnlockCatalog.Pick(options, ["取消", label], 0,
                    id => id == match.Instance ? false : null, out var picked) == 1 && picked == match,
                    $"副本 {finder.RowId} 按现场文本定位，使用实例编号查询解锁状态");
                Check(DutyUnlockCatalog.Pick(options, [label, "取消"], 1, _ => false, out _) == -1 &&
                    DutyUnlockCatalog.Pick(options, [label], 0, _ => true, out _) == -1 &&
                    DutyUnlockCatalog.Pick(options, [label], 0, _ => null, out _) == -1,
                    $"副本 {finder.RowId} 跳过禁用、已解锁与状态不明的入口");
            }
        }
        Check(covered.Count >= 57, "覆盖国服大型任务、讨伐、绝境、异闻与诛灭战等解锁菜单");

        foreach (var unrelated in new uint[] { 721033, 721034, 721755 })
            Check(catalog.For(scripts.GetRow(unrelated)).Length == 0,
                "动作、变身参数与副本编号相同，仍不属于开放事件");
        var singer = catalog.For(scripts.GetRow(721793)).OrderBy(x => x.Finder).ToArray();
        Check(singer.Length >= 11 && DutyUnlockCatalog.Pick(singer, singer.Select(x => x.Label).ToArray(),
            (1u << 10) - 1, _ => false, out var high) == 10 && high == singer[10],
            "十一项菜单的禁用位不截断到八位");

        var interviews = catalog.For(scripts.GetRow(721747));
        var heavy = interviews.Single(x => x.Finder == 1069);
        var light = interviews.Single(x => x.Finder == 986);
        var middle = interviews.Single(x => x.Finder == 1020);
        Check(heavy.Instance == 30155 && heavy.Label == "接受关于“重量级”的采访" &&
            !interviews.Any(x => x.Finder == 1068 || x.Instance == 30154),
            "重量级采访使用零式首层入口，普通首层是不同的副本");
        string[] menu = [middle.Label, light.Label, heavy.Label, "对话", "取消"];
        Check(DutyUnlockCatalog.Pick(interviews, menu, 0, _ => false, out var first) == 0 && first == middle,
            "多个解锁入口按可用菜单顺序选择");
        Check(DutyUnlockCatalog.Pick(interviews, menu, 1, id => id == light.Instance, out var next) == 2 && next == heavy,
            "前一项禁用且轻量级已开启，继续选择重量级");
        Check(DutyUnlockCatalog.Pick(interviews, ["对话", "取消"], 0, _ => false, out _) == -1 &&
            DutyUnlockCatalog.Pick(interviews, [heavy.Duty, "重量级", heavy.Label + "？"], 0, _ => false, out _) == -1 &&
            DutyUnlockCatalog.Pick(interviews, ["想象力？", "重构？"], 0, _ => false, out _) == -1,
            "普通对话、取消、近似标题和采访中的剧情回复均不是开启入口");
        Check(DutyUnlockCatalog.Pick(interviews, [heavy.Label, heavy.Label], 0, _ => false, out _) == -1 &&
            DutyUnlockCatalog.Pick([heavy, middle with { Label = heavy.Label }], [heavy.Label], 0,
                _ => false, out _) == -1, "重复菜单项或记录同名歧义不提交");
        Check(DutyUnlockCatalog.Pick(catalog.For(scripts.GetRow(721628)), [heavy.Label], 0,
            _ => false, out _) == -1, "其他解锁事件不能借用加布罗的菜单");

        var run = new DutyUnlockRun();
        DutyUnlockRun.Key owner = new(1, 1186, 2, 1050467, 721747);
        Check(!run.Stable(owner, light.Instance, 7, 100) && !run.Stable(owner, light.Instance, 7, 949) &&
            run.Stable(owner, light.Instance, 7, 950), "显示稳定后才允许选择");
        Check(!run.Stable(owner, light.Instance, 8, 1000) && !run.Stable(owner, heavy.Instance, 8, 1850),
            "菜单内容或将选副本变化时重新等待");
        run.Pause();
        Check(!run.Stable(owner, heavy.Instance, 8, 2800) && run.Stable(owner, heavy.Instance, 8, 3650),
            "暂停后不能继承先前的稳定时间");
        Check(run.Begin(owner, heavy, true, 3650) && !run.Begin(owner, light, true, 3700) &&
            !run.Observe(light.Instance, true, 3800) && !run.Observe(heavy.Finder, true, 3900) &&
            !run.Observe(heavy.Instance, null, 4000) && !run.Observe(heavy.Instance, false, 4100) &&
            !run.Reopen(false, 5400), "只有原实例的开启回执才能完成一次解锁");
        Check(run.Observe(heavy.Instance, true, 5500) && run.Sent(heavy.Instance) &&
            !run.Observe(heavy.Instance, true, 5800) && !run.Reopen(true, 6200),
            "同一解锁只记一次，未退出采访时不重开");
        Check(!run.Reopen(false, 6300) && !run.Reopen(true, 7300) && !run.Reopen(false, 7400) &&
            !run.Reopen(false, 8349) && run.Reopen(false, 8350) && !run.Reopen(false, 10000),
            "没有事件占用且菜单曾有其他待开项目才允许重新交互一次");
        Check(!run.Begin(owner, heavy, false, 10100) && !run.Begin(owner with { Actor = 3 }, light, true, 10200) &&
            run.Begin(owner, light, false, 10300) && run.Observe(light.Instance, true, 11000) &&
            !run.Reopen(false, 12000) && !run.Reopen(false, 14000), "不重复开启、不转向他人，最后一项后不再重开");
        run.Reset();
        Check(!run.Active && !run.Sent(heavy.Instance) && run.Begin(owner, heavy, true, 15000) &&
            run.Expired(195001), "重置清空进度，超时无回执应结束等待");
    }
}
