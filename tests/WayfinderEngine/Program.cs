using System.Numerics;
using Wayfinder;

var count = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    count++;
}

var q = new QuestEntry(68309, "购物高手", 1);
var npc = new Objective(1000001, 72, "目标", 132, new(60, 22, 80), GoalKind.Talk, 92, "测试");
var remote = npc.Position + Vector3.UnitX * 10;
Expedition Start(RouteMode mode = RouteMode.Continuous)
{
    var exp = new Expedition();
    exp.Start(q, 1, 132, mode, 1000);
    return exp;
}
Decision Step(Expedition exp, long time, ulong token = 1, Objective[]? goals = null, Vector3? position = null) =>
    exp.Tick(q, token, false, 132, position ?? npc.Position, goals ?? [npc], time);
Expedition Submit()
{
    var exp = Start();
    Check(Step(exp, 1500).Intent == Intent.Wait, "到达先等候");
    Check(Step(exp, 2000).Intent == Intent.Use, "复核后首次交互");
    return exp;
}

foreach (var m in new[] { RouteMode.Lead, RouteMode.OneStep, RouteMode.Continuous })
{
    var fly = Start(m);
    Check(fly.Tick(q, 1, false, 132, npc.Position, [npc], 1700, requireLanding: true).Intent == Intent.Travel &&
        fly.Tick(q, 1, false, 132, npc.Position + Vector3.UnitY, [npc], 2300, requireLanding: true).Intent == Intent.Travel,
        "空中或骑乘起步，零距离也先交给三维路线降落");
    Check(fly.Arrive(132, 2800) && Step(fly, 3500).Intent == Intent.Wait, "稳定落地再复核");
    Check(m == RouteMode.Lead ? !fly.Active : Step(fly, 4100).Intent == Intent.Use, "带路不点人，任务落地才交互");
}

var e = new Expedition();
Check(Step(e, 5000).Intent == Intent.Wait && !e.Active, "默认不执行");
e.Start(q, 0, 132, RouteMode.Continuous, 1000);
Check(!e.Active, "没有进度不可运行");
foreach (var invalid in new[] {
    npc with { Kind = GoalKind.Fight }, npc with { Kind = GoalKind.Special }, npc with { Kind = GoalKind.Unknown },
    npc with { DataId = 0 }, npc with { Territory = 130 }, npc with { Confidence = 79 },
    npc with { Position = Vector3.Zero }, npc with { Position = new(float.NaN) }, npc with { Position = new(float.PositiveInfinity) },
})
{
    e = Start();
    Check(Step(e, 1600, goals: [invalid]).Intent == Intent.Wait &&
        Step(e, 3500, goals: [invalid]).Intent == Intent.Wait && !e.Active, $"拒绝错误目标 {invalid}");
}
e = Start();
Check(Step(e, 1300, position: remote).Intent == Intent.Wait, "启动等待");
Check(Step(e, 1600, position: remote).Intent == Intent.Travel, "距离不够先带路");
Check(Step(e, 1900, goals: [npc with { ObjectId = 178 }]).Intent == Intent.Wait, "不切换到不同实例");
Step(e, 3900, goals: [npc with { ObjectId = 178 }]);
Check(!e.Active, "丢失目标时停止");
e = Start();
Step(e, 1500, position: remote);
Step(e, 2000, goals: [npc with { ObjectId = 0 }]);
Check(!e.Active, "停止追踪已离开视野的目标");
e = Submit();
for (var i = 1; i <= 18; i++)
    Check(Step(e, 2000 + i * 240).Intent == Intent.Watch, "没有进度变化时禁止重试");
Step(e, 48000);
Check(!e.Active && e.State == Journey.Paused, "交互超时停止");
e = Submit();
e.DialogProgress(44000);
Check(Step(e, 49000).Intent == Intent.Watch && e.Steps == 0, "已核实的长对白延长等待，不计任务进度");
Step(e, 90000);
Check(!e.Active, "对白停止推进后仍须超时");
e = Submit();
foreach (long at in new long[] { 40000, 80000, 120000, 160000 })
{
    Check(Step(e, at).Intent == Intent.Watch, "连续核实对白");
    e.DialogProgress(at);
}
Step(e, 182000);
Check(!e.Active && e.Steps == 0, "对白不可绕过单步骤总时限");
e = Submit();
Step(e, 2300, 2);
Check(Step(e, 2500, 1).Intent == Intent.Watch && e.Steps == 0, "进度变化后回滚不重复提交");
Step(e, 3100, 2);
Step(e, 3500, 2);
Check(e.Active && e.Steps == 1, "稳定变化计数一次");
Step(e, 4200, 2);
Step(e, 6400, 2, [npc with { ObjectId = 999 }]);
Check(!e.Active, "仅变量变化时禁止对同地点刷新对象重复交互");
e = Submit();
Step(e, 2400, 2);
Step(e, 2800, 2);
var other = npc with { DataId = 1000002, ObjectId = 999, Position = remote };
Check(Step(e, 3400, 2, [npc, other]).Goal == other, "同阶段可以前往另一个任务点");
e = Submit();
var q2 = q with { Sequence = 2 };
foreach (var t in new[] { 2400, 2800, 3300 })
    e.Tick(q2, 3, false, 132, npc.Position, [npc], t);
