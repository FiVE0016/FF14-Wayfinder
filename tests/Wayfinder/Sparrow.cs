using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LocalToolkit;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    // Real WayNavigation and NavigationChannel, in-memory Dalamud endpoints.
    // No provider constructor, game input or live command channel is used.
    public class Endpoint : DispatchProxy
    {
        public Endpoint Channel => this;
        public Delegate? Func { get; set; }
        public Func<MethodInfo, object?[]?, object?>? Call;
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == "get_HasFunction" ? Func != null :
            method?.Name == "InvokeFunc" ? Func!.DynamicInvoke(args) : Call?.Invoke(method!, args);
    }

    private static void Sparrow()
    {
        var channels = new Dictionary<string, Endpoint>();
        var pi = DispatchProxy.Create<IDalamudPluginInterface, Endpoint>();
        ((Endpoint)pi).Call = (method, args) =>
        {
            if (method.Name == "GetPlugin")
            {
                var info = (Endpoint)DispatchProxy.Create(method.ReturnType, typeof(Endpoint));
                info.Call = (m, _) => m.Name switch { "get_IsLoaded" => true, "get_InternalName" => "Sparrow", _ => null };
                return info;
            }
            if (method.Name != "GetIpcSubscriber") return null;
            var key = (string)args![0]!;
            if (!channels.TryGetValue(key, out var value))
                channels[key] = value = (Endpoint)DispatchProxy.Create(method.ReturnType, typeof(Endpoint));
            return value;
        };
        uint zone = 130;
        using var nav = new WayNavigation(pi, DispatchProxy.Create<IPluginLog, Endpoint>())
            { Territory = () => zone, Diagnostics = () => false };
        void SimulateProviders(bool realm = false)
        {
            void Set(string field, object? value) => typeof(WayNavigation)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(nav, value);
            Set("dirty", 0);
            Set("nextScan", long.MaxValue);
            Set("sp", typeof(Program).Assembly);
            Set("mtr", realm ? typeof(Program).Assembly : null);
        }
        bool ready = true, foreign = false;
        int state = 0, stops = 0, nearest = 0, directs = 0;
        ulong token = 100;
        var moves = new List<(Vector3 Target, float Radius, int Mode)>();
        channels["Sparrow.Ready"].Func = () => ready;
        channels["Sparrow.Busy"].Func = () => foreign || state == 1;
        channels["Sparrow.Start"].Func = (Vector3 p, float t, int m) =>
        {
            moves.Add((p, t, m)); state = 1; return ++token;
        };
        channels["Sparrow.State"].Func = (ulong id) => id == token ? state : 0;
        channels["Sparrow.Stop"].Func = (ulong id) =>
        {
            if (id != token || state != 1) throw new InvalidOperationException("越权停止");
            state = 4; ++stops; return true;
        };
        channels["Sparrow.Direct"].Func = (Vector3 p, float tolerance) =>
        {
            ++directs; state = 1; return ++token;
        };
        channels["Sparrow.Exit"].Func = (uint to) => (1, to, 45u, Vector3.One, Vector3.UnitZ);
        channels["Sparrow.Nearest"].Func = (Vector3 p, float h, float v) =>
        {
            ++nearest; return (Vector3?)(p + Vector3.UnitY * .2f);
        };
        var origin = Vector3.Zero;
        var goal = new Vector3(40, 0, 0);
        var npc = new Objective(1000001, 1, "柜台", 130, goal, GoalKind.Talk, 90, "");
        SimulateProviders();
        bool travelling = true;
        channels["Pathfinder.Travelling"].Func = () => travelling;
        Check(nav.Pathfinder.Busy && !nav.NativeWater(8) && !nav.FreeForInteraction(8),
            "探路者的玩家行程占用移动，不得切到快雀或原生移动");
        SimulateProviders();
        travelling = false;
        Check(!nav.Pathfinder.Busy && !nav.Pathfinder.Ready, "无可用探路者接口时快雀可以接手");
        channels["Pathfinder.Version"].Func = () => 1;
        channels["Pathfinder.Ready"].Func = () => true;
        Check(nav.Pathfinder.Ready && !nav.CanUsePathfinder(8, false), "两端可用时首选 SPARROW");
        ready = false;
        Check(nav.CanUsePathfinder(8, false), "SPARROW 未开放导航时可用探路者");
        foreign = true;
        Check(!nav.CanUsePathfinder(8, false) && !nav.CanUsePathfinder(8, true), "快雀已有行程，不交给探路者");
        foreign = false;
        ready = true;
        travelling = true;
        Check(!nav.CanUsePathfinder(8, true), "探路者已有行程，即使当前路线失败也不能抢占");
        travelling = false;
        Check(WayRoute.Pathfinder(false, 9, false, true, true, true, true) &&
            !WayRoute.Pathfinder(false, 4.5f, false, true, true, true, true), "普通坐标可回退探路者，交互微调留在本地");
        Check(WayRoute.Pathfinder(true, 0, true, true, true, true, true) &&
            !WayRoute.Pathfinder(true, 0, false, true, true, true, true) &&
            !WayRoute.Pathfinder(true, 0, true, true, true, true, false), "跨区行程尊重费用和禁飞约束");
        Check(nav.Inspect(10, out var realm, out var ground, out var observed) && !realm && ground &&
            observed.CanSubmit(NavigationEngine.Sparrow) && WayRoute.NativeTransfer(observed) &&
            nav.CanMoveSpatial(10, true) && nav.NativeWater(10), "同时装有探路者时首选 SPARROW 和原生交通、飞行和水层切换");
        Check(nav.SuggestedExit(130, 141, 10) is { Status: 1, Next: 141, Gate: 45 } &&
            nav.SuggestedExit(141, 130, 10).Status == 0, "同一出发区才可读取 SPARROW 的下一段免费出口");
        Check(nav.Move(origin, npc, 10) == TravelState.Waiting && moves.Single().Mode == 0 &&
            nav.Move(origin, npc, 100) == TravelState.Moving, "同图地面请求使用 SPARROW 令牌");
        Check(!nav.CanUsePathfinder(100, true), "自身仍持有快雀令牌，不提交第二条行程");
        state = 3;
        Check(nav.Move(origin, npc, 200) == TravelState.Waiting && nav.Move(origin, npc, 500) == TravelState.Waiting &&
            moves.Count == 2 && moves[^1].Target != goal && moves[^1].Target.Y == .2f && nearest == 1 &&
            Vector3.Distance(goal, moves[^1].Target) + moves[^1].Radius <= Expedition.Tolerance(npc),
            "柜台中心不可达时按交互半径换位，复核地面高度");
        nav.StopForInteraction(600);
        Check(stops == 1 && !nav.Running && !nav.Stopping, "交互前只释放自己的 SPARROW 令牌");
        SimulateProviders();
        Check(nav.MoveSpatial(origin, goal, 2, 1000, false, true, true) == TravelState.Waiting &&
            moves[^1].Mode == 1, "飞行模式");
        state = 4;
        Check(nav.MoveSpatial(origin, goal, 2, 1100, false, true, true) == TravelState.Blocked &&
            !nav.Exhausted && stops == 1 && moves.Count == 3, "手动取消不得被当成飞行技术失败");
        SimulateProviders();
        Check(!nav.CanUsePathfinder(1100, nav.Exhausted), "手动取消不触发探路者回退");
        Check(nav.MoveSpatial(origin, goal, 2, 2000, true, true, false) == TravelState.Waiting &&
            moves[^1].Mode == 2, "潜水模式");
        state = 2;
        Check(nav.MoveSpatial(goal, goal, 2, 2200, true, true, false) == TravelState.Arrived &&
            stops == 1, "真实位置与水下令牌同时确认抵达");
        SimulateProviders();
        Check(nav.MoveSpatial(origin, goal, 2, 2250, false, true, true) == TravelState.Waiting,
            "再次发起飞行");
        state = 3;
        Check(nav.MoveSpatial(goal, goal, 2, 2300, false, true, false) == TravelState.Arrived &&
            !nav.Running, "飞行因提前着陆结束后，脚下位置在范围内才确认抵达");
        SimulateProviders();
        Check(nav.MoveSpatial(origin, goal, 2, 2350, false, true, true) == TravelState.Waiting,
            "模拟手动打断着陆");
        state = 4;
        Check(nav.MoveSpatial(goal, goal, 2, 2400, false, true, false) == TravelState.Blocked &&
            !nav.Exhausted, "到达范围后手动取消仍不可改判成功");
        SimulateProviders();
        channels["Sparrow.Nearest"].Func = (Vector3 p, float h, float v) =>
            (Vector3?)(p + Vector3.UnitY * (p.X > 1 ? 1f : -.5f));
        Check(nav.Shore(origin, 2500) is { Y: 1 } land && land.X > 1 &&
            !WaterPassage.Shore(origin, goal, goal - Vector3.UnitY) &&
            !WaterPassage.Shore(origin, goal, goal + Vector3.UnitY * 7) &&
            !WaterPassage.Shore(origin, goal, new(float.NaN)), "水面优先附近可核验落脚点，不选海床或错层");
        SimulateProviders();
        foreign = true;
        Check(!nav.Inspect(3000, out _, out _, out _) && !nav.CanMoveSpatial(3000, true) &&
            !nav.FreeForInteraction(3000) && stops == 1, "其他 SPARROW 行程占用时不抢占或交互");
        foreign = false;
        zone = 896;
        SimulateProviders();
        var salvage = npc with { Territory = 896, Position = new(-566, 353, -241) };
        var entry = new Vector3(-500, 484.25f, 221);
        Check(nav.FactoryMove(896, entry, salvage, 4000) == TravelState.Moving && directs == 1 &&
            nav.FactoryMove(896, entry, salvage, 4200) == TravelState.Moving, "复制工厂仅在核实入口后使用受限直行");
        state = 2;
        Check(nav.FactoryMove(896, entry - Vector3.UnitY * 3, salvage, 4400) == TravelState.Waiting &&
            !nav.Running && stops == 1, "离开平台后进入落地观察，不重复直行");
        nav.Stop();
        zone = 130;
        SimulateProviders(true);
        bool occupied = false;
        channels["MappingTheRealm.IsMoving"].Func = () => occupied;
        foreach (var key in new[] { "IsPathfinding", "IsPathing", "IsPathingForCaller" })
            channels["MappingTheRealm." + key].Func = () => false;
        channels["MappingTheRealm.IsReady"].Func = () => true;
        channels["MappingTheRealm.GetMeshStatus"].Func = () => (zone, true, true, true, false, 1f);
        Check(nav.Inspect(5000, out realm, out ground, out observed) && !realm && ground &&
            WayRoute.NativeTransfer(observed) && !nav.Launch(npc, false, FareMode.Fastest, true, true, true, 5000),
            "同时存在 MTR 时仍走 SPARROW 与原生交通，不提交 MTR 跨区路线");
        occupied = true;
        Check(!nav.Inspect(5100, out _, out _, out _) && !nav.CanMoveSpatial(5100, true),
            "其他导航已占用时禁止新行程");
        occupied = false;
        ready = false;
        Check(!WayRoute.NativeTransfer(observed with { Sparrow = default }),
            "SPARROW 不可用时保持旧版 MTR 接口不明的扣费保护");
        foreach (var mode in Enum.GetValues<FareMode>())
        foreach (var canTeleport in new[] { false, true })
        foreach (var grouped in new[] { false, true })
        foreach (var enabled in new[] { false, true })
        foreach (var unsettled in new[] { false, true })
        {
            TravelFares policy = new(mode, enabled, true, unsettled);
            Check(policy.NativeCrystals(canTeleport, grouped) == (canTeleport && enabled && !grouped && !unsettled),
                "原生水晶同时检查导航能力、玩家开关、组队和未结算保护");
        }
    }
}
