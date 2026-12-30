using System.Numerics;
using LocalToolkit;

namespace Wayfinder;

internal enum NavigationNeed { None, Ground, Riding, Flight, Water, Direct, Transfer }

internal static class NavigationGuide
{
    private const string CheckLoaded = " 已安装但未加载，请在卫月插件安装器的「已安装」中检查启用和加载状态。";

    // Preview never refreshes native teleport prices. Direct means a crystal may
    // suffice. Only the actual travel request can rule that route out.
    internal static NavigationNeed Need(Objective goal, ushort zone, Vector3 position, bool teleport,
        bool mounted, bool flying, bool wet)
    {
        var remote = goal.Territory != zone;
        if (!remote && !(mounted && !wet) && Vector3.Distance(position, goal.Position) <= Expedition.Tolerance(goal))
            return NavigationNeed.None;
        if (flying) return NavigationNeed.Flight;
        if (wet) return NavigationNeed.Water;
        if (mounted && remote && !teleport) return NavigationNeed.Riding;
        if (!remote) return NavigationNeed.Ground;
        return teleport ? NavigationNeed.Direct : NavigationNeed.Transfer;
    }

    internal static bool AllowsGround(NavigationNeed need) => need is NavigationNeed.Ground or NavigationNeed.Direct;

    internal static string? Missing(NavigationSnapshot state, NavigationNeed need, bool realmInstalled = false,
        bool vnavInstalled = false, bool navexInstalled = false, bool sparrowInstalled = false)
    {
        if (state.Yield || state.Realm.State != NavigationState.Missing || need == NavigationNeed.None ||
            state.Navex.State != NavigationState.Missing || state.Vnav.State != NavigationState.Missing) return null;
        var reason = need switch
        {
            NavigationNeed.Flight => "空中出发需要飞行和降落导航。",
            NavigationNeed.Riding => "骑着坐骑跨区需要可用的地图出口或个人交通。",
            NavigationNeed.Water => "当前水域需要三维寻路。",
            NavigationNeed.Transfer => "跨区需要可用的地图出口或个人交通。",
            NavigationNeed.Direct => "可按组队和费用设置使用直达水晶、中转或免费出口。",
            _ => "同图带路需要地面寻路插件。",
        };
        if (AllowsGround(need))
        {
            if (sparrowInstalled) return reason + "SPARROW" + CheckLoaded;
            if (navexInstalled) return reason + "Navex" + CheckLoaded;
            if (vnavInstalled) return reason + "vnavmesh" + CheckLoaded;
        }
        if (realmInstalled) return reason + "MappingTheRealm" + CheckLoaded;
        if (navexInstalled) return reason + "Navex" + CheckLoaded;
        if (vnavInstalled) return reason + "vnavmesh" + CheckLoaded;
        if (sparrowInstalled && need is NavigationNeed.Flight or NavigationNeed.Water)
            return reason + "SPARROW" + CheckLoaded;
        var local = AllowsGround(need) ? "已加载且允许外部控制的 SPARROW 可用于同图移动。" : "";
        return reason + local + "请在卫月插件安装器搜索 Navex、vnavmesh 或 MappingTheRealm，下载安装并启用其中一个。";
    }
}
