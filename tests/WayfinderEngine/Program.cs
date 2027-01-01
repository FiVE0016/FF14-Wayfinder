using System.Numerics;
using Wayfinder;

FieldCombatTests.HuntLanding();
if (args is ["--hunt-landing"]) return;
FieldCombatTests.Run();
var count = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    count++;
}

var q = new QuestEntry(68309, "购物高手", 1);
{
    var extra = new QuestEntry(68310, "仍在列表", 4);
    var hidden = new QuestEntry(68311, "未命中", 2);
    var ledger = new List<QuestEntry> { q, extra, hidden, q with { Sequence = 4 }, q with { Id = 0 }, extra with { Sequence = 0 } };
    var jobs = new AcceptedBatch(7, ledger.Where(item => item != hidden), false);
    ledger.Clear();
    ledger.Add(hidden);
    Check(jobs.Owner == 7 && !jobs.Map && jobs.Total == 2 && jobs.Current == q && !jobs.Launched,
        "只按点击时可见的已接顺序去重，过滤未登记和无效条目，不追加新接任务");
    Check(!jobs.Missing(10) && !jobs.Missing(3800), "任务日志短暂中断并不消耗列表项");
    jobs.Present();
    Check(!jobs.Missing(5000) && jobs.Missing(9000), "任务持续不在日志才允许暂放");
    jobs.Present();
    jobs.Launched = true;
    for (var t = 9000; t < 23000; t += 500)
        Check(!jobs.Stalled(t, 1, true), "给任务标记保留出现时间");
    Check(!jobs.Stalled(60000, 1, true) && !jobs.Stalled(60500, 1, false),
        "读图、战斗、窗口或移动的时长均不计为无进度");
    for (var t = 61000; t < 76000; t += 500)
        Check(!jobs.Stalled(t, 1, true), "恢复后重新观察");
    Check(!jobs.Stalled(76000, 2, true), "真实进度变化后重新计算等待时间");
    for (var t = 77000; t < 91000; t += 1000)
        Check(!jobs.Stalled(t, 2, true), "下一步保留自动恢复机会");
    Check(jobs.Stalled(91000, 2, true), "持续无法定位可暂放，推进队列");
    jobs.Finish(false);
    Check(!jobs.Launched && !jobs.Done && jobs.Current == extra && jobs.Completed == 0 &&
        jobs.Deferred.SequenceEqual([q.Id]) && !jobs.Stalled(91100, 2, true), "暂放不算完成，下一项不继承等待计时");
    jobs.Finish(true);
    jobs.Finish(true);
    Check(jobs.Done && jobs.Completed == 1 && jobs.Deferred.Count == 1, "列表末尾不循环，不重复计数");
    Check(new AcceptedBatch(0, [q], false).Done && new AcceptedBatch(1, [], true).Done, "没有有效角色或空队列时不启动");
    foreach (var local in new[] { true, false })
    {
        var follow = new AcceptedBatch(7, [q, extra, hidden], local) { Launched = true };
        Check(!follow.Prioritize(hidden), "当前任务尚未结束不能切换后续");
        follow.Finish(true);
        Check(!follow.Prioritize(q) && !follow.Prioritize(q with { Id = 0 }) &&
              !follow.Prioritize(hidden with { Sequence = 0 }), "已执行任务和无效登记不得回队");
        Check(follow.Prioritize(hidden with { Sequence = 3 }) && follow.Current.Id == hidden.Id &&
              follow.Current.Sequence == 3 && follow.Total == 3, "已接后续提前执行且保持唯一");
        follow.Finish(false);
        Check(!follow.Prioritize(hidden) && follow.Current == extra && follow.Completed == 1,
            "副本暂放的后续不再插队，返回原来的下一项");
        follow.Finish(true);
        var newlyAccepted = new QuestEntry(68312, "下一阶段", 1);
        Check(follow.Done && follow.Prioritize(newlyAccepted) && !follow.Done &&
              follow.Current == newlyAccepted && follow.Total == 4, "列表末尾仍可追加刚接取的后续");
        follow.Finish(true);
        Check(follow.Done && follow.Completed == 3 && follow.Deferred.SequenceEqual([hidden.Id]),
            "后续任务只计一次，保留原有暂放记录");
    }
    var mapJobs = new AcceptedBatch(7, [q, extra], true);
    mapJobs.Finish(true);
    mapJobs.Finish(false);
    Check(mapJobs.Map && mapJobs.Done && mapJobs.Completed == 1 && mapJobs.Deferred.SequenceEqual([extra.Id]),
        "地图批次仅交还未完成的已接任务编号");
}
{
    var engine = new Expedition();
    engine.Start(q, 123, 132, RouteMode.Continuous, 1000);
    Check(engine.WaitingForCompletion(true, 1500) && engine.WaitingForCompletion(true, 5499) &&
          !engine.WaitingForCompletion(true, 5500), "日志先消失时最多给完成标记四秒到账");
    Check(!engine.WaitingForCompletion(false, 5600) && engine.WaitingForCompletion(true, 5700),
          "恢复日志清空先前间隔");
    engine.Pause("已停止");
    Check(!engine.WaitingForCompletion(true, 5800), "停止后不再等待后续");
    engine.Start(q, 123, 132, RouteMode.OneStep, 5900);
    Check(!engine.WaitingForCompletion(true, 6000), "单步不自动续接");
}
var npc = new Objective(1000001, 72, "目标", 132, new(60, 22, 80), GoalKind.Talk, 92, "测试");
var remote = npc.Position + Vector3.UnitX * 10;
{
    var salvage = npc with { Kind = GoalKind.Interact, Territory = 896, Position = new(-679,335,-308) };
    var link1 = FactoryLink.Next(896, new(-499,484,268), salvage);
    var link2 = FactoryLink.Next(896, new(-500,464,215), salvage);
    var link3 = FactoryLink.Next(896, new(-500,401,17), salvage);
    Check(link1 is { Index: 1 } a && a.AtStart(new(-500,484,221)) && a.Departed(new(-500,464,215)) &&
        !a.AtStart(new(-504,484,221)), "工厂第一处仅沿中央通道下行");
    Check(link2 is { Index: 2 } b && b.AtStart(new(-500,424,25)) && b.Departed(new(-500,401,17)) &&
        !b.AtStart(new(-500,464,25)), "第二段核实上下层高度");
    Check(link3 is { Index: 3 } c && c.AtStart(new(-558,383,-139)) && !c.AtStart(new(-556,383,-139)) &&
        c.Departed(new(-566,353,-241)), "滑道入口须在实际触发区中心附近");
    Check(link1!.Value.Landed(new(-500,464,215)) && link2!.Value.Landed(new(-500,401,17)) &&
        !link3!.Value.Landed(new(-558,383,-153)) && !link3.Value.Landed(new(-558,362,-223)) &&
        link3.Value.Landed(new(-566,353,-241)), "滑行期间不算路，落点逐层确认");
    Check(FactoryLink.Next(896, new(-566,353,-241), salvage) == null &&
        FactoryLink.Next(882, new(-499,484,268), salvage) == null &&
        FactoryLink.Next(896, new(-499,484,268), npc) == null, "目标层及其他区域不触发");
    var back = salvage with { DataId = 2010879, Name = "移动到第一区", GateTo = 896 };
    var warp = new Expedition();
    warp.Start(q, 1, 896, RouteMode.Continuous, 1000);
    warp.Tick(q, 1, false, 896, back.Position, [back], 1600);
    warp.Tick(q, 1, false, 896, back.Position, [back], 2200);
    Vector3 exit = new(-494, 484, 247);
    Check(warp.BeginSceneLoad(true, 99, 2500) &&
        !warp.CheckSceneLoad(99, 896, q, 1, false, 2900, back.Position) &&
        !warp.CheckSceneLoad(99, 896, q, 1, false, 3700, back.Position) &&
        !warp.CheckSceneLoad(99, 896, q, 1, false, 3900, exit) &&
        warp.CheckSceneLoad(99, 896, q, 1, false, 4600, exit) && warp.Steps == 0,
        "同地图传送两次黑屏之间的原坐标不能当作到达");
    Check(AreaGate.Confirm(back, "要前往第一区吗？") && !AreaGate.Confirm(back, "要前往第四区吗？") &&
        !AreaGate.Confirm(back with { DataId = 2010881 }, "要前往第一区吗？"), "按具体交互物核对同图返回入口");
}
{
    var gate = new Objective(2010832, 51, "进入机械遗迹坑道", 814, npc.Position,
        GoalKind.Interact, 92, "", GateTo: 895);
    var gateTrip = new Expedition { CrossZones = true };
    gateTrip.Start(q, 1, 814, RouteMode.Continuous, 1000);
    gateTrip.Tick(q, 1, false, 814, gate.Position, [gate], 1500);
    Check(gateTrip.Tick(q, 1, false, 814, gate.Position, [gate], 2100).Intent == Intent.Use &&
        gateTrip.AtGate && gateTrip.BeginSceneLoad(true, 99, 2300), "确认入口后可切换区域");
    Check(!gateTrip.CheckSceneLoad(99, 814, q, 1, false, 2500) &&
        !gateTrip.CheckSceneLoad(99, 895, q, 1, false, 3100) &&
        gateTrip.CheckSceneLoad(99, 895, q, 1, false, 3750) && gateTrip.State == Journey.Planning &&
        gateTrip.Steps == 0, "坑道换区不计任务进度，同阶段继续");
    Check(AreaGate.Confirm(gate, "要进入机械遗迹坑道吗？") &&
        !AreaGate.Confirm(gate, "要支付100金币进入机械遗迹坑道吗？") &&
        !AreaGate.Confirm(gate, "要进入复制工厂废墟吗？") &&
        !AreaGate.Confirm(gate with { DataId = 2010855 }, "要进入机械遗迹坑道吗？") &&
        !AreaGate.Confirm(gate with { ObjectId = 0 }, "要进入机械遗迹坑道吗？"), "仅确认当前免费入口");
    var objects = new[] { gate with { Territory = 896, GateTo = 0, DataId = 2011456, AllRequired = true },
        gate with { Territory = 896, GateTo = 0, DataId = 2011457, AllRequired = true } };
    Check(gateTrip.Preview(objects, 895, gate.Position) != null &&
        AreaGate.Next(895, objects, false) == null && AreaGate.Next(896, objects, true) == null &&
        AreaGate.Next(814, objects, true)?.To == 895, "同地图必需调查点可选入口，保留禁止换区");
}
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
    exp.MarkRequested(2000);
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

