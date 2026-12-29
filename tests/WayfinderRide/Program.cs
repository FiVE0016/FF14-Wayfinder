using Wayfinder;
using static Wayfinder.RideDecision;

var g = new RidePolicy();
var foot = new RideSample(12, 132, false);
var riding = foot with { Mounted = true };
var count = 0;
void Check(bool valid, string context)
{
    if (!valid) throw new InvalidOperationException($"{context} · {g.Status}");
    ++count;
}
void Expect(bool up, RideSample snapshot, long at, RideDecision expected, string reason) =>
    Check(g.Observe(up, snapshot, at) == expected, reason);

Check(!g.Pending && !g.Submitted, "启动时待命");
Check(RidePolicy.AwaitRelease(3, 1, 100) && !RidePolicy.AwaitRelease(1, 0, 100) &&
    !RidePolicy.AwaitRelease(1, 2, 100) && !RidePolicy.AwaitRelease(3, 1, 0) &&
    !RidePolicy.AwaitRelease(1, uint.MaxValue, 1400) && !RidePolicy.AwaitRelease(uint.MaxValue, 1, 1400),
    "启动时仅等待原方向键松开，不吞掉转向、取消或持续移动");
Check(RidePolicy.MayCarry(236, true, false, 0) && RidePolicy.MayCarry(236, true, true, 236),
    "普通自用坐骑可启动，启动后沿用同一坐骑");
Check(!RidePolicy.MayCarry(0, true, false, 0) && !RidePolicy.MayCarry(236, false, false, 0) &&
      !RidePolicy.MayCarry(236, true, true, 0) && !RidePolicy.MayCarry(233, true, true, 236),
    "无坐骑编号、特殊状态、启动后手动上马或换坐骑均不接管");
foreach (var up in new[] { true, false })
{
    var original = up ? foot : riding;
    var done = up ? riding : foot;
    foreach (var unsafeState in new[] {
        original with { Actor = 0 }, original with { Zone = 0 }, original with { Manual = true },
        original with { Restricted = true } })
    {
        g.Reset();
        Expect(up, unsafeState, 500, Stop, "手动优先和载具保护");
        Expect(up, original, 2000, Stop, "暂停不可自行恢复");
        Check(!g.Pending && !g.Submitted, "拒绝不产生请求");
    }
    foreach (var waiting in new[] { original with { Busy = true }, original with { Airborne = true },
        original with { Transition = true }, original with { Moving = true }, original with { Locked = true } })
    {
        g.Reset();
        Expect(up, original, 200, Wait, "等待停稳");
        Expect(up, waiting, 800, Wait, "状态变化禁止动作");
        Expect(up, original, 1400, Wait, "重新确认稳定时间");
        Expect(up, original, 1799, Wait, "着陆未满四百毫秒禁止操作");
        Expect(up, original, 1800, Submit, "确认落地");
        Check(g.Pending && g.Submitted, "发出请求，等待确认");
        g.Receipt(true);
        for (var t = 1950; t < 3150; t += 250)
            Expect(up, original, t, Wait, "已提交但未生效时不重发");
        Expect(up, done with { Transition = true }, 3250, Wait, "上马读条结束仍在转换");
        Expect(up, done, 3350, Wait, "状态变化需稳定");
        Expect(up, done, 3700, Ready, "确认当前状态");
        Check(!g.Pending, "确认后解除等待");
        Expect(up, original, 4000, Stop, "玩家接管后不夺回");
    }
    foreach (var changed in new[] { original with { Actor = 42 }, original with { Zone = 52 },
                                    original with { Manual = true } })
    {
        g.Reset();
        Expect(up, original, 50, Wait, "记录角色区域");
        Expect(up, changed, 600, Stop, "身份变化或手动操作立即停止");
    }
    g.Reset();
    Expect(up, original, 600, Wait, "提交前核验");
    Expect(up, original, 1200, Submit, "仅提交一次");
    g.Receipt(false);
    Expect(up, original, 2600, Stop, "未受理不自动重试");
    Check(!g.Pending, "未受理清理等待");
    g.Reset();
    Expect(up, original, 2000, Wait, "准备动作");
    Expect(up, original, 2560, Submit, "提交待确认");
    g.Receipt(true);
    Expect(up, original, 12000, Stop, "超时不重发");
    g.Reset();
    Expect(up, done, 100, Ready, "已有状态不提交");
    Check(!g.Submitted, "无需动作时不计为提交");
}
g.Reset();
Expect(true, foot with { Allowed = false }, 100, Stop, "未解锁不调用");
g.Reset();
Expect(false, riding with { Airborne = true }, 10, Wait, "禁止飞行中跳下");
Expect(false, riding with { Airborne = true }, 10010, Stop, "悬停时等待超时");
Check(!g.Submitted, "空中始终没有跳下请求");
g.Reset();
Expect(true, foot, 0, Wait, "单段仅一次上马");
Expect(true, foot, 520, Submit, "提交上马");
g.Receipt(true);
Expect(true, riding, 2450, Wait, "角色状态核对");
Expect(true, riding, 3000, Ready, "已上马");
Expect(false, riding, 20300, Wait, "目标附近停稳后可下马");
Expect(false, riding, 20900, Submit, "提交下马");
g.Receipt(true);
Expect(false, foot, 21200, Wait, "下马等待");
Expect(false, foot, 21750, Ready, "步行状态稳定，允许交互");
Expect(true, foot, 23000, Stop, "同一段不重新上马");
Console.WriteLine($"PASS WayfinderRide · {count} 项");
