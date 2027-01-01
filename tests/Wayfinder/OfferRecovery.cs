namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void OfferRecovery()
    {
        var first = new CatalogQuest(70171, "山的另一边", 123, 5, 1234567, "发放人",
            new(1, 2, 3), false, false, false, true, "", "");
        var other = first with { Id = 70172, Name = "第二个任务" };
        var point = new Objective(first.Issuer, 17, first.IssuerName, first.Territory, first.Position, GoalKind.Talk, 90, "");
        var menu = new OfferMenu("SelectIconString", ["\uE031 山的另一边", "第二个任务", "山的另一边续篇", "交谈", "取消"], 0, 21, "测试");
        Check(menu.Match(first.Name, out _) == 0 && menu.Match(other.Name, out _) == 1 &&
              menu.Match("山的", out _) == -1, "带图标任务按完整标题选择，保留原始行号");
        Check((menu with { Disabled = 2 }).Match(other.Name, out _) == -1 &&
              (menu with { Labels = [other.Name, other.Name] }).Match(other.Name, out _) == -1,
              "禁用行和重名行不误选");
        var step = new OfferSession(other, point, 0, [first, other]);
        var detail = step.MenuSummary(menu);
        Check(detail.Contains("2.第二个任务") && detail.Contains("5.取消") && !detail.Contains("续篇"),
              "回放只保留已知任务和菜单操作");
        Check(!step.Ready("menu", menu.Hash, 100) && !step.Ready("menu", 22, 650) &&
              step.Ready("menu", 22, 1200), "菜单重排后重新等待稳定");
        step.Sent(OfferAction.Selected, 22, 1200);
        Check(!step.Ready("menu", 22, 2000) && step.Matches("\uE0BE 第二个任务", 0) &&
              !step.Matches(other.Name, first.Id), "不重复提交选项，接取前复核窗口和事件");
        bool timedOut = false;
        for (int tick = 1300; tick <= 13100; tick += 100)
        {
            step.Wait("等待菜单消失", menu.Window, detail);
            timedOut |= step.Stalled(tick, false);
        }
        Check(!timedOut && step.Stalled(13200, false), "常驻菜单不能刷新进度计时");
        step.Sent(OfferAction.Advanced, 1, 13300);
        Check(!step.Stalled(13400, false) && !step.Stalled(40000, false) &&
              !step.Stalled(41000, true) && step.WaitingMs == 100, "真正翻页重置，切换和阅读不计时");
        step.Sent(OfferAction.Accepted, 2, 42000);
        step.Yield();
        Check(!step.Ready("offer", 2, 44000) && step.Submitted, "已提交接取保留回执");
        var sweep = new MapSweep(1, first.Territory);
        CatalogQuest[] rows = [first, other];
        sweep.TryOffer(first.Id);
        Check(sweep.Defer(first.Id, 100) == 15000 && !sweep.Revisit(rows, [], _ => false, 15000) &&
              sweep.Next(rows, [], default, first.Territory) == other &&
              sweep.Revisit(rows, [], _ => false, 15100), "任务重试间隔内让其他任务先做");
        Check(sweep.Defer(first.Id, 15100) == 30000 && !sweep.Revisit(rows, [], _ => false, 30100) &&
              AcceptedBatch.RetryDelay(99) == 240000, "连续失败延长等待，保留后续复核");
        QuestEntry[] journal = [new(first.Id, first.Name, 1)];
        Check(sweep.Revisit(rows, journal, _ => false, 31000) &&
              sweep.Accepted(rows, journal) is [{ Sequence: 1 }], "迟到的登记优先于重试时间");
        sweep.Defer(other.Id, 32000, receipt: true);
        Check(!sweep.Revisit(rows, [], _ => false, 120000) && !sweep.TryOffer(other.Id) &&
              sweep.Revisit(rows, [new(other.Id, other.Name, 1)], _ => false, 121000),
              "迟到的回执只恢复执行，不重新接取");
    }
}