{
    var actor = npc with { Kind = GoalKind.TurnIn };
    var hand = q with { Sequence = 255 };
    foreach (var submitted in new[] { false, true })
    {
        var turn = new Expedition();
        turn.Start(hand, 1, 132, RouteMode.Continuous, 1000);
        Decision At(long t) => turn.Tick(hand, 1, false, 132, actor.Position, [actor], t);
        Check(At(1500).Intent == Intent.Wait && At(2050).Intent == Intent.Use, "首次联系交付人");
        turn.MarkRequested(2050);
        turn.ObserveResponse();
        if (submitted) turn.MarkSubmitted();
        turn.AfterDialogue(6500, false);
        Check(At(9500).Intent == Intent.Wait && At(10600).Intent == Intent.Wait, "已关闭的交付对话留出回执时间");
        Check(At(11200).Intent == (submitted ? Intent.Wait : Intent.Use), "仅未提交物品和奖励时重新找交付人");
        if (submitted) continue;
        turn.MarkRequested(11200);
        turn.AfterDialogue(16000, true);
        Check(At(22500).Intent == Intent.Wait && At(24000).Intent == Intent.Wait &&
            At(24600).Intent == Intent.Use, "第二次未交付延长核对间隔");
        turn.MarkRequested(24600);
        turn.AfterDialogue(30000, true);
        // The batch polls Stalled every frame. A single tick 25 seconds later
        // skips the entire deferral window and simulates a suspended client.
        var queue = new AcceptedBatch(7, [hand, new QuestEntry(68310, "下一项", 4)], false);
        for (var now = 30000; now <= 45000; now += 1000)
        {
            var waiting = At(now).Intent == Intent.Wait && turn.State == Journey.Planning && turn.Locked == null;
            Check(waiting && queue.Stalled(now, turn.Steps, waiting) == (now == 45000),
                "重试冷却期间给批次连续 15 秒的暂放机会");
        }
        queue.Finish(false);
        Check(queue.Deferred.SequenceEqual([hand.Id]) && queue.Current.Id == 68310,
            "批量执行保留未交付任务，继续下一项");
        Check(At(49999).Intent == Intent.Wait && At(50000).Intent == Intent.Wait &&
            At(50600).Intent == Intent.Use, "若队列因暂停未暂放，20 秒后才可重新核实");
    }

    var absent = npc with { Kind = GoalKind.Interact, ObjectId = 0, DataId = 2013913, Alternatives = true };
    var secondSite = absent with { DataId = 2013914, Position = remote };
    var sites = new[] { absent, secondSite };
    var search = Start();
    Step(search, 1600, goals: sites);
    Step(search, 7600, goals: sites);
    Check(Step(search, 8800, goals: sites) is { Intent: Intent.Travel, Goal.DataId: 2013914 },
        "三选一的现场对象未出现时尝试下一处");
    var loaded = secondSite with { ObjectId = 245 };
    Check(Expedition.Choose([absent, loaded], 132, npc.Position) == loaded, "优先有现场实物的候选点");
    var trigger = npc with { Kind = GoalKind.Fight, ObjectId = 0, DataId = 0, Confidence = 88 };
    var field = Start();
    Check(Step(field, 1500, goals: [trigger], position: remote).Intent == Intent.Travel &&
        Step(field, 2000, goals: [trigger]).Intent == Intent.Wait &&
        Step(field, 3000, goals: [trigger]).Intent == Intent.Wait &&
        field.State == Journey.AwaitProgress && field.Locked == trigger, "任务触发区域只进入待战，不当作对象点击");
    var fields = new[] { trigger with { Alternatives = true },
        trigger with { Alternatives = true, Position = remote } };
    field = Start();
    Step(field, 1500, goals: fields);
    Step(field, 14000, goals: fields);
    Check(Step(field, 15200, goals: fields) is { Intent: Intent.Travel, Goal: { } nextSite } &&
        nextSite.Position == remote, "同类任务怪有多处出没地点时依次搜寻");
    var item = loaded with { Alternatives = false, EventItemId = 2003566, Position = npc.Position };
    var action = Start();
    Step(action, 1500, goals: [item]);
    Check(Step(action, 2100, goals: [item]).Intent == Intent.Use, "现场任务道具动作");
    action.ItemUnavailable(2150, "动作未就绪", false);
    Check(Step(action, 3500, goals: [item]).Intent == Intent.Wait && Step(action, 3800, goals: [item]).Intent == Intent.Wait &&
        Step(action, 4400, goals: [item]).Intent == Intent.Use, "游戏拒绝道具请求后有间隔地重新核实");
    action.MarkSubmitted();
    action.AfterDialogue(11000, false);
    Check(Step(action, 13000, goals: [item]).Intent == Intent.Wait &&
        Step(action, 20000, goals: [item]).Intent == Intent.Wait && action.Locked == null,
        "已提交的任务道具不因交互结束重复使用");
}

