using System.Numerics;
using LocalToolkit;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Arrival()
    {
        const long start = 13_671;
        var idle = new NavigationStatus(NavigationState.Idle, CanRoute: true);
        var clear = new NavigationSnapshot(idle, idle, idle);
        var ours = clear with { Realm = new(NavigationState.Moving, Own: true) };
        var ack = new TaskCompletionSource();
        var stop = new ArrivalStop(ack.Task, start);

        // 23:34:13.671 issued the stop. MTR reported cancellation at .688.
        Check(stop.Check(start, ours, true, out _) == TravelState.Waiting, "停步当帧仍持有自有路线");
        Check(stop.Check(start + 10, clear, true, out _) == TravelState.Waiting, "先空闲仍需等回执");
        ack.SetResult();
        Check(stop.Check(start + 17, ours, true, out _) == TravelState.Waiting, "先回执仍需等空闲");
        Check(stop.Check(start + 200, clear, true, out _) == TravelState.Arrived, "船员交互前释放已确认");
        Check(new ArrivalStop(Task.CompletedTask, start).Check(start, clear, true, out _) == TravelState.Waiting,
            "同步回执也不在同帧继续");
        Check(stop.Check(start + 200, clear, false, out _) == TravelState.Blocked, "不能继续使用更换后的导航实例");

        var loading = clear with { Realm = new(NavigationState.Loading), Navex = new(NavigationState.Loading) };
        Check(stop.Check(start + 181, loading, true, out _) == TravelState.Arrived &&
            WayRoute.Select(loading, false, false) == NavigationEngine.Vnav, "换区后 MTR 正在建图，确认停步后可改用就绪的地面引擎");
        Check(stop.Check(start + 181, loading, false, out _) == TravelState.Blocked &&
            stop.Check(start + 181, loading with { Vnav = new(NavigationState.Moving) }, true, out _) == TravelState.Blocked &&
            stop.Check(start + 181, loading with { Realm = default }, true, out _) == TravelState.Blocked,
            "建图时更换导航实例、其他路线占用或插件失联仍中止交互");
        var delayed = new TaskCompletionSource();
        var waiting = new ArrivalStop(delayed.Task, start);
        Check(waiting.Check(start + 181, loading, true, out _) == TravelState.Waiting,
            "建图状态仍须收到停步确认");
        foreach (var other in new[] { NavigationState.Moving, NavigationState.Calculating,
                     NavigationState.Paused, NavigationState.Unknown })
        {
            var busy = new NavigationStatus(other);
            Check(waiting.Check(start + 200, clear with { Realm = busy }, true, out _) == TravelState.Blocked &&
                  waiting.Check(start + 200, ours with { Vnav = busy }, true, out _) == TravelState.Blocked &&
                  waiting.Check(start + 200, ours with { Navex = busy }, true, out _) == TravelState.Blocked,
                $"回执等待期间让出其他路线 {other}");
        }
        Check(waiting.Check(start + 1499, ours, true, out _) == TravelState.Waiting &&
              waiting.Check(start + 1500, ours, true, out _) == TravelState.Blocked, "等待不得重置超时");
        Check(stop.Check(start + 2000, clear, true, out _) == TravelState.Blocked, "迟到回执不能恢复交互");
        var error = Task.FromException(new InvalidOperationException());
        _ = error.Exception;
        foreach (var task in new[] { error, Task.FromCanceled(new CancellationToken(true)) })
            Check(new ArrivalStop(task, start).Check(start + 200, clear, true, out _) == TravelState.Blocked,
                "停止请求异常或取消不得执行交互");

        var q = new QuestEntry(68552, "示例", 1);
        var target = new Objective(1024622, 42, "目标", 613, new(102, 1, -551), GoalKind.Talk, 95, "测试");
        var expedition = new Expedition();
        expedition.Start(q, 1, 613, RouteMode.Continuous, start - 1000);
        Intent Step(long time) => expedition.Tick(q, 1, false, 613,
            target.Position + (time < start ? Vector3.UnitX * 8 : Vector3.Zero), [target], time).Intent;
        Check(Step(start - 400) == Intent.Travel && Step(start) == Intent.Wait &&
              expedition.State == Journey.Travelling, "普通目标抵达先停步复核");
        Check(waiting.Check(start + 660, ours, true, out _) == TravelState.Waiting &&
              expedition.State == Journey.Travelling, "回执慢于普通交互的 450 毫秒稳定窗口时不提交");
        delayed.SetResult();
        Check(waiting.Check(start + 880, clear, true, out _) == TravelState.Arrived &&
              Step(start + 880) == Intent.Use && Step(start + 1100) == Intent.Watch, "普通交互释放后只提交一次");
        expedition.Pause("收到手动操作");
        Check(Step(start + 1320) == Intent.Wait && !expedition.Active, "手动接管后不重新启动");
    }
}
