using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Autonomy()
    {
        var first = new QuestEntry(66021, "", 1);
        var next = new QuestEntry(70316, "", 2);
        var here = new Vector3(1, 2, 3);
        var goal = new Objective(2001500, 421, "", 135, here, GoalKind.Interact, 90, "",
            AllRequired: true, ProgressVerified: true, EventItemId: 2000440);
        Check(Expedition.OwnsCharacter(7, 7, true, false) && !Expedition.OwnsCharacter(7, 0, true, false) &&
            !Expedition.OwnsCharacter(7, 8, true, false) && !Expedition.OwnsCharacter(0, 0, true, false) &&
            !Expedition.OwnsCharacter(7, 7, false, false) && !Expedition.OwnsCharacter(7, 7, true, true),
            "原角色未恢复前不得接管其他角色或空读状态");
        foreach (var mode in Enum.GetValues<RouteMode>())
        {
            var run = new Expedition();
            run.Start(first, 1, 135, mode, 0);
            run.Tick(null, 0, false, 135, here, [], 500);
            Check(run.NeedsRecovery && run.RestoreRequest() && run.Requested && run.Mode == mode &&
                run.State == Journey.Recovering && !run.RestoreRequest(), "任务暂时消失后仍记得模式并仅恢复一次");
            Check(!run.ResumeHeld(null, 0, 135, 12000, false) && !run.ResumeHeld(next, 1, 135, 13000, false) &&
                run.ResumeHeld(first, 1, 135, 14000, false), "必须核实原始任务，不用其他任务代替");
            if (mode == RouteMode.Lead)
            {
                run.Tick(first, 1, false, 135, here, [], 14500);
                run.Tick(first, 1, false, 135, here, [], 17000);
                Check(run.RestoreRequest() && run.ResumeHeld(first, 1, 135, 20000, false), "带路候选暂缺后恢复");
                run.Tick(first, 1, false, 135, here, [goal], 20500);
                Check(!run.Requested && !run.RestoreRequest(), "带到即结束，无交互");
                continue;
            }
            run.Tick(first, 1, false, 135, here, [goal], 14500);
            Check(run.Tick(first, 1, false, 135, here, [goal], 15000).Intent == Intent.Use, "原目标恢复后继续");
            run.MarkRequested(15000);
            run.MarkSubmitted();
            run.Hold(first.Id, mode, "临时战斗");
            Check(run.ResumeHeld(first, 1, 135, 16000, false) && run.ReceiptPending &&
                run.Tick(first, 1, false, 135, here, [goal], 20000).Intent == Intent.Wait &&
                run.Tick(first, 1, false, 135, here, [goal], 21000).Intent == Intent.Wait,
                "战斗中断保留道具回执，不向同一点重复提交");
            run.Tick(first, 2, false, 135, here, [], 22000);
            run.Tick(first, 2, false, 135, here, [], 22500);
            Check(run.Requested == (mode == RouteMode.Continuous) && !run.RestoreRequest(), "单步只走到一次确认进度");
            if (mode == RouteMode.Continuous)
            {
                run.Tick(null, 0, true, 135, here, [], 24000);
                Check(run.State == Journey.Complete && !run.Requested && !run.RestoreRequest(), "确认完成后不重跑");
            }
        }
        var task = new Expedition();
        task.Start(first, 1, 135, RouteMode.Continuous, 100);
        Check(task.BeginSceneLoad(true, 7, 200) &&
            !task.CheckSceneLoad(0, 0, null, 0, false, 80000) && task.RestoreRequest(), "剧情转场超时仍可恢复");
        task.Cancel("/wf stop");
        Check(!task.Active && !task.Requested && !task.RestoreRequest() &&
            !task.ResumeHeld(first, 2, 135, 90000, false) &&
            !task.CheckSceneLoad(7, 135, first, 2, false, 91000) &&
            task.Tick(first, 2, false, 135, here, [goal], 92000).Intent == Intent.Wait, "手动停止后迟到的日志和转场不会复活任务");

        var queue = new AcceptedBatch(7, [first, next], false);
        queue.Finish(false);
        queue.Finish(true);
        for (var i = 0; i < 8; ++i)
        {
            Check(queue.RetryDeferred() && queue.Current == first && queue.Completed == 1 && queue.Total == 2,
                "丢失日志和暂放可反复复核，完成项不回队");
            queue.Finish(i == 7);
        }
        Check(queue.Done && queue.Completed == 2 && !queue.RetryDeferred(), "批次所有任务明确结束");
        var sweep = new MapSweep(7, 135);
        var offer = new CatalogQuest(first.Id, "", 135, 1, 24, "", here, false, false, false, true, "", "");
        sweep.EndRound([first.Id, next.Id], [first.Id]);
        Check(!sweep.Revisit([offer], [], _ => false) && sweep.Deferred == 1 &&
            sweep.Next([offer], [], here, 135) == null, "已接项空读时不当成新任务重接");
        Check(sweep.Revisit([offer], [first], _ => false) && sweep.Accepted([offer], [first, next]).SequenceEqual([first]),
            "地图批次恢复原任务，已完成项不回队");
        sweep.EndRound([first.Id], [first.Id]);
        Check(!sweep.Revisit([], [], id => id == first.Id) && sweep.Completed == 2 && sweep.Deferred == 0,
            "玩家手动完成后退出暂放队列");
        var policy = new RecoveryPolicy();
        RecoveryPolicy.Scope a = new(7, first.Id, false, 1), b = new(7, next.Id, false, 1);
        policy.Hold(a, 100, "", true, false);
        policy.Released();
        policy.Hold(b, 200, "", true, false);
        Check(policy.AvoidCharge(a) && policy.AvoidCharge(b), "分别保护两个未确认收费回执");
        policy.Clear();
        Check(!policy.Pending && !policy.Ready(new(135, 1, 1, false), 90000, true), "清空后不自动恢复");
    }
}