// The original incident ended a successful walk 2.9 m from the NPC.
foreach (var kind in new[] { GoalKind.Talk, GoalKind.TurnIn, GoalKind.Interact })
{
    var target = npc with { Kind = kind, DataId = kind == GoalKind.Interact ? 2000001u : npc.DataId };
    var run = Start();
    Decision Reach(long time, float distance, bool allowed) =>
        run.Tick(q, 1, false, 132, target.Position + Vector3.UnitX * distance, [target], time, reachable: _ => allowed);
    Check(Reach(1500, 156, false).Intent == Intent.Travel && Reach(2000, 2.9f, true).Intent == Intent.Wait &&
        Reach(2500, 2.9f, true).Intent == Intent.Use, $"在旧阈值之外直接交互 {kind}");
    run.NotSent();
    run.Recheck(2550, "目标在实际发送前变化");
    Check(Reach(3500, 2.1f, false) is { Intent: Intent.Travel, Adjust: true } &&
        Reach(3750, 1.1f, true).Intent == Intent.Wait && Reach(4250, 1.1f, true).Intent == Intent.Use,
        $"游戏拒绝近距交互时重新站位，不消耗尚未提交的目标 {kind}");
    run.ObserveResponse();
    run.Recheck(4300, "已弹窗", retry: true);
    Check(Reach(7000, 2, true).Intent == Intent.Wait && Reach(11000, 2, true).Intent != Intent.Use,
        $"见到窗口后不得因任务延迟自动重交 {kind}");
    run = Start();
    Check(Reach(1500, 4, true).Intent == Intent.Wait && Reach(2010, 4, true).Intent == Intent.Use,
        $"由客户端确认更大交互范围 {kind}");
    run = Start();
    Check(Reach(1600, 2, true).Intent == Intent.Wait && Reach(2200, 2, false).Adjust &&
        Reach(2500, 2, true).Intent == Intent.Wait, $"交互前再次复核距离 {kind}");
}
{
    var travel = Start(RouteMode.Lead);
    Check(travel.Tick(q, 1, false, 132, npc.Position + Vector3.UnitX * 3, [npc], 1500,
        reachable: _ => throw new Exception("仅带路禁止试点")).Intent == Intent.Travel, "仅带路沿用原到达半径");
    var retry = Submit();
    retry.NoResponse(15000, npc.Position);
    Check(Step(retry, 18000) is { Intent: Intent.Travel, Adjust: true } &&
        Step(retry, 18300, position: npc.Position + Vector3.UnitX).Intent == Intent.Wait &&
        Step(retry, 18900, position: npc.Position + Vector3.UnitX).Intent == Intent.Use,
        "普通对话确无反馈，须先换位置再尝试");
}

