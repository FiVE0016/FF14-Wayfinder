using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void FieldRouteRecovery()
    {
        var area = new Objective(0, 0, "讨伐区", 130, new(180, 0, 0), GoalKind.Fight, 88, "", RoamingHunt: true);
        var live = area with { Position = new(150, 1, 3) };
        var scope = new RecoveryPolicy.Scope(100, 1234, false, 1);
        var pending = new PathfinderFallback(scope, 130, area, 77);
        Check(pending.Matches(scope, 130, area, 77) &&
              !pending.Matches(scope with { Step = 2 }, 130, area, 77) &&
              !pending.Matches(scope, 131, area, 77) && !pending.Matches(scope, 130, live, 77) &&
              !pending.Matches(scope, 130, area, 78), "待接手的备选导航只适用于原步骤、地图、目标和实例");
        Check(WayRoute.PathfinderHunt(area, 180, false) &&
              WayRoute.PathfinderHunt(area, 25, false) && WayRoute.PathfinderHunt(area, 180, true) &&
              WayRoute.PathfinderHunt(area, 10, true) && !WayRoute.PathfinderHunt(area, 5, true) &&
              WayRoute.PathfinderHunt(area, 0, false, true) && !WayRoute.PathfinderHunt(area, 0, true, true) &&
              !WayRoute.PathfinderHunt(area with { ObjectId = 20 }, 180, false) &&
              !WayRoute.PathfinderHunt(area with { Confidence = 50 }, 180, false),
            "探路者可接手续行已核实的讨伐区和现场目标，保留贴身调整");
        Check(WayRoute.PathfinderChase(130, 130, 15, 3) &&
              !WayRoute.PathfinderChase(130, 131, 15, 3) &&
              !WayRoute.PathfinderChase(130, 130, 46, 3) &&
              !WayRoute.PathfinderChase(130, 130, 4, 3),
            "追击只用当前区域的有效战斗距离，入射程前留出站位微调");
        Check(WayRoute.RetargetDue(area.Position, live.Position, 750, 750) &&
              !WayRoute.RetargetDue(area.Position, live.Position, 749, 750) &&
              !WayRoute.RetargetDue(area.Position, area.Position + Vector3.UnitZ * 2, 750, 750) &&
              !WayRoute.RetargetDue(area.Position, default, 750, 750),
            "途中改点限频，忽略轻微移动和无效位置");

        var channels = new Dictionary<string, Endpoint>();
        var pi = DispatchProxy.Create<IDalamudPluginInterface, Endpoint>();
        ((Endpoint)pi).Call = (method, args) =>
        {
            if (method.Name == "GetPlugin")
            {
                var plugin = (Endpoint)DispatchProxy.Create(method.ReturnType, typeof(Endpoint));
                plugin.Call = (m, _) => m.Name switch { "get_IsLoaded" => true, "get_InternalName" => "Sparrow", _ => null };
                return plugin;
            }
            if (method.Name != "GetIpcSubscriber") return null;
            var name = (string)args![0]!;
            if (!channels.TryGetValue(name, out var channel))
                channels[name] = channel = (Endpoint)DispatchProxy.Create(method.ReturnType, typeof(Endpoint));
            return channel;
        };
        using var nav = new WayNavigation(pi, DispatchProxy.Create<IPluginLog, Endpoint>())
            { Territory = () => 130, Diagnostics = () => false };
        var moves = new List<(Vector3 Point, int Mode)>();
        int state = 0, stops = 0;
        ulong ticket = 0;
        channels["Pathfinder.Travelling"].Func = () => false;
        channels["Pathfinder.Version"].Func = () => 1;
        channels["Pathfinder.Ready"].Func = () => true;
        channels["Sparrow.Ready"].Func = () => true;
        channels["Sparrow.Busy"].Func = () => state == 1;
        channels["Sparrow.Start"].Func = (Vector3 to, float radius, int mode) =>
        {
            moves.Add((to, mode));
            state = 1;
            return ++ticket;
        };
        channels["Sparrow.State"].Func = (ulong id) => id == ticket ? state : 0;
        channels["Sparrow.Stop"].Func = (ulong id) =>
        {
            if (id != ticket || state != 1) throw new InvalidOperationException("越权停止");
            ++stops;
            state = 4;
            return true;
        };
        void Bind()
        {
            void Set(string field, object value) => typeof(WayNavigation)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(nav, value);
            Set("dirty", 0);
            Set("nextScan", long.MaxValue);
            Set("sp", typeof(Program).Assembly);
        }
        var here = Vector3.Zero;
        Bind();
        Check(nav.Move(here, area, 10) == TravelState.Waiting && moves.Count == 1, "提交预估范围");
        state = 3;
        Check(nav.Move(here, area, 200) == TravelState.Waiting && !nav.Running &&
              nav.Move(here, area, 230) == TravelState.Waiting && moves.Count == 1, "原目标保留退避");
        Check(!nav.CanUsePathfinder(230, true), "退避中的本地路线仍持有当前路段，不提前切换");
        Check(nav.Move(here, live, 500, liveHunt: true) == TravelState.Waiting && nav.Running &&
              moves.Count == 2 && moves[^1].Point == live.Position && !nav.Exhausted &&
              nav.Move(here, live, 550, liveHunt: true) == TravelState.Moving && moves.Count == 2,
            "原中心失败后直接提交现场目标，持续观察同一请求");
        state = 3;
        Check(nav.Move(here, live, 700, liveHunt: true) == TravelState.Waiting &&
              nav.Move(here, live, 1000, liveHunt: true) == TravelState.Blocked &&
              nav.Exhausted && moves.Count == 2, "同一目标不能无限重试");
        Bind();
        Check(nav.CanUsePathfinder(1000, nav.Exhausted) && !nav.CanUsePathfinder(1000, false),
            "技术失败并释放原路线后可改用探路者，下一目标仍首选快雀");
        nav.Move(here, area, 2000);
        state = 3;
        nav.Move(here, area, 2200);
        Check(nav.Move(here, area with { Position = area.Position + Vector3.UnitX * 8 }, 2500) == TravelState.Waiting &&
              nav.Running && moves.Count == 4, "一般目标移出原失败区域也能重新规划");
        Check(nav.MoveSpatial(here, area.Position, 3, 2600, false, true, false) == TravelState.Waiting &&
              !nav.Running && stops == 1 && moves.Count == 4, "切换移动方式先释放自有路线");
        Check(nav.MoveSpatial(here, area.Position, 3, 2900, false, true, false) == TravelState.Waiting &&
              moves.Count == 5 && moves[^1].Mode == 1, "切换后发出首条飞行路线");
        state = 4;
        Check(nav.Move(here, live, 3100, liveHunt: true) == TravelState.Blocked &&
              !nav.Exhausted && stops == 1 && moves.Count == 5, "原路线已取消，不擅自切换目标");
    }
}
