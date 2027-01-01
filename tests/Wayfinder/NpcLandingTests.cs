using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void NpcLandingTests()
    {
        var scope = new RecoveryPolicy.Scope(8, 66275, false, 1);
        var player = new Vector3(-152.03864f, 4.6812325f, 41.437317f);
        var npc = new Objective(1000100, 201, "甲", 153, new(-151.72046f, 18.631226f, 39.53601f),
            GoalKind.Talk, 100, "现场对象");
        var other = npc with { DataId = 1000101, ObjectId = 202, Name = "乙", Territory = 130,
            Position = new(70, 6, -12) };
        Check(NpcLanding.Applies(npc) && NpcLanding.Applies(other) &&
            NpcLanding.Applies(npc with { Kind = GoalKind.TurnIn }) && !NpcLanding.Applies(npc with { Probe = true }) &&
            !NpcLanding.Applies(npc with { DataId = 0, ObjectId = 0, Kind = GoalKind.Visit, Marked = true }) &&
            !NpcLanding.Applies(npc with { Kind = GoalKind.Fight }), "适用于不同现场 NPC，不接管地标和战斗目标");
        var plan = new NpcLanding(scope, npc);
        Check(plan.Matches(scope, npc) && !plan.Matches(scope with { Step = 2 }, npc) &&
            !plan.Matches(scope with { Quest = 66278 }, npc) && !plan.Matches(scope with { Actor = 9 }, npc) &&
            !plan.Matches(scope, npc with { Marker = 1 }) &&
            !plan.Matches(scope, npc with { Position = npc.Position + Vector3.UnitY * 4 }) &&
            !plan.Matches(scope, npc with { ObjectId = 202 }) && !plan.Matches(scope, npc with { DataId = 1000101 }),
            "同名同坐标也不跨阶段、任务、角色、对象或 NPC 类型复用落点");

        static Vector3? Flat(Vector3 point, Vector3 actor) => point with { Y = actor.Y };
        static bool Find(NpcLanding landing, Vector3 from, Func<Vector3, Vector3, Vector3?> probe)
        {
            for (int frame = 0; frame < 128 && !landing.Exhausted; ++frame)
            {
                int samples = 0;
                if (landing.Select(from, (point, actor) =>
                {
                    if (++samples > 4) throw new InvalidOperationException("单次筛选探测超过四次");
                    return probe(point, actor);
                })) return true;
            }
            if (!landing.Exhausted) throw new InvalidOperationException("候选反复探测仍未结束");
            return false;
        }

        var calls = 0;
        bool validHeight = true;
        Check(Find(plan, player, (point, actor) =>
        {
            validHeight &= actor == npc.Position && Math.Abs(point.Y - actor.Y) < .01f;
            return ++calls <= 4 ? null : Flat(point, actor);
        }) && calls > 4 && validHeight, "首轮探测没有支撑时，下一轮仍按 NPC 标高继续寻找");
        var floor = plan.Floor ?? throw new InvalidOperationException("已选定却缺少落脚点");
        var tolerance = NpcLanding.Tolerance;
        Check(floor.Y == npc.Position.Y && plan.Aim.Y > floor.Y && tolerance is > 0 and < 1 &&
            plan.Aim.X == floor.X && plan.Aim.Z == floor.Z, "66275 从低层飞向已核实落点上方，保留亚米级对准");
        Check(!plan.Aligned(player, Flat) && !plan.Reached(player, true),
            "水平已接近但低约十四米，不能在原地降落或确认抵达");
        Check(plan.Aligned(plan.Aim, Flat) && !plan.Aligned(plan.Aim, (_, _) => null) &&
            !plan.Aligned(plan.Aim, (p, _) => p with { Y = player.Y }),
            "悬停后重新测脚下，失去支撑或落在低层不允许降落");
        var drift = plan.Aim + Vector3.UnitX * .4f;
        Check(plan.Aligned(drift, Flat) &&
            !plan.Aligned(drift, (p, _) => Math.Abs(p.X - floor.X) < .1f ? floor : null) &&
            !plan.Aligned(drift, (_, _) => floor), "悬停有漂移时复核真实脚下，不能拿预选点的支撑代替");
        Check(!plan.Reached(floor, false) && plan.Reached(floor, true),
            "同层仍不能交互时不把落脚当作任务接近成功");
        plan.Reject(player);
        Check(plan.Failures == 1 && plan.Floor == null && Find(plan, player, Flat) && plan.Floor != floor &&
            Vector2.Distance(new(player.X, player.Z), new(plan.Aim.X, plan.Aim.Z)) >= 1f,
            "实际落回原层后排除失败点重新选位");
        var blocked = plan.Floor!.Value;
        plan.Reject(blocked);
        Check(Find(plan, blocked, Flat) && plan.Floor != blocked && plan.Floor != floor,
            "同层不能交互时更换落点，避免回到之前的失败位置");

        var missing = new NpcLanding(scope, npc);
        Check(!Find(missing, player, (_, _) => null) && missing.Floor == null && missing.Exhausted &&
            !missing.Select(player, Flat), "无地面证据时有限探测，耗尽后不复活旧计划");
        var wrong = new NpcLanding(scope, npc);
        Check(!Find(wrong, player, (p, _) => p with { Y = player.Y }) && wrong.Floor == null,
            "候选下方只有其他楼层，不使用该地面高度替代 NPC 标高");

        var second = new NpcLanding(scope with { Quest = 70001 }, other);
        var from = other.Position - Vector3.UnitY * 9;
        var rejected = new HashSet<Vector3>();
        while (rejected.Count < 128 && Find(second, from, Flat))
        {
            var next = second.Floor!.Value;
            if (next.Y != other.Position.Y || !rejected.Add(next))
                throw new InvalidOperationException("另一区域落点错误或重复尝试同一位置");
            second.Reject(next);
        }
        Check(rejected.Count > 1 && second.Exhausted && second.Floor == null,
            "另一任务和区域的 NPC 也会逐个换位，全部失败后结束本轮选点");
    }
}