{
    var site = npc with { DataId = 2012000, Kind = GoalKind.Interact };
    var near = npc.Position;
    var requestRun = Start();
    Decision Arrive(long time, ulong stamp = 1) =>
        requestRun.Tick(q, stamp, false, 132, near, [site], time, reachable: _ => true);
    Arrive(1500);
    Check(Arrive(2100).Intent == Intent.Use && Arrive(2400).Intent == Intent.Watch, "准备交互期间不重发");
    Arrive(2700, 2);
    Arrive(3200, 2);
    Check(Arrive(4000, 2).Intent == Intent.Wait && Arrive(4600, 2).Intent == Intent.Use,
        "请求尚未发出，其他进度变化不应消耗场景物件");
    requestRun = Start();
    Arrive(1500);
    Arrive(2100);
    long tick = 2200;
    foreach (var delay in new[] { 2500, 5000, 20000, 40000 })
    {
        requestRun.MarkRequested(tick);
        Check(Arrive(tick + 12000).Intent == Intent.Watch, "已发请求仍需核实回执");
        tick += 12100;
        requestRun.NoResponse(tick, near);
        tick += delay;
        Check(Arrive(tick - 100).Intent == Intent.Wait, "普通物件无回执先等待核实进度");
        if (delay <= 5000)
        {
            Check(Arrive(tick) is { Intent: Intent.Travel, Adjust: true }, "前两次无回执先换位，即便游戏报告当前可交互");
            near = near == npc.Position ? npc.Position + Vector3.UnitX : npc.Position;
        }
        else Check(Arrive(tick).Intent == Intent.Wait, "多次失败降低频率，不在同一处反复绕圈");
        Check(Arrive(tick + 200).Intent == Intent.Wait && Arrive(tick + 700).Intent == Intent.Use &&
            requestRun.Steps == 0, "重新站稳后再交互，连续失败不永久跳过");
        tick += 750;
    }
    requestRun.MarkRequested(tick);
    requestRun.NoResponse(tick + 13000, near);
    Arrive(tick + 13100, 2);
    Arrive(tick + 13500, 2);
    site = site with { ObjectId = site.ObjectId + 1 };
    Check(requestRun.Steps == 1 && Arrive(tick + 14500, 2).Goal == null && Arrive(tick + 75000, 2).Goal == null,
        "迟到的进度回执优先，原地点刷新对象不重复点");
    var stillThere = site with { AllRequired = true, ProgressVerified = true };
    Step(requestRun, tick + 77000, 2, [stillThere]);
    Step(requestRun, tick + 81000, 2, [stillThere]);
    Check(Step(requestRun, tick + 81600, 2, [stillThere]).Intent == Intent.Use,
        "目标刷新并被实时名单确认为未完成时允许追加交互");
    requestRun = Start();
    var oldSite = site with { Alternatives = true };
    var nextSite = oldSite with { ObjectId = 221, DataId = 2012100, Position = remote };
    var group = new[] { oldSite, nextSite };
    foreach (var start in new long[] { 1500, 17500 })
    {
        Step(requestRun, start, goals: group);
        requestRun.Tick(q, 1, false, 132, near, group, start + 200);
        Check(requestRun.Tick(q, 1, false, 132, near, group, start + 700).Intent == Intent.Use,
            "连续核查同组第一件物品");
        requestRun.MarkRequested(start + 700);
        requestRun.NoResponse(start + 13000, npc.Position);
        near = npc.Position + Vector3.UnitX;
    }
    Check(Step(requestRun, 36000, goals: group).Goal == nextSite, "两次无回应后优先尝试同组其他现场物件");
    foreach (var guarded in new[] { site with { GateTo = 131 }, site with { EventItemId = 2000002 },
        site with { Kind = GoalKind.TurnIn }, site })
    {
        site = guarded;
        requestRun = Start();
        Arrive(1500);
        Arrive(2100);
        requestRun.MarkRequested(2150);
        if (Expedition.Repeatable(site)) requestRun.MarkSubmitted();
        requestRun.NoResponse(15000, near);
        Check(Arrive(18000).Intent == Intent.Watch && Arrive(48000).Intent == Intent.Wait &&
            Arrive(51500).Goal == null, "换区、消耗道具、交付和已提交的请求不进入空反馈重试");
    }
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
        Step(e, 3500, goals: [invalid]).Intent == Intent.Wait && e.Active && e.Locked == null, $"拒绝错误目标 {invalid}");
}
e = Start();
Check(Step(e, 1300, position: remote).Intent == Intent.Wait, "启动等待");
Check(Step(e, 1600, position: remote).Intent == Intent.Travel, "距离不够先带路");
Check(Step(e, 1900, goals: [npc with { ObjectId = 178 }]).Intent == Intent.Wait, "不切换到不同实例");
Step(e, 3900, goals: [npc with { ObjectId = 178 }]);
Check(e.Active && e.Locked == null && Step(e, 4900, goals: [npc with { ObjectId = 178 }]).Intent == Intent.Wait,
    "丢失旧目标后重新规划，先核实新实例");
Check(Step(e, 5400, goals: [npc with { ObjectId = 178 }]).Intent == Intent.Use, "新目标稳定才接续");
e = Start();
Step(e, 1500, position: remote);
Step(e, 2000, goals: [npc with { ObjectId = 0 }]);
Check(e.Active && e.Locked == null, "离开视野后重新搜索");
e = Submit();
for (var i = 1; i <= 18; i++)
    Check(Step(e, 2000 + i * 240).Intent == Intent.Watch, "没有进度变化时禁止重试");
Step(e, 48000);
Check(e.Active && e.State == Journey.Planning && e.Locked == null, "交互超时重新规划");
Check(Step(e, 48600).Intent == Intent.Wait && Step(e, 51000).Intent == Intent.Wait &&
    Step(e, 52000).Intent == Intent.Use, "未收到反馈时先等待再尝试普通对话");
e = Submit();
e.DialogProgress(44000);
Check(Step(e, 49000).Intent == Intent.Watch && e.Steps == 0, "已核实的长对白延长等待，不计任务进度");
Step(e, 90000);
Check(e.Active && e.Locked == null && Step(e, 92000).Intent == Intent.Wait, "对白超时不得重复提交旧对白");
e = Submit();
foreach (long at in new long[] { 40000, 80000, 120000, 160000 })
{
    Check(Step(e, at).Intent == Intent.Watch, "连续核实对白");
    e.DialogProgress(at);
}
Step(e, 182000);
Check(e.Active && e.State == Journey.Verifying && e.Steps == 0, "有持续对白时长过场不再强制结束，也不算任务进度");
e = Submit();
Step(e, 2300, 2);
Check(Step(e, 2500, 1).Intent == Intent.Watch && e.Steps == 0, "进度变化后回滚不重复提交");
Step(e, 3100, 2);
Step(e, 3500, 2);
Check(e.Active && e.Steps == 1, "稳定变化计数一次");
Step(e, 4200, 2);
Step(e, 6400, 2, [npc with { ObjectId = 999 }]);
Check(e.Active && e.Locked == null, "仅变量变化时禁止对同地点刷新对象重复交互，保留新目标监听");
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
Check(e.Active && e.Locked == null, "等待位置触发时继续查找标记");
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
    Check(!e.Reroute(0, 2000) && e.Reroute(141, 2000) && e.Current(q, 1) && e.Steps == 0 &&
        e.Tick(q, 1, false, 141, remote, [abroad], 2700).Intent == Intent.Travel,
        "组队后从中途所在地图重算，保留执行模式和原进度");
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
{
    var mountedLeg = new Passage(Transport.Ride, 35, npc.Territory, npc, 500) { Riding = true };
    var close = npc.Position + new Vector3(2.9f, 0, 0);
    Check(mountedLeg.NearInteraction(npc.Territory, close), "地面骑乘到交互边界交还步行复核");
    Check(!mountedLeg.NearInteraction(npc.Territory, npc.Position + new Vector3(4, 0, 0)) &&
        !mountedLeg.NearInteraction(0, close), "远处与换区不得提前下马");
    var markerLeg = new Passage(Transport.Ride, 35, npc.Territory, npc with { Kind = GoalKind.Visit }, 500) { Riding = true };
    Check(!markerLeg.NearInteraction(npc.Territory, npc.Position), "位置触发点继续按原精度抵达");
}
trip.Riding = true;
Check(trip.OwnRide, "仅自动地面骑乘允许处理下马");
Check(trip.CheckRide(5000, true, true, false, false) == RideLeg.Ground &&
    trip.CheckRide(5200, true, false, false, true) == RideLeg.Wait &&
    trip.CheckRide(5400, true, true, true, false) == RideLeg.Wait &&
    trip.CheckRide(5600, true, true, true, false) == RideLeg.Wait &&
    trip.CheckRide(5800, true, true, true, false) == RideLeg.Flight, "途中起飞等待稳定，再切换三维寻路");
