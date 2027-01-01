using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void DutyShelving(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var areas = game.Excel.GetSheet<TerritoryType>();
        bool Duty(QuestEntry item) => QuestReader.RequiresDuty(quests.GetRow(item.Id), item.Sequence,
            levels, areas, name => game.Excel.GetSheet<RawRow>(null, name));
        QuestEntry[] entries = [new(69703, "副本甲", 2), new(68793, "副本乙", 1), new(66264, "野外", 4)];
        Check(Duty(entries[0]) && Duty(entries[1]) && !Duty(entries[2]), "只标记当前阶段明确要求进本的任务");

        var dutyArea = areas.First(t => t.RowId is > 0 and <= ushort.MaxValue && t.ContentFinderCondition.RowId != 0);
        var target = new Objective(0, 0, "", (ushort)dutyArea.RowId, new(1, 2, 3), GoalKind.Visit, 80, "");
        Check(QuestReader.OnlyDutyTargets(areas, [target]) &&
              !QuestReader.OnlyDutyTargets(areas, [target, target with { Territory = 153 }]) &&
              !QuestReader.OnlyDutyTargets(areas, [target, target with { Territory = 0 }]) &&
              !QuestReader.OnlyDutyTargets(areas, []), "混合地点或未核实地点不能整轮排除");

        var queue = new AcceptedBatch(1, entries, false);
        var sweep = new MapSweep(1, 153);
        while (!queue.Done)
        {
            var item = queue.Current;
            var shelve = Duty(item);
            if (shelve) sweep.Shelve(item.Id);
            queue.Finish(false, skipRetry: shelve);
        }
        sweep.EndRound(entries.Select(item => item.Id), [.. queue.Deferred], 1000, entries);
        Check(queue.RetryDeferred() && queue.Current == entries[2] && queue.Completed == 0,
            "列表内普通暂时失败仍能重试");
        queue.Finish(true);
        Check(queue.Done && !queue.RetryDeferred() && queue.Completed == 1 && queue.Deferred.Count == 2,
            "剩余仅副本时结束列表，不把暂放计为完成");
        Check(sweep.CanRetry && sweep.Revisit([], entries, _ => false, 20000) &&
              sweep.Accepted([], entries).SequenceEqual([entries[2]]), "地图仅重试可推进的野外任务");
        sweep.EndRound([entries[2].Id], [], 21000, entries);
        Check(!sweep.CanRetry && sweep.Completed == 1 && sweep.Deferred == 2, "地图仅剩副本时不再空转");
        var later = new QuestEntry(70500, "阶段变化", 1);
        var fresh = new AcceptedBatch(1, [later with { Sequence = 2 }], false);
        Check(Duty(later) && !Duty(fresh.Current), "新批次重新读取阶段，不按任务编号永久排除");
    }
}
