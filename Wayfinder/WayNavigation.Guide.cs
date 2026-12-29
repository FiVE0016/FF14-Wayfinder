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
        bool vnavInstalled = false, bool navexInstalled = false)
    {
        if (state.Yield || state.Realm.State != NavigationState.Missing || need == NavigationNeed.None ||
            AllowsGround(need) && (state.Navex.State != NavigationState.Missing || state.Vnav.State != NavigationState.Missing)) return null;
        var reason = need switch
        {
            NavigationNeed.Flight => "空中出发需要飞行和降落导航。",
            NavigationNeed.Riding => "骑着坐骑跨区需要完整行程和落地导航。",
            NavigationNeed.Water => "当前水域需要三维寻路。",
            NavigationNeed.Transfer => "本次行程需要完整跨区寻路。",
            NavigationNeed.Direct => "完整跨区可用 MappingTheRealm。有合规的直达水晶时，也可用 Navex 或 vnavmesh 走地面。",
            _ => "同图带路需要地面寻路插件。",
        };
        if (AllowsGround(need))
        {
            if (navexInstalled) return reason + "Navex" + CheckLoaded;
            if (vnavInstalled) return reason + "vnavmesh" + CheckLoaded;
        }
        if (realmInstalled) return reason + "MappingTheRealm" + CheckLoaded;
        if (!AllowsGround(need)) return reason + "请在卫月插件安装器搜索 MappingTheRealm，下载安装并启用。";
        return reason + "请在卫月插件安装器搜索 Navex、vnavmesh 或 MappingTheRealm，下载安装并启用其中一个。";
    }
}