Check(trip.RequestFlightOnce() && !trip.RequestFlightOnce() && !Trip(Transport.Direct).RequestFlightOnce(),
    "地面途中起飞每段最多提交一次飞行请求，传送期间不启动飞行");
Check(trip.CheckRide(6100, false, false, true, false) == RideLeg.Wait &&
    trip.CheckRide(6300, true, true, false, false) == RideLeg.Ground, "瞬时丢失骑乘标志不当作下马");
Check(trip.CheckRide(7000, false, false, false, false) == RideLeg.Wait &&
    trip.CheckRide(7400, false, false, false, false) == RideLeg.Walk && !trip.Walking, "落地后确认步行");
trip.ContinueOnFoot();
Check(trip.Walking && trip.Riding, "步行继续，不重复请求上马");
var visits = new uint[] { 1045623, 1045624, 1045625 }.Select(id => npc with
    { Territory = 135, Kind = GoalKind.Talk, DataId = id, ObjectId = 0, AllRequired = true, Confidence = 88, Marked = true }).ToArray();
var searchRun = new Expedition { CrossZones = true };
var searchQuest = new QuestEntry(70316, "情报", 2);
searchRun.Start(searchQuest, 1, 134, RouteMode.Continuous, 1000);
Check(searchRun.Tick(searchQuest, 1, false, 134, remote, visits, 1600) is
    { Intent: Intent.Travel, Goal: { Territory: 135, DataId: 1045623 } }, "同一外区三位必访人物可以启动跨区行程");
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
// A quest-owned movie can disappear together with the local player.
e = Submit();
Check(!e.BeginSceneLoad(false, 20, 2100) && !e.BeginSceneLoad(true, 0, 2100),
    "未核实剧情归属或角色时不接续");
Check(e.BeginSceneLoad(true, 20, 2100) && e.State == Journey.SceneLoad, "自有剧情进入等待状态");
Check(Step(e, 2300).Intent == Intent.Wait && !e.CheckSceneLoad(0, 0, null, 0, false, 2400),
    "读条期间没有移动或交互");
Check(!e.CheckSceneLoad(20, 140, q, 1, false, 2700) && e.Steps == 0, "换区本身不能计作任务进度");
Check(!e.CheckSceneLoad(20, 140, q2, 2, false, 3000) &&
      !e.CheckSceneLoad(20, 140, q2, 3, false, 3600) &&
      !e.CheckSceneLoad(20, 140, q2, 3, false, 4050) &&
      e.CheckSceneLoad(20, 140, q2, 3, false, 4200) && e.Steps == 1 && e.Locked == null &&
      e.State == Journey.Planning && e.Current(q2, 3), "同角色、任务与稳定进度确认后重新解析");
Check(e.Tick(q2, 3, false, 140, remote, [localGoal], 4800).Intent == Intent.Travel,
    "剧情切图后按新地图规划");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
Check(!e.CheckSceneLoad(21, 140, q2, 2, false, 2700) && !e.Active, "剧情换角色即停止");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
Check(!e.CheckSceneLoad(20, 140, q2 with { Id = 68310 }, 2, false, 2700) && !e.Active, "任务不符时停止");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
Check(!e.CheckSceneLoad(0, 0, null, 0, false, 48000) && !e.Active, "读条等待有上限");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
Check(!e.CheckSceneLoad(20, 132, q, 1, false, 2500) &&
      e.CheckSceneLoad(20, 132, q, 1, false, 3100) && Step(e, 3600).Intent == Intent.Watch &&
      e.Steps == 0, "同图同阶段保留原交互，不重新点击");
e = Start(RouteMode.OneStep);
Step(e, 1500);
Step(e, 2000);
e.BeginSceneLoad(true, 20, 2100);
e.CheckSceneLoad(20, 140, q2, 2, false, 2700);
Check(!e.CheckSceneLoad(20, 140, q2, 2, false, 3300) && !e.Active && e.Steps == 1, "剧情换图不绕过单步");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
e.CheckSceneLoad(20, 140, null, 0, true, 2700);
Check(!e.CheckSceneLoad(20, 140, null, 0, true, 3300) && e.State == Journey.Complete, "剧情完成需游戏两次确认");
e = Submit();
e.BeginSceneLoad(true, 20, 2100);
e.Pause("停止");
Check(!e.CheckSceneLoad(20, 140, q2, 3, false, 3200) && !e.Active, "手动停止后不得恢复");

var required = Enumerable.Range(0, 5).Select(i => npc with { AllRequired = true,
    DataId = (uint)(1000100 + i), ObjectId = (ulong)(200 + i), Marked = i == 4 }).ToArray();
var farGroup = required.Select(n => n with { Territory = 140, ObjectId = 0 }).ToArray();
e = Start();
e.CrossZones = true;
Check(e.Preview(farGroup, 132, remote) == farGroup[4], "同区全员对话优先有标记者");
Check(e.Preview([farGroup[0], farGroup[1] with { Territory = 141 }], 132, remote) == null &&
      e.Preview([farGroup[0], farGroup[1] with { AllRequired = false }], 132, remote) == null, "混合未知目标或多区仍不自动选点");
