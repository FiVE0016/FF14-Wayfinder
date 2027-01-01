using static Wayfinder.ProcurementPolicy;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void PurchaseScope()
    {
        Check(!AllowVisitBackup(false, true, false, false, false, false) &&
            AllowVisitBackup(true, true, false, false, false, false), "大水晶未失败时不切换，确认失败后可委托探路者");
        Check(!AllowVisitBackup(true, false, false, false, false, false) &&
            !AllowVisitBackup(true, true, true, false, false, false), "限制费用或已经尝试探路者时不循环切换");
        Check(!AllowVisitBackup(true, true, false, true, false, false) &&
            !AllowVisitBackup(true, true, false, false, true, false) &&
            !AllowVisitBackup(true, true, false, false, false, true), "跨服已提交、排队或有未明交通回执时不重复委托");
        Check(InScope(1042, 1177, 101, 101, 5, true) && !InScope(1042, 1177, 101, 101, 5, false),
            "跨大区开关只扩展国服互通池");
        Check(!InScope(1042, 1177, 101, 102, 5, true) && !InScope(1042, 1177, 101, 101, 1, true),
            "不可互通的中心和非国服仍排除");
        Check(SameDistrict(1042, 1175) && SameDistrict(1177, 1178) && SameDistrict(1177, 1177),
            "出发服和同大区有效服务器");
        Check(!SameDistrict(1042, 1177) && !SameDistrict(1042, 1192) && !SameDistrict(1170, 1042),
            "即使共用匹配中心也不跨命名大区采购");
        Check(!SameDistrict(0, 0) && !SameDistrict(33330, 33331), "未知大区间不跨服");
        var quest = new QuestEntry(66124, "中间交付", 2);
        var npc = new Objective(1001005, 300, "交付人", 129, new(3,2,1), GoalKind.Talk, 100, "交付", true);
        var run = new Expedition();
        run.Start(quest, 1, 129, RouteMode.Continuous, 0);
        Decision Tick(long t) => run.Tick(quest, 1, false, 129, npc.Position, [npc], t);
        Tick(500);
        Check(Tick(1000).Intent == Intent.Use, "中间交付可以与指定对象交互");
        run.MarkRequested(1100);
        run.ObserveResponse();
        run.AfterDialogue(9000, true, npc.DataId);
        Check(run.WaitingToReopen(12999) && !run.WaitingToReopen(13000) && !run.ReceiptPending,
            "中间阶段仅按已核实交付人重开");
    }

    private static void ProcurementChecks()
    {
        var lots = ReadQuotes(123, """
            {"itemID":123,"listings":[
              {"worldID":1010,"pricePerUnit":100,"quantity":2,"tax":10,"hq":true},
              {"worldID":1011,"pricePerUnit":11,"quantity":5,"tax":2,"hq":false},
              {"worldID":1012,"pricePerUnit":60,"quantity":1,"tax":3,"hq":false},
              {"worldID":0,"pricePerUnit":1,"quantity":1,"tax":0,"hq":false}]}
            """u8.ToArray());
        Check(lots.Length == 3 && lots[0].Total == 210, "只取有效挂牌，含税合计");
        Check(Cheapest(2, false, 0, 1, lots, 1010) == null, "未设上限不购买");
        Check(Cheapest(0, false, 999, 1, lots, 1010) == null, "库存足够不购买");
        Check(Cheapest(2, true, 104, 1, lots, 1011) == null &&
            Cheapest(2, true, 105, 1, lots, 1011) is { Cost: 210, First.World: 1010 }, "跨服HQ税后上限含等号");
        Check(Cheapest(2, false, 200, 80, lots, 1010) is { Cost: 143, First.World: 1012 },
            "不足整组时允许商店补足，排除超量整组与重复使用");
        Check(Cheapest(2, false, 200, 60, lots, 1010) is { Cost: 120, First.World: 0 }, "金币商店胜出");
        Check(Cheapest(3, false, 200, 0, lots, 1010)?.Cost == 273 &&
            ForQuality(3, null, true, 200, 0, lots, 1010) == null, "同品质一次交付禁止混买");
        Check(ForQuality(2, false, true, 200, 120, lots, 1010)?.Cost == 183 &&
            ForQuality(2, true, true, 200, 120, lots, 1010)?.Cost == 210, "按已有品质确定补货");
        Check(Cheapest(4, false, 200, 0, lots, 1010) == null, "不足缺口不启动交易");
        Check(Cheapest(1, false, 90, 0, [new(1011, 1, 55, false), new(1010, 1, 55, true)], 1010)
            is { First.World: 1010 }, "同价优先当前服务器");
        Check(!new Quote(1010, 2, 201, false).Within(2, 100, false), "含税不足一金币的超限仍拒绝");
        var queue = new AcceptedBatch(1, [new(66001,"暂放",1), new(66002,"重试",1), new(66003,"完成",1)], false);
        queue.Finish(false, skipRetry: true);
        queue.Finish(false);
        queue.Finish(true);
        Check(queue.Completed == 1 && queue.RetryDeferred() && queue.Current.Id == 66002, "超限任务不进入自动重试");
        queue.Finish(true);
        Check(queue.Completed == 2 && !queue.RetryDeferred() && queue.Deferred.SequenceEqual([66001u]), "不误报暂放为完成");
        var sweep = new MapSweep(1, 129);
        sweep.Shelve(66001);
        sweep.EndRound([66001u], [66001u]);
        Check(!sweep.CanRetry && !sweep.Revisit([], [new(66001,"暂放",1)], _ => false, 60000), "按地图扫描不循环采购");
        var quest = new QuestEntry(66123, "交付", 255);
        var npc = new Objective(1001005, 300, "交付人", 129, new(3,2,1), GoalKind.TurnIn, 100, "交付", true);
        var run = new Expedition();
        run.Start(quest, 1, 129, RouteMode.Continuous, 0);
        run.ShoppingLeg(npc with { Territory = 131, Kind = GoalKind.Visit });
        run.ReturnFromShopping(131, 100);
        Check(run.Current(quest,1) && run.Steps == 0 && run.State == Journey.Planning && run.Locked == null,
            "跨区采购不计作任务进度");
        run.ReturnFromShopping(129, 200);
        Decision Tick(long t) => run.Tick(quest, 1, false, 129, npc.Position, [npc], t);
        long start = 1000;
        foreach (var seconds in new[] { 4, 8, 20 })
        {
            Tick(start);
            Check(Tick(start + 500).Intent == Intent.Use, "预定重试恢复交付");
            run.MarkRequested(start + 500);
            run.ObserveResponse();
            var closed = start + 16000;
            run.AfterDialogue(closed, true);
            for (var second = 0; second < seconds; ++second)
                Check(!queue.Stalled(closed + second * 1000, 0, !run.WaitingToReopen(closed + second * 1000)),
                    "交付退避不能算批量空闲");
            start = closed + seconds * 1000;
        }
        Check(!run.DeliveryAttemptsExhausted && !run.WaitingToReopen(start), "20 秒后还有一次交付机会");
    }
}
