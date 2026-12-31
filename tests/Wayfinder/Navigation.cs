using System.Numerics;
using LocalToolkit;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void NavigationProgress()
    {
        Vector3 player = new(8, 3, 5), target = new(20, 3, 5);
        var progress = new RouteProgress();
        RouteStall Sample(long now, float x = 0, float y = 0, float z = 0, bool driving = true) =>
            progress.Observe(player + new Vector3(x, y, z), target, now, driving);

        Check(Sample(0) == RouteStall.None && Sample(750, .05f) == RouteStall.None &&
            Sample(1499, -.05f) == RouteStall.None && Sample(1500) == RouteStall.Stationary,
            "自有路线原地跑步和轻微抖动持续 1.5 秒才重算");
        Check(Sample(1700, driving: false) == RouteStall.None && Sample(2600) == RouteStall.None &&
            Sample(3300) == RouteStall.None && Sample(4200, driving: false) == RouteStall.None &&
            Sample(4900) == RouteStall.None && Sample(6200) == RouteStall.None,
            "规划、读条、换区、释放和采样中断不能跨帧累计卡住时间");
        progress = default;
        for (var i = 0; i <= 60; ++i)
            Check(Sample(i * 250, x: .04f * i) == RouteStall.None, "缓慢向目标靠近不算卡住");
        progress = default;
        for (var i = 0; i <= 60; ++i)
            Check(Sample(i * 250, z: .08f * i) == RouteStall.None, "绕路远离目标但持续移动不算卡住");
        progress = default;
        for (var i = 0; i <= 60; ++i)
            Check(Sample(i * 250, y: .3f * i) == RouteStall.None, "垂直起飞与潜水按三维进度检查");
        progress = default;
        for (var i = 0; i < 18; ++i)
            Check(Sample(i * 250, z: i % 2) == RouteStall.None, "短时往返先观察");
        Check(Sample(4500) == RouteStall.Circling, "位置反复回摆但离目标并未更近，不能当作有效进展");
        progress = default;
        for (var i = 0; i <= 60; ++i)
            Check(Sample(i * 250, x: i * .08f, z: i % 2) == RouteStall.None, "连续之字路线仍然接近目标");
        progress = default;
        for (var i = 0; i <= 50; ++i)
            Check(Sample(i * 250, driving: false) == RouteStall.None, "长时间规划或其他人持有路线不产生误报");
        Check(Sample(13000) == RouteStall.None && Sample(14000) == RouteStall.None &&
            Sample(14500) == RouteStall.Stationary, "从实际移动阶段才开始计时");
        Check(RouteProgress.SidePoint(player, target, 2.85f, 1, true) is { } first &&
            RouteProgress.SidePoint(player, target, 2.85f, 2, true) is { } second &&
            first.Y == target.Y && second.Y == target.Y && Vector3.Dot(first - target, second - target) < 0 &&
            WayRoute.ValidPath([player, first], target, 2.85f) && WayRoute.ValidPath([player, second], target, 2.85f),
            "两次重算从目标两侧接近，验证原目标和高度");
        Check(RouteProgress.SidePoint(player, target, 1, 0, true) == null &&
            RouteProgress.SidePoint(player, target, 1, 1, false) == null &&
            RouteProgress.SidePoint(player, target, 1, 3, true) == null, "不修改首次、精确触发点和耗尽后的请求");
    }

    private static void Navigation()
    {
        NavigationProgress();
        var point = new Vector3(4, 3, 5);
        Check(WayRoute.Valid(point, point * 5, 4), "合法目标");
        Check(!WayRoute.Valid(point, new(float.NaN, 2, 3), 5), "拒绝非数值坐标");
        Check(!WayRoute.Valid(point, new(10_000, 0, 0), 10), "拒绝异常距离");
        Check(!WayRoute.Valid(point, point, 0), "拒绝零容差");
        Check(!WayRoute.ValidPath([], point, 1) && !WayRoute.ValidPath(null, point, 1), "拒绝空路径");
        Check(!WayRoute.ValidPath(Enumerable.Repeat(point, 4097).ToArray(), point, 1), "拒绝过长路径");
        Check(!WayRoute.ValidPath([new(4, 10, 5)], point, 2), "拒绝不同楼层");
        Check(!WayRoute.ValidPath([new(float.PositiveInfinity, 3, 5), point], point, 2), "拒绝非法途经点");
        Check(WayRoute.ValidPath([new(3, 2, 4), point], point, 1), "合法地面路线");
        var landing = new GroundLanding();
        Check(!landing.Waiting(point, 0) && !landing.Displaced(point, point + new Vector3(0, 2, 0), 10),
            "正常步行误差不触发落点等待");
        var launch = new Vector3(146.425f, .982f, 5);
        var middle = new Vector3(166.492f, 28.014f, 5);
        var top = new Vector3(186.46f, 55.999f, 5);
        var landed = new Vector3(215.7f, 63.602f, 5);
        Check(landing.Displaced(launch, middle, 1250) && landing.Waiting(top, 2496) &&
              landing.Waiting(landed, 3775) && landing.Waiting(landed + new Vector3(.1f, 0, 0), 4324) &&
              !landing.Waiting(landed, 4325) && !landing.Waiting(launch, 4500),
            "实测升降位移超过三秒，稳定后才重算，轻微抖动不推迟恢复");
        Check(landing.Displaced(launch, launch + new Vector3(0, 2.1f, 0), 5000) &&
              landing.Waiting(launch, 5001), "只改变高度也要重新核对落点");
        landing = default;
        Check(!landing.Waiting(launch, 5002), "停止或换目标后清空落点等待");
        var counter = new Objective(1049154, 0, "柜台", 1186, new(320.274f, 52.4166f, 211.323f), GoalKind.Talk, 90, "");
        var start = new Vector3(-156.808f, 2.2f, 227.496f);
        var radius = Expedition.Tolerance(counter);
        Check(WayRoute.CanApproach(counter) && WayRoute.CanApproach(counter with { Kind = GoalKind.TurnIn }),
            "任务对话和交付允许寻找附近可达站位");
        Check(!WayRoute.CanApproach(counter with { Kind = GoalKind.Visit }) &&
              !WayRoute.CanApproach(counter with { Kind = GoalKind.Interact }) &&
              !WayRoute.CanApproach(counter with { Kind = GoalKind.Special }) &&
              !WayRoute.CanApproach(counter with { GateTo = 1224 }) &&
              !WayRoute.CanApproach(counter with { Confidence = 79 }) &&
              !WayRoute.CanApproach(counter with { DataId = 0 }), "不更改触发点、特殊动作、区域入口或不明确的目标");
        var partial = new Vector3(322.5f, 52.5f, 214.25f);
        Check(!WayRoute.ValidPath([start, partial], counter.Position, radius), "实测柜台外侧残缺路线仍拒绝直走");
        var ring = new HashSet<Vector3>();
        for (var i = 0; i < 8; i++)
        {
            var candidate = WayRoute.ApproachPoint(start, counter.Position, radius, i);
            Check(candidate is { } v && ring.Add(v) && v.Y == counter.Position.Y &&
                  Vector3.Distance(v, counter.Position) is > 2.4f and < 2.6f &&
                  WayRoute.ValidPath([start, v], counter.Position, radius) &&
                  !WayRoute.ValidPath([start, v + new Vector3(0, 4, 0)], counter.Position, radius),
                  $"站位 {i} 独立且到达范围仍以实际角色为准");
        }
        Check(WayRoute.ApproachPoint(start, counter.Position, radius, -1) == null &&
              WayRoute.ApproachPoint(start, counter.Position, radius, 8) == null &&
              WayRoute.ApproachPoint(start, counter.Position, float.NaN, 1) == null &&
              WayRoute.ApproachPoint(new(float.NaN), counter.Position, radius, 0) == null, "无效或已用尽站位时交还原重算流程");
        Check(CombatApproach.MatchesSuffix([Vector3.Zero, point], [point]), "路线推进后仍归属本次移动");
        Check(!CombatApproach.MatchesSuffix([Vector3.Zero, point], [Vector3.Zero]), "拒绝与预期终点不符的路线");
        Check(!CombatApproach.MatchesSuffix([point], []), "空路径不属于本次移动");

        var idle = new NavigationStatus(NavigationState.Idle, CanRoute: true);
        var nav = new NavigationSnapshot(idle, idle, idle);
        Check(NavexNavigation.IsArrival(5) && Enumerable.Range(0, 10).Where(i => i != 5)
            .All(i => !NavexNavigation.IsArrival(i)), "只认可 Navex 已到达，不接管取消、暂停、失败路线");
        Check(WayRoute.ReachedEnd(nav, NavigationEngine.Navex, point, point, true) &&
            !WayRoute.ReachedEnd(nav, NavigationEngine.Navex, point, point, false) &&
            !WayRoute.ReachedEnd(nav with { Vnav = new(NavigationState.Paused) }, NavigationEngine.Navex, point, point, true) &&
            !WayRoute.ReachedEnd(nav with { Navex = new(NavigationState.Moving) }, NavigationEngine.Navex, point, point, true),
            "本次计划已结束且没有其他路线，才能继续靠近");
        Check(WayRoute.ReachedEnd(nav, NavigationEngine.Vnav, point, point, false) &&
            !WayRoute.ReachedEnd(nav, NavigationEngine.Vnav, point, point + Vector3.UnitY * 2, false),
            "vnavmesh 需要核实已到原路线末端");
        var standIndex = 0;
        var from = point + new Vector3(2.9f, 0, 0);
        var stands = new HashSet<Vector3>();
        var origin = from;
        while (WayRoute.NextStand(from, point, origin, ref standIndex) is { } nextStand)
        {
            Check(stands.Add(nextStand) && nextStand.Y == point.Y && Vector3.Distance(nextStand, point) <= 2.26f &&
                Vector3.Distance(nextStand, from) >= 1, "调整交互位置必须有实际位移，保持目标高度");
            from = nextStand;
        }
        Check(stands.Count == 8 && standIndex == 8 &&
            stands.Count(p => p.Z > point.Z + .1f) == 3 && stands.Count(p => p.Z < point.Z - .1f) == 3,
            "移动后以初始角度尝试两侧和背面，不绕回同一边");
        var realmMoving = nav with { Realm = new(NavigationState.Moving, CanRoute: true, Own: true) };
        Check(WayRoute.RealmArrival(nav, Task.CompletedTask) &&
            WayRoute.RealmArrival(realmMoving, Task.CompletedTask) &&
            !WayRoute.RealmArrival(nav, Task.FromCanceled(new CancellationToken(true))) &&
            !WayRoute.RealmArrival(realmMoving with { Navex = new(NavigationState.Moving) }, Task.CompletedTask) &&
            !WayRoute.RealmArrival(nav with { Realm = new(NavigationState.Moving) }, Task.CompletedTask),
            "MTR 结束后只释放自己的路线，不接管取消、暂停或外部任务");
        Check(WayRoute.Select(nav, false, false) == NavigationEngine.Navex &&
              WayRoute.Select(nav, true, false) == NavigationEngine.Vnav &&
              WayRoute.Select(nav, true, true) == NavigationEngine.Realm, "地面顺序 Navex、vnavmesh、MTR");
        Check(WayRoute.Select(nav with { Navex = default }, false, false) == NavigationEngine.Vnav &&
              WayRoute.Select(nav with { Navex = default }, false, true) == NavigationEngine.Realm,
              "没有 Navex 时首次失败即可切换 MTR");
        Check(WayRoute.Select(nav with { Vnav = default }, true, false) == NavigationEngine.Realm,
              "没有 vnavmesh 时跳过不可用的后备");
        Check(WayRoute.Select(nav with { Navex = new(NavigationState.Loading) }, false, false) == NavigationEngine.Vnav,
              "Navex 网格准备中不阻挡现有地面能力");
        var navex = new NavigationSnapshot(default, default, idle);
        Check(WayRoute.Select(navex, false, false) == NavigationEngine.Navex &&
              WayRoute.Select(navex, true, false) == NavigationEngine.Navex, "唯一可用提供者可以在重算上限内重试");
        Check(WayRoute.Select(default, false, false) == NavigationEngine.None, "没有提供者不请求移动");
        Check(WayRoute.Select(nav, false, false, 49.99f) == NavigationEngine.Navex &&
            WayRoute.Select(nav, false, false, 50) == NavigationEngine.Realm &&
            WayRoute.Select(nav, false, false, 160, true) == NavigationEngine.Navex &&
            WayRoute.Select(nav, true, false, 160, true) == NavigationEngine.Vnav &&
            WayRoute.Select(nav with { Realm = new(NavigationState.Loading) }, false, false, 160) == NavigationEngine.Navex,
            "长途首选 MTR 地面路线，网格未就绪或本段已失败则按地面能力切换");
        foreach (var (only, engine) in new[] {
            (navex, NavigationEngine.Navex), (new NavigationSnapshot(default, idle, default), NavigationEngine.Vnav),
            (new NavigationSnapshot(idle, default, default), NavigationEngine.Realm) })
            Check(WayRoute.Select(only, false, false, 10) == engine &&
                WayRoute.Select(only, false, false, 170) == engine &&
                (only.SelectFor(NavigationScene.Direct) == NavigationEngine.Vnav) == (engine == NavigationEngine.Vnav),
                $"仅安装 {engine} 同图长短途均可使用，特殊通道不伪造直线路段");
        var realmOnly = new NavigationSnapshot(idle, default, default);
        Check(WayRoute.LocalReady(realmOnly) && !WayRoute.GroundReady(realmOnly) &&
            WayRoute.Select(realmOnly, false, false, 130, transportFailed: true) == NavigationEngine.Realm &&
            WayRoute.Select(realmOnly, false, false, 130, skipRealm: true) == NavigationEngine.None &&
            WayRoute.Select(nav, false, false, 130, transportFailed: true) == NavigationEngine.Navex &&
            WayRoute.Select(nav, true, false, 130, transportFailed: true) == NavigationEngine.Vnav &&
            WayRoute.Select(nav, true, true, 130, transportFailed: true) == NavigationEngine.Realm,
            "完整交通失败后优先其他地面引擎，只有 MTR 时可用同区步行且不会重复失败的路径");
        Check(WayRoute.DirectOnGround(false, true, true, true, false, false, true, true) &&
            WayRoute.DirectOnGround(false, true, true, true, false, false, false, false) &&
            !WayRoute.DirectOnGround(false, true, true, true, false, true, true, true) &&
            !WayRoute.DirectOnGround(false, true, true, true, true, false, true, true) &&
            !WayRoute.DirectOnGround(false, true, false, true, false, false, true, true) &&
            !WayRoute.DirectOnGround(false, true, true, false, false, false, true, true) &&
            !WayRoute.DirectOnGround(false, true, true, true, false, false, true, false) &&
            !WayRoute.DirectOnGround(true, true, true, true, false, false, true, true),
            "仅地面引擎且允许直达时可以先下马，空中、水域、无地面或跨区已有完整接口时不走替代行程");
        Check(WayRoute.UseGroundRide(false, false, false, false, true, true) &&
            !WayRoute.UseGroundRide(true, false, false, false, true, true) &&
            !WayRoute.UseGroundRide(false, true, false, false, true, true) &&
            !WayRoute.UseGroundRide(false, false, true, false, true, true) &&
            !WayRoute.UseGroundRide(false, false, false, true, true, true) &&
            !WayRoute.UseGroundRide(false, false, false, false, true, false),
            "同图已有地面坐骑时单引擎可续行，跨区、空中、水域、过渡状态不能强制改走地面");
        Check(WayRoute.GroundReady(nav) && WayRoute.GroundReady(navex) &&
              !WayRoute.GroundReady(new(idle, default, default)), "MTR 已加载时同样可以优先使用地面引擎");
        Check(WayRoute.FlightLeg(50, 0, true, true, true) && WayRoute.FlightLeg(10, -8, true, true, true) &&
            WayRoute.FlightLeg(10, 8, true, true, true) && WayRoute.NeedsGraph(false, false, false, true, true),
            "同图长途和有明显高差时飞行优先于已就绪的地面寻路");
        Check(!WayRoute.FlightLeg(49, 0, true, true, true) && !WayRoute.FlightLeg(200, 0, false, true, true) &&
            !WayRoute.FlightLeg(200, 0, true, false, true) && !WayRoute.FlightLeg(200, 0, true, true, false) &&
            !WayRoute.FlightLeg(float.NaN, 8, true, true, true), "普通短途、无效距离和关闭骑乘、飞行或优先选项不强制飞行");
        Check(!WayRoute.NeedsGraph(false, false, false, true) && WayRoute.NeedsGraph(false, false, false, false),
              "普通地面路线不强制发起完整交通行程");
        Check(WayRoute.NeedsGraph(true, false, false, true) && WayRoute.NeedsGraph(false, true, false, true) &&
              WayRoute.NeedsGraph(false, false, true, true), "跨区、水域及已有骑乘保留完整行程");
        var transferring = nav with { Realm = new(NavigationState.Moving, Own: true) };
        Check(WayRoute.CanSwitchToGround(transferring, 49.99f) &&
              !WayRoute.CanSwitchToGround(transferring, 50) &&
              !WayRoute.CanSwitchToGround(transferring, float.NaN) &&
              WayRoute.CanSwitchToGround(transferring with { Navex = default }) &&
              !WayRoute.CanSwitchToGround(transferring with { Realm = new(NavigationState.Moving) }) &&
              !WayRoute.CanSwitchToGround(transferring with { Navex = default, Vnav = default }),
              "到达目的地地图后只交接自己的 MTR 路线，地面引擎必须可用");

        var goal = new Objective(10, 20, "对话", 130, point, GoalKind.Talk, 90, "");
        var vnav = new NavigationSnapshot(default, idle, default);
        var ground = NavigationGuide.Need(goal, 130, Vector3.Zero, true, false, false, false);
        var direct = NavigationGuide.Need(goal, 129, point, true, false, false, false);
        var nearby = NavigationGuide.Need(goal, 130, point, true, false, false, false);
        var riding = NavigationGuide.Need(goal, 130, point, true, true, false, false);
        Check(riding == NavigationNeed.Ground && NavigationGuide.Missing(navex, riding) == null &&
            NavigationGuide.Missing(vnav, riding) == null, "本区地面骑乘不要求完整跨区接口");
        Check(nearby == NavigationNeed.None && NavigationGuide.Missing(default, nearby) == null,
            "已到交互范围，无插件时仍可原生交互");
        var prompt = NavigationGuide.Missing(default, ground);
        Check(ground == NavigationNeed.Ground && prompt != null && prompt.Contains("卫月插件安装器") &&
            prompt.Contains("SPARROW") && prompt.Contains("允许 WAYFINDER"),
            "同图无导航插件时引导启用 SPARROW 和外部导航");
        Check(NavigationGuide.Need(goal, 129, point, true, true, false, false) == NavigationNeed.Direct &&
            direct == NavigationNeed.Direct && NavigationGuide.Missing(default, direct)?.Contains("直达水晶") == true &&
            NavigationGuide.Missing(vnav, direct) == null && NavigationGuide.Missing(vnav, ground) == null,
            "直达水晶可用时保留 vnavmesh 地面行程");
        Check(NavigationGuide.Missing(navex, direct) == null && NavigationGuide.Missing(navex, ground) == null &&
              NavigationGuide.Missing(default, ground, true, true, true)?.Contains("Navex 已安装但未加载") == true,
              "直达水晶与同图行程支持仅安装 Navex，缺失时引导启用首选引擎");
        foreach (var (need, label) in new[]
        {
            (NavigationGuide.Need(goal, 129, point, false, true, false, false), "骑着坐骑"),
            (NavigationGuide.Need(goal, 130, point, true, true, true, false), "空中"),
            (NavigationGuide.Need(goal, 130, Vector3.Zero, true, false, false, true), "水域"),
            (NavigationGuide.Need(goal, 129, point, false, false, false, false), "跨区"),
        })
        {
            var message = NavigationGuide.Missing(default, need);
            Check(message != null && message.Contains(label) && message.Contains("SPARROW") &&
                NavigationGuide.Missing(default, need, sparrowInstalled:true)?.Contains("SPARROW 已安装") == true &&
                NavigationGuide.Missing(new(default, default, default, idle), need) == null &&
                NavigationGuide.Missing(nav, need) == null &&
                NavigationGuide.Missing(navex, need) == null && NavigationGuide.Missing(vnav, need) == null,
                $"单装引擎不误报依赖，{label}");
        }
        foreach (var (need, realm, vnm, provider) in new[]
        {
            (ground, false, true, "vnavmesh"), (direct, true, false, "MappingTheRealm"),
            (NavigationNeed.Riding, true, true, "MappingTheRealm"),
        })
        {
            var message = NavigationGuide.Missing(default, need, realm, vnm);
            Check(message != null && message.Contains(provider + " 已安装但未加载") &&
                message.Contains("检查启用和加载状态") && !message.Contains("下载"), $"引导启用已有插件 {provider}");
        }
        Check(NavigationGuide.Missing(default, NavigationNeed.Water, false, true)?.Contains("vnavmesh 已安装") == true,
            "水下已有 vnavmesh 时提示启用");
        Check(WayRoute.Spatial(navex, true, true) == NavigationEngine.Navex &&
            WayRoute.Spatial(vnav, false, true) == NavigationEngine.Vnav &&
            WayRoute.Spatial(navex, false, true) == NavigationEngine.None &&
            WayRoute.Spatial(vnav, true, false) == NavigationEngine.None, "三维路径按实际网格和水层选择单引擎");
        Check(WayRoute.Spatial(nav, true, true, skipNavex: true) == NavigationEngine.Vnav &&
            WayRoute.Spatial(nav, false, true, skipVnav: true) == NavigationEngine.None &&
            WayRoute.Spatial(nav with { Realm = new(NavigationState.Moving) }, true, true) == NavigationEngine.None,
            "三维失败时切换备用引擎，不抢其他路线");
        var near = new Vector3(-572.44147f, -3.5231957f, -701.07745f);
        var tree = new Vector3(-573.14417f, -1.0529175f, -702.05237f);
        Check(WayRoute.NearLanding(near, tree) && !WayRoute.NearLanding(near + 12 * Vector3.UnitY, tree) &&
            !WayRoute.NearLanding(near + 10 * Vector3.UnitX, tree), "目标附近浮空时可原地降落，不把上下层当作同一落点");
        Check(Enumerable.Range(0, 4).Select(i => WayRoute.LandingPoint(near, tree, i)).Distinct().Count() == 4 &&
            WayRoute.LandingPoint(near, tree, 4) == null, "四个备用落点有界且不修改原目标");
        Check(WayRoute.KeepLanding(true, NavigationEngine.Navex, true, 3499) &&
            !WayRoute.KeepLanding(true, NavigationEngine.Navex, true, 3500) &&
            !WayRoute.KeepLanding(true, NavigationEngine.Navex, false, 100) &&
            !WayRoute.KeepLanding(false, NavigationEngine.Navex, true, 100) &&
            !WayRoute.KeepLanding(true, NavigationEngine.Vnav, true, 100), "Navex 仅保留同一条自有飞行路线的落地步骤");
        var floor = near - Vector3.UnitY;
        Check(WayRoute.Descent(near, tree, floor) is { } end && end.Y < floor.Y && end.X == near.X && end.Z == near.Z &&
            WayRoute.Descent(near, tree, floor + Vector3.UnitZ) == null &&
            WayRoute.Descent(near, tree, floor - Vector3.UnitY * 10) == null &&
            WayRoute.Descent(near, tree, near + Vector3.UnitY) == null &&
            WayRoute.Descent(near, tree, new(float.NaN, 0, 0)) == null, "vnavmesh 仅可对准已核实的脚下近地面垂直短降");
        Check(WayRoute.DescentActive(floor, near, 1799) && !WayRoute.DescentActive(floor, near, 1800) &&
            !WayRoute.DescentActive(floor + Vector3.UnitX * 2, near, 400) &&
            !WayRoute.DescentActive(floor - Vector3.UnitY * 10, near, 400), "短降有时限并核对横移与高度");
        if (Environment.GetEnvironmentVariable("FFXIV_SQPACK") is { } sq && Directory.Exists(sq))
        {
            using var files = new Lumina.GameData(sq, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            var graph = new FieldGates(files.Excel.GetSheet<Lumina.Excel.Sheets.TerritoryType>());
            Check(graph.Load(p => files.GetFile<Lumina.Data.FileResource>(p)?.Data, 4096), "加载国服免费地图出口");
            var steps = graph.Distances(141, 20);
            var gate = graph.Next(130, Vector3.Zero, steps, 20);
            Check(gate is { To: 141 } && steps[130] == 1 && !steps.ContainsKey(1224) &&
                graph.Next(141, Vector3.Zero, steps, 20) == null, "本地地图解析有效，剔除副本及自循环");
            var hint = (1, (uint)gate!.Value.To, gate.Value.Id, gate.Value.Approach, gate.Value.Point);
            Check(graph.Next(130, Vector3.Zero, steps, 20, hint) == gate,
                "国服双向出口可接收 SPARROW 建议");
            graph.Failed(gate!.Value, 20);
            Check(graph.Next(130, Vector3.Zero, steps, 21, hint) != gate,
                "SPARROW 建议不能绕过已失败出口");
            var catalog = new TransportCatalog(files.Excel.GetSheet<Lumina.Excel.Sheets.TerritoryType>(),
                files.Excel.GetSheet<Lumina.Excel.Sheets.ENpcBase>(), files.Excel.GetSheet<Lumina.Excel.Sheets.ChocoboTaxiStand>(),
                files.Excel.GetSheet<Lumina.Excel.Sheets.Warp>());
            Check(catalog.Load(p => files.GetFile<Lumina.Data.FileResource>(p)?.Data, 4096), "加载国服原生交通");
            var boats = catalog.Routes.Where(r => !r.Taxi && r.Question.Contains("船")).ToArray();
            Check(boats.Length != 0 && catalog.Routes.Any(r => r.Taxi && r.Cost > 0) &&
                catalog.Routes.Any(r => r.From != r.To && !r.Taxi), "仅从游戏数据得到渡船、驿站及跨区交通");
            Console.WriteLine($"国服原生交通 {catalog.Routes.Count} 段，其中明确乘船 {boats.Length} 段，驿站 {catalog.Routes.Count(r => r.Taxi)} 段。");
            Check(graph.Next(130, Vector3.Zero, graph.Distances(141, 22), 22) != gate &&
                graph.Next(130, Vector3.Zero, graph.Distances(141, 130020), 130020) == gate, "出口失败后临时改道");
            var nextMap = new AetheryteQuote(9, 0, 130, default, 30, "中转", 1192, 10);
            Check(FieldGates.Via([nextMap], steps, 1192, FareMode.Fastest, false, true) == nextMap &&
                FieldGates.Via([nextMap], steps, 1192, FareMode.Fastest, true, true) == null &&
                FieldGates.Via([nextMap], steps, 1192, FareMode.FreeOnly, false, true) == null &&
                FieldGates.Via([nextMap], steps, 1192, FareMode.Cheapest, false, false) == null,
                "跨区中转遵守组队、禁传和禁付费设置");
        }
        foreach (var state in new[] { NavigationState.Loading, NavigationState.Idle, NavigationState.Unknown })
            Check(NavigationGuide.Missing(new(default, new(state), default), ground) == null &&
                NavigationGuide.Missing(new(new(state), default, default), NavigationNeed.Transfer) == null,
                $"插件已加载或状态未核实时不误报缺失，{state}");

        foreach (var state in new[] { NavigationState.Moving, NavigationState.Calculating,
                     NavigationState.Unknown, NavigationState.Paused })
        foreach (var retry in new[] { 0, 1 })
        {
            var busy = new NavigationStatus(state);
            if (retry == 0)
                Check(NavigationGuide.Missing(new(default, default, busy), ground) == null &&
                    NavigationGuide.Missing(new(default, busy, default), NavigationNeed.Transfer) == null,
                    $"导航占用时不提示安装其他插件，{state}");
            Check(WayRoute.Select(nav with { Realm = busy }, retry == 1, false, 180) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Vnav = busy }, retry == 1, false, 180) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Navex = busy }, retry == 1, false, 180) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Realm = busy }, retry == 1, false) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Vnav = busy }, retry == 1, false) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Navex = busy }, retry == 1, false) == NavigationEngine.None &&
                  !WayRoute.CanSwitchToGround(transferring with { Navex = busy }) &&
                  !WayRoute.CanSwitchToGround(transferring with { Vnav = busy }),
                  $"不抢占其他路线，状态 {state}，重算次数 {retry}");
            Check(!WayRoute.OtherBusy(nav with { Navex = busy }, NavigationEngine.Navex) &&
                  WayRoute.OtherBusy(nav with { Vnav = busy }, NavigationEngine.Navex) &&
                  WayRoute.OtherBusy(nav with { Navex = busy }, NavigationEngine.Vnav) &&
                  WayRoute.OtherBusy(nav with { Realm = busy }, NavigationEngine.Vnav) &&
                  WayRoute.OtherBusy(nav with { Navex = busy }, NavigationEngine.Realm),
                  "只让自己的引擎单独核验计划身份，不忽略其他引擎占用");
        }
    }
}