Check(Step(e, 1600, goals:required, position:remote).Goal == required[4], "本区也优先有标记且未访问的目标");
var movedMark = required.Select(n => n with { Marked = n == required[1] }).ToArray();
Check(Step(e, 1800, goals:movedMark, position:remote).Goal?.DataId == required[4].DataId, "标记改变不切换锁定对象");
var visited = new HashSet<uint>();
for (var i = 0; i < 5; i++)
{
    long t = 2400 + i * 2100;
    var token = (ulong)(i + 1);
    Step(e, t, token, required);
    var action = Step(e, t + 500, token, required);
    Check(action.Intent == Intent.Use && visited.Add(action.Goal!.DataId), "全员对话只交互剩余对象");
    e.MarkRequested(t + 500);
    Step(e, t + 700, token + 1, required);
    Step(e, t + 1100, token + 1, required);
}
Check(visited.Count == 5 && e.Steps == 5, "任务变量确认五人进度");

e = Submit();
e.DialogProgress(2200);
Step(e, 2500, 2);
Check(e.Tick(q, 2, false, 132, npc.Position, [other], 3150, awaitingReply:true) is
    { Intent: Intent.Watch, Goal: var held } && held == npc && e.Steps == 0,
    "已提交答复，计数先变化时继续等原对象回话，不切换互动");
Check(e.Tick(q, 2, false, 132, npc.Position, [other], 3800).Intent == Intent.Wait &&
    e.Steps == 1 && e.Locked == null, "回话结束后仅推进一次");
e = Submit();
e.Tick(q2, 2, false, 132, npc.Position, [], 2600, awaitingReply:true);
Check(e.Tick(q2, 2, false, 132, npc.Position, [], 3200, awaitingReply:true).Intent == Intent.Wait &&
    e.Steps == 1 && e.Locked == null, "答复等待不能跨越任务阶段");
e = Submit();
Step(e, 2400, 2);
Check(e.Tick(q, 2, false, 132, npc.Position, [], 48000, awaitingReply:true).Intent == Intent.Wait &&
    e.Steps == 1, "答复等待有上限");
e = Submit();
var stillPending = npc with { AllRequired = true, ProgressVerified = true };
Step(e, 2400, 2);
Step(e, 2800, 2);
Step(e, 3400, 2, [stillPending]);
Check(Step(e, 5400, 2, [stillPending]).Intent == Intent.Wait && e.State == Journey.Planning &&
    e.Status.Contains("重新核实") && Step(e, 6000, 2, [stillPending]).Intent == Intent.Wait,
    "最新名单仍提示同一人时延迟核实，不连续点同一人");

// A single mandatory group can span manual stops and one-step runs. Simulate
// a tracker which keeps reporting every member after each conversation.
Expedition GroupRun(RouteMode mode = RouteMode.OneStep, bool dialogue = true)
{
    var r = Start(mode);
    r.ObserveJournal(17, [q]);
    Step(r, 1500, goals:required);
    Check(Step(r, 2000, goals:required).Goal == required[4], "首位村民已提交交互");
    if (dialogue) r.DialogProgress(2100);
    Check(r.Remaining(q, 1, required).Length == 5, "仅对话或打开选项未完成");
    Step(r, 2400, 2, required);
    Check(r.Remaining(q, 2, required).Length == 5, "任务进度尚未稳定时不记作完成");
    Step(r, 2800, 2, required);
    return r;
}

e = GroupRun();
Check(!e.Active && e.Remaining(q, 2, required).SequenceEqual(required[..4]), "单步确认后名单排除已交谈者");
e.Clear();
e.ObserveJournal(17, [q, q with { Id = q.Id + 1 }]);
var refreshed = required.Select(g => g with { ObjectId = g.ObjectId + 700 }).ToArray();
var remaining = e.Remaining(q, 2, refreshed);
Check(remaining.Length == 4 && e.Preview(remaining, 132, npc.Position) == refreshed[0],
    "切换选择再返回时，预览、重新加载的对象与实际选人一致");
e.Start(q, 2, 132, RouteMode.Continuous, 3100);
Step(e, 3700, 2, remaining);
Check(Step(e, 4200, 2, remaining).Goal == refreshed[0], "连续接续不选已完成者");
e.DialogProgress(4300);
Step(e, 4500, 3, remaining);
Check(e.Remaining(q, 3, required).Length == 5 && e.Remaining(q, 2, required).Length == 4,
    "暂时的变量跳动不覆盖最后一次确认");
Step(e, 4900, 3, remaining);
Check(e.Remaining(q, 3, required).SequenceEqual(required[1..4]), "连续执行保留同组多次确认");
e.Pause("测试暂停");
Check(e.Remaining(q with { Id = q.Id + 1 }, 3, required).Length == 5,
    "进度值相同的其他任务互不影响");
Check(e.Remaining(q, 3, [required[0] with { AllRequired = false }]).Length == 1, "不隐藏非逐一对话目标");
var verifiedGroup = required[2..].Select(g => g with { ProgressVerified = true }).ToArray();
Check(e.Remaining(q, 3, verifiedGroup).SequenceEqual(verifiedGroup) && e.Remaining(q, 3, required).Contains(required[4]),
    "游戏确认某个角色仍待交谈时撤销对它的推断");
Check(e.Remaining(q, 1, required).Length == 5 && e.Remaining(q, 3, required).Length == 5,
    "手动进度变更后不复用旧记录");
e = GroupRun(dialogue:false);
Check(e.Remaining(q, 2, required).Length == 5, "只发出交互时其他进度变化不能证明此人完成");
foreach (var (owner, entries) in new (ulong, QuestEntry[])[] { (17, []), (17, [q2]), (23, [q]), (0, []) })
{
    e = GroupRun(RouteMode.Continuous);
    e.Pause("测试停止");
    e.ObserveJournal(owner, entries);
    Check(e.Remaining(q, 2, required).Length == 5, "任务消失、进入下阶段、换人或登出清空记录");
}
e = Start();
e.ObserveJournal(17, [q]);
Step(e, 1500, goals:required);
Step(e, 2000, goals:required);
e.DialogProgress(2100);
e.Pause("玩家取消");
Check(e.Remaining(q, 1, required).Length == 5, "中断对白不能隐藏任务目标");
e = Start();
var marked = hint with { Marked = true };
Check(Step(e, 1600, goals:[marked], position:remote).Intent == Intent.Travel, "连续执行可先到唯一任务标记");
Check(Step(e, 2200, goals:[marked]).Intent == Intent.Wait && e.State == Journey.AwaitProgress, "到达特殊地点不代点");
Check(Step(e, 3000, goals:[marked]).Intent == Intent.Wait && e.Steps == 0, "等待实际游戏进度");
Step(e, 3400, 2);
Step(e, 3800, 2);
Check(e.Active && e.State == Journey.Planning && e.Steps == 1, "确认进度后不要求重新启动");
Check(Step(e, 4500, 2, []).Intent == Intent.Wait && Step(e, 7000, 2, []).Intent == Intent.Wait &&
      e.Active && Step(e, 7500, 2, [other]).Intent == Intent.Travel, "进度变化后允许任务标记延迟加载");