Check(e.Tick(q2, 3, false, 132, npc.Position, [npc], 3900).Intent == Intent.Use, "下一阶段可再次接触同一目标");
e = Start(RouteMode.Lead);
Step(e, 1600, position: remote);
Check(Step(e, 2200).Intent == Intent.Wait && !e.Active, "仅带路停在交互前");
e = Start(RouteMode.OneStep);
Step(e, 1500);
Step(e, 2000);
Step(e, 2400, 2);
Step(e, 2800, 2);
Check(!e.Active && e.Steps == 1, "单步在确认进度后停止");
e = Start();
var visit = npc with { Kind = GoalKind.Visit, ObjectId = 0, DataId = 0 };
foreach (var t in new[] { 1600, 2200, 3100, 7600 })
    Check(Step(e, t, goals: [visit]).Intent == Intent.Wait, "到达位置不点击");
Check(!e.Active, "位置触发超时");
foreach (var done in new[] { false, true })
{
    e = Submit();
    e.Tick(null, 0, done, 132, remote, [], 2600);
    Check(e.State == (done ? Journey.Complete : Journey.Paused), "任务消失不能代替游戏完成确认");
}
e = Start();
e.Tick(q, 1, false, 128, remote, [npc], 2000);
Check(!e.Active, "换区即停");
e = Start();
e.Pause("手动接管");
Check(Step(e, 2100).Intent == Intent.Wait && !e.Active && e.Status == "手动接管", "手动暂停不会自行恢复");
var abroad = npc with { Territory = 140, ObjectId = 0 };
var alternative = abroad with { Territory = 141, DataId = 1500000 };
e = Start();
Check(e.Preview([abroad], 132, remote) == null, "关闭自动换区时不跨区");
e.CrossZones = true;
Check(e.Preview([npc, abroad], 132, remote) == npc, "本区优先");
Check(e.Preview([abroad, alternative], 132, remote) == null, "不猜测多个外区目标");
Check(e.Preview([abroad with { Confidence = 65 }], 132, remote) == null, "弱证据不能触发跨区");
Check(e.Preview([abroad with { Kind = GoalKind.Special }], 132, remote) == null, "特殊步骤不自动付费");
Check(e.Preview([abroad with { Territory = 0 }], 132, remote) == null, "空区域无效");
Check(!e.Arrive(140, 1400), "未发起前禁止伪造换区");
Check(Step(e, 1600, goals: [abroad]).Intent == Intent.Travel, "坐标相同仍须跨区");
Check(!e.Arrive(141, 1800), "不能用中途地图接续");
Check(e.Arrive(140, 700000), "长途不计作旧步骤超时");
Check(e.Current(q, 1) && !e.Current(q2, 1) && !e.Current(q, 2), "验证阶段和进度变量");
var localGoal = abroad with { ObjectId = 888 };
Check(e.Tick(q, 1, false, 140, npc.Position, [localGoal], 700100).Intent == Intent.Wait, "落地后重验");
Check(e.Tick(q, 1, false, 140, npc.Position, [localGoal], 700500).Intent == Intent.Wait, "等待目标稳定");
Check(e.Tick(q, 1, false, 140, npc.Position, [localGoal], 701000).Intent == Intent.Use &&
    e.Steps == 0, "换区后才使用现场对象，换区不计进度");
