using Lumina;
using Lumina.Excel.Sheets;
using Wayfinder;
using System.Numerics;

using var game = new GameData(args[0], new LuminaOptions { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
var reports = args.Length > 1 ? File.ReadAllText(args[1]) : Sample();
var message = "Step 3/3 (Using warp, T613 (红玉海) -> T613 (红玉海)): The step did not complete.";
var stamp = DateTimeOffset.Parse("2026-12-28T14:52:12.6890000+00:00");
var count = 0;
void Check(bool ok,string reason){ if(!ok)throw new InvalidOperationException(reason);count++; }
var info = FerryPolicy.Parse(reports, message, 613, stamp) ?? throw new Exception("不能识别渡船报告");
Check(info.Warp == 131290 && info.Npc == 1024622 && info.Gil == 30 && info.Reserve == 0,"船票信息");
Check(info.AtSource(new(101.16703f, .72929275f,-555.6037f)), "MTR 初始落点应在出发侧");
Check(!info.AtDestination(info.Source), "离岸侧不能算抵达");
Check(info.AtDestination(new(561.03973f, .940038f,840.40753f)), "恢复时已过河不得再次购票");
Check(!info.AtSource(info.Arrival), "抵达时不得再次请求");
var npc = game.Excel.GetSheet<ENpcResident>().GetRow(info.Npc);
var owner = game.Excel.GetSheet<ENpcBase>().GetRow(info.Npc);
var warp = game.Excel.GetSheet<Warp>().GetRow(info.Warp);
var ticket = FerryTicket.Resolve(info,npc,owner,warp,true) ?? throw new Exception("不能识别国服船票");
Check(ticket.Destination == "酒杯岛" && ticket.Gil == 30,"精确核实国服目的地与船费");
Check(ticket.Exact("要前往酒杯岛吗？\r\n交通费为30金币。"),"正常票价");
Check(!ticket.Exact("要前往自凝岛吗？交通费为30金币。"),"同价不同地点");
Check(!ticket.Exact("要前往酒杯岛吗？交通费为300金币。"),"价格不匹配");
Check(!ticket.Exact("是"),"不接管其他提示");
Check(FerryTicket.Resolve(info,npc,owner,warp,false) == null,"禁止付费");
Check(FerryTicket.Resolve(info with { Gil = 31 },npc,owner,warp,true) == null,"原始报价不同");
Check(FerryTicket.Resolve(info with { Npc = 1024623 },npc,owner,warp,true) == null,"船员不同");
Check(FerryPolicy.Parse(reports, message, 604, stamp)==null,"地图不同");
Check(FerryPolicy.Parse(reports, message, 613, stamp.AddSeconds(25))==null,"过期报告");
Check(FerryPolicy.Parse(reports, message, 613, stamp.AddSeconds(-5))==null,"未来报告");
foreach (var change in new[]{ ("Caller: Wayfinder", "Caller: Other"), ("PathToArea","PathTo"), ("Status: Route failed","Status: Route complete"), ("Using warp","Using portal"), ("Leg 3 interrupted","Leg 3 complete"), ("IDs 131290","IDs 131291"), ("IDs 131290/1024622","IDs 131290/1024623"), ("flags 0x0","flags 0x1"), ("warps True","warps False"), ("561.983","NaN"), ("131290:1024622:npc","131290:1024622:other") })
    Check(FerryPolicy.Parse(reports.Replace(change.Item1, change.Item2), message, 613, stamp)==null,change.Item1);
Check(FerryPolicy.SameRoute(reports, 613, new(281.668f, 16.3455f, 846.914f)), "任务目的地与路径相符");
Check(!FerryPolicy.SameRoute(reports, 613, new(560, 0, 840)), "相同地图但任务目标不同");
Check(!FerryPolicy.SameRoute(reports, 764, new(281.668f, 16.3455f, 846.914f)), "任务地图不同");
var mid = args.Length > 2 ? File.ReadAllText(args[2]) :
    Sample().Replace("T613 (红玉海) <281.668, 16.3455, 846.914>, radius", "T764 (醴泉神社) <61.7695, -90, -478.109>, radius")
        .Replace("3/3", "3/5");
var midAt = args.Length > 2 ? DateTimeOffset.Parse("2026-12-28T15:04:08.5770000+00:00") : stamp;
var middle = FerryPolicy.Parse(mid, message.Replace("3/3","3/5"), 613, midAt);
Check(middle == info && middle.AtSource(new(100.29957f, .7481963f, -555.717f)), "五段行程第 3 段超时，仍在岸边");
Check(FerryPolicy.SameRoute(mid, 764, new(61.7695f,-90, -478.109f)), "跨区中转后续接原任务");
Check(!FerryPolicy.SameRoute(mid, 613, info.Arrival), "中转渡船落点不是任务终点");
if (args.Length > 3)
{
    var dock = File.ReadAllText(args[3]);
    var at = DateTimeOffset.Parse("2026-12-28T15:34:10.6350000+00:00");
    var failed = FerryPolicy.Parse(dock, message.Replace("3/3", "3/5"), 613, at);
    Check(failed == info && failed.AtSource(new(99.42498f, .7274724f, -555.2179f)),
        "23:34 船员交互超时，原报告与步行起点匹配");
    Check(FerryPolicy.SameRoute(dock, 764, new(61.7695f, -90, -478.109f)), "23:34 步行接续保留原跨区目的地");
}
var departure = new Vector3(100.29862f, .739044f, -555.61383f);
var confirmedDock = new FerryDock(42, 777, info.Source, 2000, ticket);
var ferry = info with { Reserve = 1970 };
Check(ferry.Affordable(2000) && !ferry.Affordable(1999) &&
    !(ferry with { Reserve = uint.MaxValue }).Affordable(2000), "保留金不可透支或溢出");
FerryWatch Observe(long elapsed = 7400)
{
    var watch = new FerryWatch();
    if (!watch.Start(ferry, confirmedDock, departure, false, 1000)) throw new Exception("不能观察当前码头");
    for (var at = 200; at <= elapsed; at += 200)
        if (watch.Ready(ferry, 2000, departure, false, 1000 + at) != (at >= 7500))
            throw new Exception("等待窗口不正确");
    return watch;
}
var onTime = Observe();
Check(!onTime.RequestStop(confirmedDock) && !onTime.Accept(confirmedDock), "观察 7.4 秒时保留原路");
Check(onTime.Ready(ferry, 2000, departure, false, 8500) && onTime.RequestStop(confirmedDock) &&
    onTime.Pending && !onTime.RequestStop(confirmedDock), "停滞 7.5 秒仅允许一次停止请求");
Check(onTime.Accept(confirmedDock) && !onTime.Accept(confirmedDock) && !onTime.RequestStop(confirmedDock),
    "回执后只能接管一次");
foreach (var changed in new[] { confirmedDock with { Npc = 778 }, confirmedDock with { Player = 50 },
    confirmedDock with { Balance = 1999 }, confirmedDock with { Point = info.Source + Vector3.One },
    confirmedDock with { Ticket = ticket with { Destination = "另一码头" } } })
{
    var watch = Observe(7600);
    Check(!watch.RequestStop(changed), "停路前核对同一船员、余额和船票");
    Check(watch.RequestStop(confirmedDock) && !watch.Accept(changed), "回执后重新核对原船员、余额和船票");
}
var window = Observe();
window.Reject();
Check(!window.Ready(ferry, 2000, departure, false, 8600) && window.Vetoed &&
    !window.Start(ferry, confirmedDock, departure, false, 8800), "短暂确认窗消失后也不允许补买");
var interrupted = Observe(7600);
interrupted.RequestStop(confirmedDock);
interrupted.Reject();
Check(!interrupted.Accept(confirmedDock), "停路途中手动操作或转场禁止接管");
var moved = Observe();
Check(!moved.Ready(ferry, 2000, departure + Vector3.UnitX, false, 8600) &&
    !moved.RequestStop(confirmedDock), "观察期间移动重置静止时间");
var mounted = Observe();
Check(!mounted.Ready(ferry, 2000, departure, true, 8600) && !mounted.RequestStop(confirmedDock),
    "骑乘状态变化后不得立即操作");
foreach (var (route, cash, point, time) in new[] {
    (ferry, 1970u, departure, 8600), (ferry, 2000u, departure, 10000),
    (ferry, 2000u, ferry.Arrival, 8600), (ferry with { Npc = 1024623 }, 2000u, departure, 8600),
    (ferry with { Gil = 40 }, 2000u, departure, 8600), (ferry with { Reserve = 0 }, 2000u, departure, 8600) })
{
    var watch = Observe();
    Check(!watch.Ready(route, cash, point, false, time) && watch.Vetoed && !watch.RequestStop(confirmedDock),
        "已扣费、观察中断、抵达、换航线或改价时保留原路");
}
Check(!new FerryWatch().Start(ferry, confirmedDock, ferry.Arrival, false, 1000),
    "已到对岸绝不启动提前接管");
Check(!new FerryWatch().Start(ferry, confirmedDock with { Npc = 0 }, departure, false, 1000),
    "身份不明的船员不能启动观察");
Check(!new FerryWatch().Start(ferry, confirmedDock with { Balance = 1999 }, departure, false, 1000),
    "金额不足不能启动观察");
window.Reset();
Check(window.Start(ferry, confirmedDock, departure, false, 10000), "新行程不沿用旧观察");
var dialogs = new FerryWatch();
dialogs.Window(819, false);
dialogs.EnterArea(0);
dialogs.EnterArea(819);
Check(dialogs.Vetoed, "加载和同区传送不解除弹窗保护");
dialogs.EnterArea(613);
Check(!dialogs.Vetoed, "水晶都曾有弹窗不影响已核实换区后的红玉海码头");
dialogs.Window(819, false);
dialogs.Window(613, false);
dialogs.EnterArea(613);
Check(dialogs.Vetoed, "先于行程轮询出现的红玉海窗口仍阻止购票");
var activeDialog = Observe();
activeDialog.Window(613, false);
activeDialog.EnterArea(628);
Check(activeDialog.Vetoed, "正在观察的船票不会因换区重新授权");
var handover = Observe(7600);
handover.RequestStop(confirmedDock);
handover.Window(613, true);
handover.EnterArea(628);
Check(handover.Vetoed && !handover.Accept(confirmedDock), "停路中出现窗口永久撤回接管");
var legacy = new FerryWatch();
legacy.Window(613, true);
legacy.EnterArea(628);
Check(legacy.Vetoed, "旧版超时后已接管的船票保护也不解除");
foreach (var daily in new[] { false, true })
{
    var ready = 1200 + (daily ? 1300 : 700);
    long issued = 0;
    Check(!FerryPolicy.TryConsume(ref issued, 1200, ready - 1, daily, true) &&
        !FerryPolicy.TryConsume(ref issued, 1200, ready, daily, false) && issued == 0,
        "窗口未稳定、按钮不可用或 Daily 仍在处理均不点是");
    Check(FerryPolicy.TryConsume(ref issued, 1200, ready, daily, true) && issued == ready &&
        !FerryPolicy.TryConsume(ref issued, 1200, ready, daily, true) &&
        !FerryPolicy.TryConsume(ref issued, 1200, ready + 3000, daily, true),
        "船票确认回调重入、窗口关闭晚均只发送一次");
}
var unsafeTrip = new FerryWatch();
unsafeTrip.Reject();
unsafeTrip.Window(819, false);
unsafeTrip.EnterArea(613);
Check(unsafeTrip.Vetoed, "窗口观察不覆盖独立的手动或安全否决");
Check(FerryPolicy.CanAdopt(12, 613, 613, 5000, 0, 5100), "本航程弹出的船票先于报错到达");
Check(!FerryPolicy.CanAdopt(0, 613, 613, 5000, 0, 5100) &&
    !FerryPolicy.CanAdopt(12, 613, 129, 5000, 0, 5100) &&
    !FerryPolicy.CanAdopt(12, 613, 613, 5000, 4999, 5100) &&
    !FerryPolicy.CanAdopt(12, 613, 613, 5000, 5100, 5100) &&
    !FerryPolicy.CanAdopt(12, 613, 613, 5000, 0, 9000), "旧窗口、异区与手动输入优先");
foreach (var (cross, rowId, npcId, amount, fromArea, toArea, actualPrompt) in new[]
{
    (true, 131253u, 1021536u, 300u, (ushort)129, (ushort)628, "要前往黄金港吗？\n交通费为300金币。"),
    (false, 131290u, 1024622u, 30u, (ushort)613, (ushort)613, "要前往酒杯岛吗？\r\n交通费为30金币。"),
})
{
    var failure = cross
        ? "Step 5/7 (Using warp, T129 (利姆萨·罗敏萨下层甲板) -> T628 (黄金港)): Warp 131253 showed an unexpected confirmation prompt."
        : "Step 3/5 (Using warp, T613 (红玉海) -> T613 (红玉海)): Warp 131290 showed an unexpected confirmation prompt.";
    var clock = DateTimeOffset.Parse(cross ? "2026-12-28T16:37:25.7590000+00:00" : "2026-12-28T16:45:12.8340000+00:00");
    var snippet = cross ? Cross() : Sample()
        .Replace("2026-12-28T14:51:25.3605212", "2026-12-28T16:44:59.4652408")
        .Replace(message, failure).Replace("3/3","3/5").Replace("3 legs","5 legs")
        .Replace("47.24s","13.36s").Replace("47.27s","13.37s").Replace("37.24s","12.51s");
    if (args.Length >= 6) snippet = File.ReadAllText(args[cross ? 4 : 5]);
    if (!cross && args.Length > 6)
    {
        var live = File.ReadAllText(args[6]);
        var fromLog = FerryPolicy.Parse(live, failure, fromArea, DateTimeOffset.Parse("2026-12-28T17:09:50.832+00:00"), true);
        Check(fromLog is { Warp: 131290, Npc: 1024622, Gil: 30 } &&
            FerryPolicy.SameRoute(live, 764, new(61.9973f, -90, -478.142f)) &&
            !FerryPolicy.SameRoute(live, 613, new(61.9973f, -90, -478.142f)) &&
            fromLog.AtSource(new(100.079956f, .8394232f, -556.92426f)) &&
            FerryPolicy.Connections(live, fromLog).Length == 0, "68702 酒杯岛船票与跨区终点不同，后续为免费交通");
    }
    Check(FerryPolicy.Source(rowId, 0, 0, false, false, 71, 71, 0, 850) == TicketSource.Route &&
          FerryPolicy.Source(rowId, 0, 0, false, false, 71, 71, 0, 2350) == TicketSource.Route,
          "MTR 已交还本程原船票，没有事件指针也可连续两次核实");
    Check(FerryPolicy.Source(rowId, 0, 0, false, false, 71, 0, 71, 1400) == TicketSource.Interaction &&
          FerryPolicy.Source(rowId, rowId, 0, false, true, 71, 0, 0, 1400) == TicketSource.Native,
          "新船员交互与原生事件分别可验证");
    Check(FerryPolicy.Source(rowId, 0, 0, false, false, 71, 0, 0, 200) == TicketSource.Missing &&
          FerryPolicy.Source(rowId, 0, 0, false, false, 71, 71, 0, 6500) == TicketSource.Missing,
          "无来源和失效原票均不接管");
    Check(FerryPolicy.Source(rowId, 0, rowId + 1, false, true, 71, 71, 0, 200) == TicketSource.Conflict &&
          FerryPolicy.Source(rowId, 0, 0, true, false, 71, 71, 0, 200) == TicketSource.Conflict &&
          FerryPolicy.Source(rowId, 0, 0, false, false, 72, 71, 0, 200) == TicketSource.Conflict &&
          FerryPolicy.Source(rowId, 0, 0, false, false, 72, 0, 71, 200) == TicketSource.Conflict,
          "其他航线、其他现场对象及窗口被替换都不操作");
    var current = FerryPolicy.Parse(snippet, failure, fromArea, clock, true)
        ?? throw new Exception($"不能核实 MTR 交还的航线 {rowId}");
    Check(current.Warp == rowId && current.Npc == npcId && current.Gil == amount &&
        current.Territory == fromArea && current.DestinationZone == toArea &&
        current.Reached(toArea, current.Arrival) && !current.Reached(129, current.Arrival), $"航线 {rowId} 必须核实到达区");
    Check(FerryPolicy.Connections(snippet, current).Length == 0, "现场路线无需二次付款");
    if (cross)
    {
        var second = Cross().Replace("5. Warp T129", "1. Walking\n2. Walking\n3. Walking\n4. Walking\n5. Warp T129")
            .Replace("[18.52s]", "6. Walking T628, cost 1, fare 0 gil, metadata \n" +
                "7. Warp T613 (红玉海) <102.44, 0.279, -550.941> to T613 (红玉海) <561.983, 0.94, 840.513>, cost 7.0, fare 30 gil, metadata 131290:1024622:npc\n[18.52s]");
        Check(FerryPolicy.Connections(second, current) is [{ Warp: 131290, Npc: 1024622, Gil: 30 }],
            "后续付费只接受同一计划另一张有报价的船票");
        Check(FerryPolicy.Connections(second.Replace("131290:", "131253:"), current).Length == 0,
            "不能再买同一航线");
        Check(FerryPolicy.Parse(snippet, failure, fromArea, clock.AddSeconds(6), true, true) != null &&
            FerryPolicy.Parse(snippet, failure, fromArea, clock.AddSeconds(6), true, false) == null,
            "其他插件先换区时只可核对抵达，不能再发确认");
    }
    var title = game.Excel.GetSheet<ENpcResident>().GetRow(npcId);
    var vessel = game.Excel.GetSheet<ENpcBase>().GetRow(npcId);
    var transport = game.Excel.GetSheet<Warp>().GetRow(rowId);
    var proof = FerryTicket.Resolve(current, title, vessel, transport, true);
    Check(proof?.Exact(actualPrompt) == true && !proof.Exact(actualPrompt.Replace("前往","购买")) &&
        !proof.Exact(actualPrompt.Replace("金币","万金币")), $"国服现场船票 {rowId} 逐字和金额核实");
    Check(FerryTicket.Resolve(current, title, vessel, transport, false) == null &&
        FerryTicket.Resolve(current with { Gil = amount + 1 }, title, vessel, transport, true) == null &&
        FerryTicket.Resolve(current with { ToTerritory = 764 }, title, vessel, transport, true) == null,
        "拒绝错误报价、错误目的地、禁止付费");
    Check(FerryPolicy.Parse(snippet, failure, fromArea, clock) == null &&
        FerryPolicy.Parse(snippet, failure, fromArea, clock.AddSeconds(4), true) == null &&
        FerryPolicy.Parse(snippet.Replace($"IDs {rowId}/", "IDs 131073/"), failure, fromArea, clock, true) == null &&
        FerryPolicy.Parse(snippet.Replace("Caller: Wayfinder", "Caller: Another"), failure, fromArea, clock, true) == null,
        "禁止将残留确认当超时重新交互，拒绝过期、他人和替换航线");
}
Console.WriteLine($"PASS WayfinderFerry · {count} 项");

static string Cross() => """
MappingTheRealm 2.0.0.5 route report
Started 2026-12-28T16:37:07.1174520+00:00
Request: PathToArea
Caller: Wayfinder
From: T813 (雷克兰德)
To: T613 (红玉海) <319.692, -120.035, -250.904>, radius 2.6
Status: Route failed
[0.30s] Planned route (7 legs)
Mount True, flight True, jumps True, sprint True, teleport True, aethernet True, warps True, porter True
Mount available here True, flight available here True, minimum mount distance 0, minimum teleport distance 0, minimum gil reserve 0, minimum paid travel savings 0s
Connection checks True, prefer cheapest True, prefer fastest False, excluded aetherytes []
5. Warp T129 (利姆萨·罗敏萨下层甲板) <-357.309, 8, 45.816> to T628 (黄金港) <-127.219, -7, -58.84>, cost 6.0, fare 300 gil, metadata 131253:1021536:npc
[18.52s] Using warp to T628 (黄金港)
Leg 5/7, from T129 (利姆萨·罗敏萨下层甲板), position <-127.219, -7, -58.84>, fallback , IDs 131253/1021536/0, flags 0x0
[18.63s] Leg 5 interrupted
Step 5/7 (Using warp, T129 (利姆萨·罗敏萨下层甲板) -> T628 (黄金港)): Warp 131253 showed an unexpected confirmation prompt.
[18.64s] Route failed
Step 5/7 (Using warp, T129 (利姆萨·罗敏萨下层甲板) -> T628 (黄金港)): Warp 131253 showed an unexpected confirmation prompt.
""";

static string Sample() => """
MappingTheRealm 2.0.0.5 route report
Started 2026-12-28T14:51:25.3605212+00:00
Request: PathToArea
Caller: Wayfinder
From: T177 (后桅旅店)
To: T613 (红玉海) <281.668, 16.3455, 846.914>, radius 2.6
Status: Route failed
[0.26s] Planned route (3 legs)
Mount True, flight True, jumps True, sprint True, teleport True, aethernet True, warps True, porter True
Mount available here False, flight available here False, minimum mount distance 0, minimum teleport distance 0, minimum gil reserve 0, minimum paid travel savings 0s
Connection checks True, prefer cheapest False, prefer fastest True, excluded aetherytes []
3. Warp T613 (红玉海) <102.44, 0.279, -550.941> to T613 (红玉海) <561.983, 0.94, 840.513>, cost 7.0, fare 30 gil, metadata 131290:1024622:npc
[37.24s] Using warp to T613 (红玉海)
Leg 3/3, from T613 (红玉海), position <561.983, 0.94, 840.513>, fallback <102.44, 0.279, -550.941>, IDs 131290/1024622/0, flags 0x0
[47.24s] Leg 3 interrupted
Step 3/3 (Using warp, T613 (红玉海) -> T613 (红玉海)): The step did not complete.
[47.27s] Route failed
Step 3/3 (Using warp, T613 (红玉海) -> T613 (红玉海)): The step did not complete.
""";