e = Submit();
Check(e.BeginSceneLoad(true, 20, 2200, waitForScreen:true) &&
    !e.CheckSceneLoad(0, 0, null, 0, false, 52000) && e.State == Journey.SceneLoad &&
    !e.CheckSceneLoad(20, 132, q, 1, false, 53000) && e.CheckSceneLoad(20, 132, q, 1, false, 53600) &&
    e.State == Journey.Verifying, "已核实剧情转场后可等待较长的界面隐藏，恢复仍重验身份");
var ui = new ScreenWait();
Check(ui.Check(1000, false, false, 0, 0) == UiStep.Normal, "正常界面不改变行程");
Check(ui.Check(1000, true, false, 123, 123) == UiStep.Cancel, "关闭自动处理不接管过场");
Check(ui.Check(1000, true, true, 0, 0) == UiStep.Cancel, "角色未确认时禁止排队");
Check(ui.Check(1000, true, true, 123, 123) == UiStep.Hold && ui.Active, "游戏界面隐藏时等待");
Check(ui.Check(1300, false, true, 123, 123) == UiStep.Hold &&
    ui.Check(1700, false, true, 123, 123) == UiStep.Hold, "复现一帧不放行");
Check(ui.Check(1800, true, true, 123, 123) == UiStep.Hold &&
    ui.Check(2400, false, true, 123, 123) == UiStep.Hold &&
    ui.Check(2949, false, true, 123, 123) == UiStep.Hold, "重新隐藏要再等稳定");
Check(ui.Check(2950, false, true, 123, 123) == UiStep.Resume && !ui.Active &&
    ui.Check(3000, false, true, 123, 123) == UiStep.Normal, "稳定后只放行一次");
ui.Check(3000, true, true, 123, 123);
Check(ui.Check(3100, false, true, 123, 124) == UiStep.Cancel, "切换角色拒绝恢复");
ui.Reset();
ui.Check(4200, true, true, 123, 123);
Check(ui.Check(184200, false, true, 123, 123) == UiStep.Cancel, "超时不能自动接续");
ui.Reset();
Check(ui.Check(184500, false, true, 123, 123) == UiStep.Normal, "取消后没有残留启动请求");
Check(ui.Check(200000, true, true, 123, 123, true) == UiStep.Hold &&
    ui.Check(640000, true, true, 123, 123, true) == UiStep.Hold &&
    ui.Check(640100, false, true, 123, 123) == UiStep.Hold &&
    ui.Check(640700, false, true, 123, 123) == UiStep.Resume, "超过三分钟的剧情仍可正常接续");
Check(ui.Check(700000, true, true, 123, 124, true) == UiStep.Cancel &&
    ui.Check(700000, true, false, 123, 123, true) == UiStep.Cancel, "长剧情也必须核实角色和开关");
foreach (var mode in new[] { RouteMode.Lead, RouteMode.OneStep, RouteMode.Continuous })
{
    e = new();
    e.Start(q, 1, 132, mode, 1000, waitForUi:true);
    Check(e.Active && e.Mode == mode && e.State == Journey.WaitingForUi &&
        Step(e, 1600, position:remote).Intent == Intent.Wait && Step(e, 2300, 2).Intent == Intent.Wait &&
        e.Locked == null && e.Steps == 0, "待启动期间不导航、不点击、不计步");
    e.Pause("停止");
    Check(!e.Active && Step(e, 3800).Intent == Intent.Wait, "待启动期间停止不会自动恢复");
}
e = Submit();
e.ResumeUi(52000);
Check(Step(e, 52400).Intent == Intent.Watch && e.Steps == 0, "隐藏恢复后继续核对，不计对白超时或任务进展");
e = Start();
Step(e, 1500);
e.ResumeUi(3600);
Check(Step(e, 3900).Intent == Intent.Wait && Step(e, 4500).Intent == Intent.Use,
    "恢复后需重新等目标稳定才能交互");
e = Start();
Check(Step(e, 1800, goals:[]).Intent == Intent.Wait && Step(e, 12000, goals:[]).Intent == Intent.Wait &&
    Step(e, 14000, goals:[npc], position:remote).Intent == Intent.Travel, "启动时没有地点，迟到标记自动接续");
e = Start();
var areaHint = npc with { Confidence = 75, Kind = GoalKind.Special, ObjectId = 0 };
Check(Step(e, 1600, goals:[areaHint], position:remote).Intent == Intent.Travel &&
    Step(e, 2200, goals:[areaHint]).Intent == Intent.Wait && e.State == Journey.AwaitProgress,
    "复杂地点可先前往，不能直接交互");
Check(Step(e, 3100, goals:[npc]).Intent == Intent.Wait && e.State == Journey.Planning &&
    Step(e, 4300, goals:[npc]).Intent == Intent.Wait && Step(e, 5000, goals:[npc]).Intent == Intent.Use,
    "到达后场景对象出现，自动从标记切换为交互");
e = new();
e.Start(q, 1, 132, RouteMode.Continuous, 1000, waitForUi:true);
Check(e.BeginSceneLoad(true, 13, 2500, true) &&
    !e.CheckSceneLoad(13, 134, q, 1, false, 3900) && e.CheckSceneLoad(13, 134, q, 1, false, 4600) &&
    e.State == Journey.Planning && e.Steps == 0, "在过场内启动且没有目标时可接续同角色换区");
