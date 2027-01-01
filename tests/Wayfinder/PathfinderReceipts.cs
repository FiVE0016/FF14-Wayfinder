using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using LocalToolkit;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void PathfinderReceipts()
    {
        foreach (var outcome in new[] { "成功", "拒绝", "另一个调用者", "快雀占用" })
        {
            var endpoints = new Dictionary<string, Endpoint>();
            var pi = DispatchProxy.Create<IDalamudPluginInterface, Endpoint>();
            ((Endpoint)pi).Call = (method, args) =>
            {
                if (method.Name == "get_InternalName") return "Wayfinder";
                if (method.Name != "GetIpcSubscriber") return null;
                var name = (string)args![0]!;
                if (!endpoints.TryGetValue(name, out var ipc))
                    endpoints[name] = ipc = (Endpoint)DispatchProxy.Create(method.ReturnType, typeof(Endpoint));
                return ipc;
            };
            using var trip = new PathfinderTravel(pi);
            using var rival = new PathfinderTravel(pi);
            var owner = "Wayfinder";
            bool moving = false, sparrow = false;
            int submissions = 0, stops = 0;
            Action<bool,string>? complete = null;
            endpoints["Sparrow.Busy"].Func = () => sparrow;
            endpoints["Pathfinder.Version"].Func = () => 1;
            endpoints["Pathfinder.Ready"].Func = () => true;
            endpoints["Pathfinder.Asker"].Func = () => owner;
            endpoints["Pathfinder.Travelling"].Func = () => moving;
            endpoints["Pathfinder.Finished"].Call = (method, args) =>
            {
                var cb = (Action<bool,string>)args![0]!;
                if (method.Name == "Subscribe") complete += cb;
                if (method.Name == "Unsubscribe") complete -= cb;
                return null;
            };
            endpoints["Pathfinder.Stop"].Func = () => { ++stops; moving = false; return ""; };
            endpoints["Pathfinder.GoTo"].Func = (uint area, Vector3 destination) =>
            {
                ++submissions;
                if (moving && outcome == "拒绝") return "无法更改";
                if (moving) complete!(false, "旧行程已结束");
                moving = true;
                return "";
            };
            Check(trip.GoTo(130, Vector3.One) == PathfinderResult.Running &&
                rival.GoTo(130, Vector3.One) == PathfinderResult.Busy, "同行程只能由一个控制器持有");
            if (outcome == "另一个调用者") owner = "LocalToolkit";
            sparrow = outcome == "快雀占用";
            var result = trip.TryRetarget(130, new(15, 0, 8));
            if (outcome == "成功")
            {
                Check(result == PathfinderResult.Running && trip.Poll() == PathfinderResult.Running &&
                    submissions == 2 && stops == 0, "同步旧回执不会触发失败或下发停止");
                moving = false;
                complete!(true, "新落点");
                Check(trip.Poll() == PathfinderResult.Arrived && !trip.Active, "新回执单独确认");
            }
            else if (outcome == "拒绝")
                Check(result == PathfinderResult.Failed && stops == 1 && trip.Releasing &&
                    rival.Busy && !rival.Releasing, "拒绝后只释放本次行程，等待交接");
            else
                Check(result == PathfinderResult.Interrupted && submissions == 1 && !trip.Active &&
                    stops == (sparrow ? 1 : 0), outcome + " 不改对方的目标");
            trip.Stop();
            Check(trip.TryRetarget(130, Vector3.UnitZ) == PathfinderResult.None, "停止后旧行程不复活");
        }
    }
}