foreach (var mode in new[] { RouteMode.Lead, RouteMode.OneStep, RouteMode.Continuous })
{
    e = Start(mode);
    e.CrossZones = true;
    Step(e, 1500, goals: [abroad]);
    Check(e.Arrive(140, 9000), "跨区目标确认");
    Check(e.Tick(q2, 8, false, 140, npc.Position, [alternative], 9300).Intent == Intent.Wait, "抵达后不执行旧步骤");
    e.Tick(q2, 8, false, 140, npc.Position, [alternative], 9800);
    Check(e.Steps == 1 && e.Active == (mode == RouteMode.Continuous), "只有连续模式自动接下一阶段");
    if (e.Active)
        Check(e.Tick(q2, 8, false, 140, npc.Position, [alternative], 10500).Intent == Intent.Travel, "支持连续跨区");
}
e = Start();
e.CrossZones = true;
Step(e, 1500, goals: [abroad]);
e.Pause("手动停止");
Check(!e.Arrive(140, 7000) && !e.Active, "手动停止后的迟到回执不能恢复");
Passage Trip(Transport t = Transport.Realm) => new(t, 35, 132, abroad, 500);
var trip = Trip();
Check(trip.Observe(0, 0, true, default, 2000) == TravelState.Waiting, "读图期间不需要角色");
Check(trip.Observe(35, 134, false, remote, 2200) == TravelState.Waiting, "中间区等待");
Check(trip.Observe(35, 134, false, remote, 4000) == TravelState.Moving && trip.Changes == 1, "中间区继续原行程");
Check(!trip.CanResume(134, remote), "中间区不可续接");
Check(trip.Observe(35, 140, false, remote, 5000) == TravelState.Waiting, "目标区稳定等待");
Check(trip.Observe(35, 140, false, npc.Position, 6600) == TravelState.Moving && trip.Changes == 2, "第二次换区");
Check(trip.CanResume(140, npc.Position) && !trip.CanResume(140, remote), "实际落地复核三维距离");
Check(trip.MayFinishLanding(140, npc.Position) && !trip.MayFinishLanding(140, remote), "到访提前结算仅准近处完成落地");
Check(!trip.OwnRide, "MTR 归还控制后不自行补下马");
Check(trip.Observe(35, 141, false, npc.Position, 7200) == TravelState.Blocked, "抵达后偏离停止");
trip = Trip();
Check(trip.Observe(90, 132, false, remote, 2000) == TravelState.Blocked, "角色身份变化立即停止");
trip = Trip();
trip.Observe(0, 0, true, default, 600);
Check(trip.Observe(0, 0, true, default, 92000) == TravelState.Blocked, "读图超时");
trip = Trip();
trip.Observe(35, 134, false, remote, 700);
Check(trip.Observe(35, 132, false, remote, 1400) == TravelState.Blocked, "禁止往返循环");
Check(Trip().Observe(35, 132, false, remote, 601000) == TravelState.Blocked, "总行程超时");
trip = Trip(Transport.Direct);
Check(trip.Observe(35, 134, false, remote, 2000) == TravelState.Blocked, "直达不允许中间地图");
trip = Trip(Transport.Direct);
Check(trip.Observe(35, 132, false, remote, 32000) == TravelState.Blocked, "原生传送超时不重发");
trip = Trip(Transport.Direct);
trip.Observe(35, 140, false, remote, 2000);
Check(trip.CanResume(140, remote) && !trip.OwnRide, "原生落点只续接寻路，不能代替任务目标");
Check(!trip.ProgressConfirmed(41, 3000) && !trip.ProgressConfirmed(42, 3600) &&
    !trip.ProgressConfirmed(42, 3800) && trip.ProgressConfirmed(42, 4100), "跨区进度防抖");
trip = Trip(Transport.Ride);
Check(!trip.OwnRide, "未骑上时不请求下马");
trip.Riding = true;
Check(trip.OwnRide, "仅自动地面骑乘允许处理下马");
var hint = npc with { Kind = GoalKind.Special, Confidence = 65 };
e = Start(RouteMode.Lead);
Check(e.ForMode(RouteMode.Lead, [hint], 132, remote) == hint, "唯一特殊物品目标可仅带路");
Check(e.ForMode(RouteMode.OneStep, [hint], 132, remote) == null &&
      e.ForMode(RouteMode.Continuous, [hint], 132, remote) == null, "带路不会解锁其他模式");
Check(e.Reason(RouteMode.Continuous, [hint], 132, remote).Contains("仅带路"), "给出可用模式提示");
Check(Step(e, 1600, goals:[hint], position:remote).Intent == Intent.Travel, "带路启动");
Check(Step(e, 2200, goals:[hint]).Intent == Intent.Wait && !e.Active, "到达后禁止自动交互");
e = Start(RouteMode.Lead);
var battle = hint with { Kind = GoalKind.Fight, DataId = 0, Confidence = 60 };
Check(e.ForMode(RouteMode.Lead, [battle], 132, remote) == null, "不猜测战斗区域");
Check(e.ForMode(RouteMode.Lead, [battle with { Marked = true }], 132, remote) != null, "实时标记允许带路");
e.CrossZones = true;
var foreign = hint with { Territory = 130 };
Check(e.ForMode(RouteMode.Lead, [foreign], 132, remote) == null, "跨区需标记");
Check(e.ForMode(RouteMode.Lead, [foreign with { Marked = true }], 132, remote) != null, "跨区带路可用");
Check(e.ForMode(RouteMode.Lead, [hint, battle], 132, remote) == null, "不自动选择多个候选");
foreach (var forbidden in new[]{hint with { Confidence=45 }, hint with { Position = Vector3.Zero },
        hint with { Position = new(float.NaN) }, hint with { Kind = GoalKind.Visit },hint with { Territory = 0 }})
    Check(e.ForMode(RouteMode.Lead, [forbidden], 132, remote) == null, "拒绝无效带路线索");
Console.WriteLine($"PASS WayfinderEngine · {count} 项");