e = Start();
for (ulong stamp = 2; stamp <= 65; stamp++)
{
    var t = 1000 + (long)stamp * 1000;
    Step(e, t, stamp, []);
    Step(e, t + 450, stamp, []);
}
Check(e.Active && e.Steps == 64, "连续执行不会因为累计确认 60 次而停止");
// Manual intervention and an arbitrary map change are not a step.
foreach (var mode in new[] { RouteMode.Continuous, RouteMode.OneStep, RouteMode.Lead })
{
    var pausedRun = new Expedition();
    pausedRun.Start(q, 1, 132, mode, 1000);
    pausedRun.Hold(q.Id, mode, "等待用户操作");
    Check(pausedRun.Active && pausedRun.State == Journey.Recovering && Step(pausedRun, 600000).Intent == Intent.Wait,
        "恢复期间不提交陈旧动作 " + mode);
    Check(!pausedRun.ResumeHeld(null, 0, 140, 700000, false) &&
        !pausedRun.ResumeHeld(q with { Id = 68310 }, 2, 140, 700100, false) &&
        !pausedRun.ResumeHeld(q, 0, 140, 700200, false) && pausedRun.Active, "任务未确认不动 " + mode);
    Check(pausedRun.ResumeHeld(q, 1, 140, 700300, false) && pausedRun.Active && pausedRun.Steps == 0 &&
        pausedRun.Locked == null && pausedRun.Current(q, 1), "换地图按原任务重新规划 " + mode);
    pausedRun.Hold(q.Id, mode, "等待手动操作");
    Check(pausedRun.ResumeHeld(q2, 2, 140, 702000, false) && pausedRun.Steps == 1 &&
        pausedRun.Active == (mode == RouteMode.Continuous), "手动做完一步保留原模式 " + mode);
}
{
    var pausedRun = new Expedition();
    pausedRun.Hold(q.Id, RouteMode.Continuous, "等待游戏恢复");
    Check(pausedRun.ResumeHeld(q, 1, 132, 3000, false) && pausedRun.Steps == 0, "启动时读不到日志，恢复后首次确认不算推进");
    pausedRun.Hold(q.Id, RouteMode.Continuous, "等待手动交付");
    Check(pausedRun.ResumeHeld(null, 0, 132, 5000, true) && pausedRun.State == Journey.Complete && !pausedRun.Active,
        "手动交付后按游戏完成标志接续");
    pausedRun = Start();
    pausedRun.Hold(q.Id, RouteMode.Continuous, "等待");
    pausedRun.Pause("主动停止");
    Check(!pausedRun.ResumeHeld(q2, 2, 132, 9000, false) && !pausedRun.Active, "主动停止清掉恢复资格");
}
{
    var recovery = new RecoveryPolicy();
    var key = new RecoveryPolicy.Scope(7, q.Id, false, 1);
    var plain = new RecoveryPolicy.Snapshot(132, q.Sequence, 1, false);
    var request = new RecoveryPolicy.Route(key, plain.Area, 789, 123, new(10, 0, 3), 7, 9000);
    foreach (var scenario in new[] { "空闲", "已提交", "扣费", "换区", "角色变化", "采样中断", "读条", "确认", "余额未知" })
    {
        var probe = new RecoveryPolicy();
        var route = scenario == "余额未知" ? request with { Gil = null } : request;
        Check(probe.BeginRoute(route, default, true, 100), "开始观察跨区行程");
        probe.ObserveRoute(key, plain.Area, route.Gil, scenario == "读条", 500);
        probe.Hold(key, 1000, "行程中断", true, false, interruptedRoute: scenario != "已提交");
        Check(!probe.ReleaseUnusedCharge(key, 1200) && probe.AvoidCharge(key), "行程释放前不重发");
        for (var t = 1000; t <= 5000; t += 500)
        {
            if (scenario == "采样中断" && t is > 1500 and < 4000) continue;
            probe.ObserveRoute(scenario == "角色变化" ? key with { Actor = 0 } : key,
                scenario == "换区" ? 9999u : plain.Area, scenario == "扣费" ? 8500u : route.Gil,
                scenario == "确认" && t == 2500, t);
            probe.Ready(plain, t, true);
        }
        Check(probe.ReleaseUnusedCharge(key, 5000) == (scenario == "空闲") &&
            probe.AvoidCharge(key) == (scenario != "空闲"), "区分可能扣费与未发起的行程 " + scenario);
    }
    var noPath = new RecoveryPolicy();
    Check(noPath.BeginRoute(request, default, true, 100), "首次允许寻找路径");
    noPath.NoRoute(200);
    Check(!noPath.BeginRoute(request, default, true, 1500) && noPath.BeginRoute(request, default, true, 5200),
        "相同路径失败后抑制瞬时重复请求");
    noPath.NoRoute(5300);
    Check(!noPath.BeginRoute(request, default, true, 18000) &&
        noPath.BeginRoute(request with { Options = 9 }, default, false, 18000), "条件改变立即重算");
    noPath.NoRoute(19000);
    Check(noPath.BeginRoute(request with { Options = 9 }, new(5, 0, 1), false, 19500),
        "手动接近入口后立即恢复");
    recovery.Hold(key, 1000, "付款未确认", true, false);
    Check(recovery.AvoidCharge(key) && !recovery.AvoidCharge(key with { Step = 2 }) &&
        !recovery.AvoidCharge(key with { Actor = 8 }) && !recovery.AvoidCharge(key with { Issuer = true }),
        "未确认费用不重扣，限定角色、任务和步骤");
    Check(!recovery.Ready(plain, 4400, true) && !recovery.Ready(plain, 4500, true), "等待原行程结果");
    recovery.Wait();
    Check(!recovery.Ready(plain, 5200, true) && !recovery.Ready(plain with { Stamp = 2 }, 5800, true) &&
        recovery.Ready(plain with { Stamp = 2 }, 6400, true), "手动交互和进度波动后要求稳定记录");
    recovery.Released();
    Check(recovery.AvoidCharge(key) && !recovery.Pending, "恢复后无重复付款");
    for (int n = 0; n < 6; n++)
    {
        recovery.Hold(key, 8000, "让出手动操作", false, false);
        Check(!recovery.Defer, "人工接管不算失败");
        recovery.Released();
    }
    for (int n = 1; n <= 3; n++)
    {
        recovery.Hold(key, 10000, "重试", false, true);
        Check(recovery.Defer == (n == 3), "批量重试计数 " + n);
        recovery.Released();
    }
    recovery.Hold(key with { Step = 2 }, 12000, "任务阶段变化", false, true);
    Check(!recovery.Defer, "下一阶段独立计数");
    var missing = new RecoveryPolicy.Snapshot(132, 0, 0, false);
    for (var t = 13000; t <= 21000; t += 500)
        Check(!recovery.Ready(missing, t, true), "日志缺失不当成完成");
    Check(recovery.NoJournal, "批量连续缺失可暂放");
    recovery.Wait();
    Check(!recovery.NoJournal && !recovery.Ready(missing, 30000, true), "等待玩家期间不累计失败");
    recovery.Clear();
    Check(!recovery.AvoidCharge(key) && !recovery.Ready(plain, 32000, true), "停止后清空排程");
}
Console.WriteLine($"PASS WayfinderEngine · {count} 项");
