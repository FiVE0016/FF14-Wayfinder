using System.Numerics;
using Wayfinder;

internal static class TransportTests
{
    internal static void Run(Action<bool, string> check)
    {
        TravelFares fast = new(FareMode.Fastest, true, true, false);
        TravelFares free = fast with { Requested = FareMode.FreeOnly };
        var source = new Vector3(102, 0, -551);
        var target = new Vector3(562, 1, 841);
        var boat = new TicketRoute(613, 613, source, target, 1024622, 131290, "", "酒杯岛",
            "要前往酒杯岛吗？交通费为30金币。", 30);
        var port = new TicketRoute(132, 148, new(32, 0, 70), new(23, -8, 84), 1000136, 2, "",
            "弯枝牧场", "", 5, Stand: 1179650, EndStand: 1179657, Minutes: 1);
        check(boat.Allowed(fast, 30) && !boat.Allowed(fast, 29), "足额票价和不足额");
        check(!boat.Allowed(fast, null) && !port.Allowed(fast, null), "收费前必须读到余额");
        check(!boat.Allowed(free, 5000) && !port.Allowed(free, 5000), "禁止付费同时排除驿站和渡船");
        check(!boat.Allowed(fast with { AutoPay = false }, 50), "关闭自动支付");
        check(!boat.Allowed(fast with { Unsettled = true }, 50), "原交易未结算时不重复提交");
        check((boat with { Cost = 0 }).Allowed(free, 0), "可通行零金币码头");
        check(boat.MatchesQuestion("要前往酒杯岛吗？\n交通费为30金币。"), "船票换行");
        check(!boat.MatchesQuestion("要前往酒杯岛吗？交通费为300金币。"), "船票变价");
        check(!boat.MatchesQuestion("要前往自凝岛吗？交通费为30金币。"), "同价反向船票");
        check(TicketRoute.DestinationName(boat.Question, boat.Cost) == boat.Destination, "从国服问题提取目的地");
        check(TicketRoute.DestinationName("要前往酒杯岛吗？", 30) == null, "付费问题漏价");
        check(TicketRoute.DestinationName("要前往酒杯岛吗？不收取任何交通费用。", 0) == "酒杯岛", "明确免费问题");
        check(TicketRoute.DestinationName("确定吗？", 0) == null, "拒绝无归属确认");
        check(port.Select(["取消", "使用陆行鸟运输", "听取陆行鸟运输的说明"], false) == 1, "运输入口不点说明");
        check(port.Select(["使用大隼房"], false) == 0 && port.Select(["使用阿马罗运输"], false) == 0 &&
            port.Select(["使用羊驼运输"], false) == 0, "扩展区域运输");
        check(port.Select(["林场水车", "弯枝牧场", "离开"], true) == 1, "目标站名");
        check(port.Select(["林场水车", "弯枝牧场 5金币/约1分", "离开"], true) == 1, "国服 Addon 102383 驿站条目");
        check(port.Select(["弯枝牧场 5金币/约2分"], true) < 0, "目的地时长不符");
        check(port.Select(["林场水车", "弯枝牧场", "弯枝牧场"], true) < 0, "重名停靠点不猜测");
        check(port.Select(["林场水车", "弯枝牧场（55金币）"], true) < 0, "菜单报价不符");
        check(port.MatchesQuestion("确定要前往此目的地吗？\n目的地：弯枝牧场\n运费：5金币\n所需时间：约1分"), "实际驿站确认格式");
        check(!port.MatchesQuestion("确定要前往此目的地吗？目的地：弯枝牧场运费：5金币所需时间：约2分"), "驿站时长冲突");
        TransportPolicy.Step leg = new(613, 613, source, target, 30, 15, boat);
        check(TransportPolicy.Plan([leg], 613, source, 613, target, FareMode.Fastest)?.First == leg, "同区岛屿选船");
        check(TransportPolicy.Plan([leg], 613, source, 613, target, FareMode.Cheapest) == null, "最低费用先尝试步行");
        check(TransportPolicy.Plan([leg], 613, source, 613, target, FareMode.Cheapest, true)?.Price == 30, "步行失败改用可支付航线");
        check(TransportPolicy.Plan([leg], 613, source, 613, target, FareMode.FreeOnly, true) == null, "禁止付费不可放宽");
        check(TransportPolicy.Plan([leg], 613, target, 613, target, FareMode.Fastest) == null, "已到岸不再次上船");
        TransportPolicy.Step exit = new(1, 132, source, port.Source, 0, 7, Gate: 987);
        TransportPolicy.Step bus = new(132, 148, port.Source, port.Arrival, 5, 72, port);
        TransportPolicy.Step walk = new(132, 148, new(800, 0, 800), port.Arrival, 0, 7, Gate: 986);
        check(TransportPolicy.Plan([exit, bus, walk], 1, source, 148, port.Arrival, FareMode.Fastest)
            is { Price: 5, Hops: 2, First.Gate: 987, UsesTicket: true }, "先走免费出口再接驿站");
        check(TransportPolicy.Plan([exit, bus with { Cost = 0 }], 1, source, 148, port.Arrival, FareMode.FreeOnly)
            is { Price: 0, First.Gate: 987, UsesTicket: true }, "免费 NPC 交通与纯步行分开核实");
        check(TransportPolicy.Plan([exit, bus, walk], 1, source, 148, port.Arrival, FareMode.Cheapest)
            is { Price: 0, Hops: 2, UsesTicket: false }, "优先免费出口");
        check(TransportPolicy.Plan([exit, bus], 148, port.Arrival, 1, source, FareMode.Fastest) == null, "不猜测反向线路");
        check(TransportPolicy.Plan([exit, bus], 1, source, 148, port.Arrival, FareMode.FreeOnly) == null,
            "中转不可夹带付费");
        var surface = new Vector3(100, 0, 130);
        var below = surface - Vector3.UnitY * 24;
        var pair = WaterPassage.Match(surface, below);
        check(pair != null && pair.Value.Under(below - Vector3.UnitY * 10) && !pair.Value.Under(surface),
            "成对水面与水下入口");
        check(WaterPassage.Match(surface, below + Vector3.UnitX) == null, "上下水层错位");
        check(WaterPassage.Match(surface, surface - Vector3.UnitY) == null, "浅水不强制潜水");
        check(WaterPassage.Match(surface, new(float.NaN, 0, 0)) == null, "非法碰撞坐标");
        check(pair!.Value.Ready(surface, false) && !pair.Value.Ready(below, false) &&
            pair.Value.Ready(below, true), "先核实所在水层和方向");
        check(WaterPassage.Search(surface).Distinct().Count() == 33, "附近水面候选去重");
    }
}
