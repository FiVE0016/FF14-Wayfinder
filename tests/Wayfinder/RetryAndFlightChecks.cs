using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void RetryAndFlightChecks()
    {
        var here = new Vector3(125, 10, 50);
        var away = here + Vector3.UnitZ * 800;
        var area = new Objective(0, 0, "", 10, here, GoalKind.Unknown, 75, "", true,
            SearchRadius: 90) { Marker = 23 };
        var search = new QuestSearch();
        Objective? Find(long at, bool floor) =>
            search.Next([area], here, at, p => floor ? p : null, _ => 0);
        Check(Find(1, false) == area, "首先核对搜索圈中心");
        search.Retire();
        var first = Find(2, true);
        search.Retire();
        Check(first is { Probe: true } && Find(3, false) == null && Find(60002, true) == null,
            "地形暂缺时不每帧重启搜索");
        var second = Find(60003, true);
        Check(second is { Probe: true } && second.Position != first!.Position &&
            second.Position != here && !Expedition.CanAct(second, 10), "下轮优先未查扇区，观察点不授权交互");
        search.Retire();
        Check(Find(60004, false) == null && Find(120004, false) == area, "更早的搜索位置仍能复核");
        var above = here + Vector3.UnitY * 6;
        Check(!search.ProjectCenter(area, above, _ => null) &&
            !search.ProjectCenter(area, above, _ => here) &&
            !search.ProjectCenter(area, above, _ => above + Vector3.UnitX) &&
            !search.ProjectCenter(area, away, _ => above) &&
            !search.ProjectCenter(area with { Kind = GoalKind.Fight }, above, _ => above) &&
            !search.ProjectCenter(area with { EventItemId = 2000300 }, above, _ => above) &&
            !search.ProjectCenter(area with { Search = [new(1000100, 0, GoalKind.Talk, here, true)] }, above, _ => above),
            "不修正无地面、偏移、未到场、战区、道具或已知异层布置");
        Check(search.ProjectCenter(area, above, _ => above) &&
            Find(120005, false) is { Probe: true } corrected && corrected.Position == above &&
            !Expedition.CanAct(corrected, 10), "可站地面高于区域中心时仍只做搜索");

        var box = new Objective(2000900, 222, "", 10, here, GoalKind.Interact, 90, "",
            true, true, true, EventItemId: 2000301);
        Check(NpcLanding.Applies(box) && !NpcLanding.Applies(box with { ProgressVerified = false }) &&
            !NpcLanding.Applies(box with { GateTo = 2 }) && !NpcLanding.Applies(box with { EventItemId = 0 }) &&
            NpcLanding.Applies(box with { EventItemId = 0, Discovered = true }), "仅已核实的场景物使用同层落点");
        var plan = new NpcLanding(new(10, 70000, false, 3), box);
        Check(plan.Select(above, (p, _) => p) && plan.Aligned(plan.Aim, (p, _) => p) &&
            !plan.Reached(here, false) && plan.Reached(here, true), "物件落点仍然依赖真实交互距离");

        var flight = new FlightRecovery();
        var moved = here + Vector3.UnitZ * 16;
        Check(!flight.Check(moved, away, 99, (_, _) => true), "正常地面行程不抢飞行");
        flight.Touchdown(here, 100);
        Check(!flight.Check(moved, away, 500, (_, _) => true) &&
            !flight.Check(here, away, 2100, (_, _) => true) &&
            !flight.Check(here - Vector3.UnitZ * 30, away, 2100, (_, _) => true) &&
            !flight.Check(moved, moved + Vector3.UnitZ * 42, 2100, (_, _) => true) &&
            !flight.Check(moved, away, 2100, (_, _) => false), "不在原地、反向、短途或上方受阻时起飞");
        Check(flight.Check(moved, away, 3300, (_, _) => true), "远程绕离原点后允许重新评估飞行");
        flight.Releasing();
        Check(flight.Pending && !flight.Check(moved, away, 3400, (_, _) => false),
            "释放地面导航后重新检查起飞空间");
        flight.Finish(true);
        flight.Touchdown(moved, 4000);
        Check(!flight.Check(moved + Vector3.UnitZ * 16, away, 7000, (_, _) => true) &&
            flight.Check(moved + Vector3.UnitZ * 27, away, 7000, (_, _) => true), "再次落地后要求更远的地面进展");
        flight.Finish(true);
        flight.Touchdown(moved, 7100);
        Check(!flight.Check(moved + Vector3.UnitZ * 50, away, 12000, (_, _) => true),
            "连续着陆保留地面行程，避免起降循环");

        var one = new QuestEntry(70001, "", 1);
        var two = new QuestEntry(70002, "", 1);
        var three = new QuestEntry(70003, "", 1);
        var queue = new AcceptedBatch(1, [one,two,three], false);
        void WaitAt(QuestEntry q, Vector3 point, Objective[] goals)
        {
            queue.Launched = true;
            queue.RememberWait(q, 1, 10, point, goals, false);
            queue.Finish(false);
        }
        WaitAt(one, away, []);
        WaitAt(two, here, []);
        WaitAt(three, here + Vector3.UnitX * 50, [box]);
        Check(queue.RetryDeferred() && queue.PreferRetry(10, here, _ => 1, _ => false) && queue.Current == two,
            "相同进度先复核附近任务");
        Check(queue.PreferRetry(10, here, _ => 1, id => id == box.DataId) && queue.Current == three,
            "现场对象出现优先复核");
        Check(queue.PreferRetry(10, here, id => id == one.Id ? 2UL : 1UL, _ => true) && queue.Current == one,
            "进度真正变化优先于旧的现场信息");
        queue.Launched = true;
        Check(!queue.PreferRetry(10, here, _ => 1, _ => true), "不在执行途中改派");
        queue.Finish(true);
        queue.Finish(false);
        queue.Finish(false, true);
        Check(queue.RetryDeferred() && queue.Total == 3 && queue.Completed == 1 && queue.Current == three,
            "只重排未执行后缀，已完成和本轮搁置的不复活");
    }
}
