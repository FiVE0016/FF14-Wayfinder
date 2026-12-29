using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Routes()
    {
        var distant = new AetheryteQuote(9, 0, 130, new(500, 0, 500), 5, "远", 129, 42);
        var close = distant with { Id = 15, Position = new(1, 0, 0), Cost = 100 };
        var free = distant with { Id = 16, Cost = 0 };
        var target = new Objective(1000001, 0, "对话", 130, new(1, 180, 1), GoalKind.Talk, 90, "");
        AetheryteQuote[] quotes = [distant, close, free with { Territory = 131 }, distant with { Cost = 0, Origin = 130 }];
        Check(DirectRoute.Select(quotes, target, FareMode.FreeOnly) == null, "禁止付费拒绝所有付费点和错误区域");
        Check(DirectRoute.Select(quotes, target, FareMode.Fastest) == close, "直达按平面距离估算");
        Check(DirectRoute.Select(quotes, target, FareMode.Cheapest) == distant, "优先低费用");
        Check(DirectRoute.Select([..quotes, free], target, FareMode.Cheapest) == free, "免费优先");
        Check(DirectRoute.Select([..quotes, free], target, FareMode.FreeOnly) == free, "零金币直达");
        Check(DirectRoute.Select(quotes, target, (FareMode)999) == null, "非法策略不允许收费");
        Check(DirectRoute.Select(quotes, target with { Position = new(float.NaN) }, FareMode.Fastest) == null, "无效坐标不传送");
        Check(DirectRoute.Select([], target, FareMode.Cheapest) == null, "空报价不传送");
        var zero = free with { Position = Vector3.Zero };
        Check(DirectRoute.Select([zero, free], target, FareMode.FreeOnly) == zero, "合法零点水晶参与排名");
    }
}
