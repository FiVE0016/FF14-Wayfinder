using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void AdaptiveRouteChecks()
    {
        var scope = new RecoveryPolicy.Scope(11, 71, false, 0);
        var origin = new Vector3(10, 5, 15);
        var marker = new Objective(0, 0, "", 130, new(70, 5, 15), GoalKind.Unknown, 75, "", Marked: true);
        var plan = new GroundApproach(scope, marker, origin, 100);
        var first = plan.Next(origin, p => p, _ => 0);
        var second = plan.Next(origin, p => p, _ => 0);
        Check(first?.Tactic == GroundApproach.AroundPlayer && second?.Tactic == GroundApproach.NearTarget &&
            first?.Position != second?.Position && plan.Next(origin, p => p, _ => 0) == null,
            "远处地面受阻时优先绕开角色附近再换目标侧翼，两处都用过不重复");
        Check(plan.Matches(scope, marker) && !plan.Matches(scope with { Step = 1 }, marker) &&
            !plan.Matches(scope with { Issuer = true }, marker) &&
            !plan.Matches(scope, marker with { Position = new(74, 5, 15) }) &&
            !plan.Matches(scope, marker with { Probe = true }) && !plan.Recent(120100),
            "地面绕行按任务、阶段、接取和地点隔离，不复用过期方案");
        var learned = new GroundApproach(scope, marker, origin, 200);
        Check(learned.Next(origin, p => p, name => name == GroundApproach.NearTarget ? 4 : 0)?.Tactic ==
            GroundApproach.NearTarget, "历史有效的目标侧翼可以优先");
        Check(learned.Next(new(68, 5, 19), p => p, _ => 0)?.Tactic == GroundApproach.NearTarget,
            "已抵达目标侧翼后，不返回原出发地尝试绕行");
        var raised = marker with { Position = new(70, 10, 15) };
        var stacked = new GroundApproach(scope, raised, origin, 300);
        Check(stacked.Next(origin, p => p, _ => 0) is { Tactic: GroundApproach.SameFloor, Position.Y: 5 } &&
            raised.Position.Y == 10, "标记有高差时可以核实同层接近点，不能修改原目标高度");
        var live = new GroundApproach(scope, raised with { DataId = 12, ObjectId = 13, Kind = GoalKind.Talk }, origin, 400);
        Check(live.Next(origin, p => p, _ => 0)?.Tactic != GroundApproach.SameFloor,
            "现场交互对象不能按区域标记覆盖高度");
        var missing = new GroundApproach(scope, marker, origin, 500);
        Check(missing.Next(origin, _ => null, _ => 0) == null &&
            missing.Next(origin, p => p + Vector3.UnitY * 5, _ => 0) == null &&
            missing.Next(origin, _ => origin, _ => 0) == null &&
            new GroundApproach(scope, marker with { Probe = true }, origin, 500).Next(origin, p => p, _ => 0) == null,
            "投影缺失、错层、近身或探索点均不得生成额外绕行");
    }
}
