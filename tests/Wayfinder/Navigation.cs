using System.Numerics;
using LocalToolkit;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Navigation()
    {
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
        Check(CombatApproach.MatchesSuffix([Vector3.Zero, point], [point]), "路线推进后仍归属本次移动");
        Check(!CombatApproach.MatchesSuffix([Vector3.Zero, point], [Vector3.Zero]), "拒绝与预期终点不符的路线");
        Check(!CombatApproach.MatchesSuffix([point], []), "空路径不属于本次移动");

        var idle = new NavigationStatus(NavigationState.Idle, CanRoute: true);
        var nav = new NavigationSnapshot(idle, idle, idle);
        Check(WayRoute.Select(nav, 0) == NavigationEngine.Realm &&
              WayRoute.Select(nav, 1) == NavigationEngine.Vnav &&
              WayRoute.Select(nav, 2) == NavigationEngine.Realm, "优先 MTR，首次重算改用 vnavmesh");
        Check(WayRoute.Select(nav with { Realm = default }, 0) == NavigationEngine.Vnav, "仅 vnavmesh 可用");
        Check(WayRoute.Select(nav with { Realm = default, Vnav = default }, 0) == NavigationEngine.None, "不调用旁路寻路器");

        var goal = new Objective(10, 20, "对话", 130, point, GoalKind.Talk, 90, "");
        var vnav = new NavigationSnapshot(default, idle, default);
        var ground = NavigationGuide.Need(goal, 130, Vector3.Zero, true, false, false, false);
        var direct = NavigationGuide.Need(goal, 129, point, true, false, false, false);
        var nearby = NavigationGuide.Need(goal, 130, point, true, false, false, false);
        Check(nearby == NavigationNeed.None && NavigationGuide.Missing(default, nearby) == null,
            "已到交互范围，无插件时仍可原生交互");
        var prompt = NavigationGuide.Missing(default, ground);
        Check(ground == NavigationNeed.Ground && prompt != null && prompt.Contains("卫月插件安装器") &&
            prompt.Contains("MappingTheRealm 或 vnavmesh") && prompt.Contains("下载安装并启用"),
            "同图无导航插件时说明如何任选一个安装");
        Check(direct == NavigationNeed.Direct && NavigationGuide.Missing(default, direct)?.Contains("直达水晶") == true &&
            NavigationGuide.Missing(vnav, direct) == null && NavigationGuide.Missing(vnav, ground) == null,
            "直达水晶可用时保留 vnavmesh 地面行程");
        foreach (var (need, label) in new[]
        {
            (NavigationGuide.Need(goal, 130, point, true, true, false, false), "骑着坐骑"),
            (NavigationGuide.Need(goal, 130, point, true, true, true, false), "空中"),
            (NavigationGuide.Need(goal, 130, Vector3.Zero, true, false, false, true), "水域"),
            (NavigationGuide.Need(goal, 129, point, false, false, false, false), "跨区"),
        })
        {
            var message = NavigationGuide.Missing(vnav, need);
            Check(message != null && message.Contains(label) && message.Contains("MappingTheRealm") &&
                !message.Contains("vnavmesh") && NavigationGuide.Missing(nav, need) == null,
                $"仅 MTR 可满足的行程提示正确插件，{label}");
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
        Check(NavigationGuide.Missing(default, NavigationNeed.Water, false, true)?.Contains("搜索 MappingTheRealm") == true,
            "水域不提示启用无法满足需求的 vnavmesh");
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
            Check(WayRoute.Select(nav with { Realm = busy }, retry) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Vnav = busy }, retry) == NavigationEngine.None &&
                  WayRoute.Select(nav with { Navex = busy }, retry) == NavigationEngine.None,
                  $"不抢占其他路线，状态 {state}，重算次数 {retry}");
        }
    }
}
