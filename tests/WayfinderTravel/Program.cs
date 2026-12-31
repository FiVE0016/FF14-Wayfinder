using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin;
using Wayfinder;

// Keep this test offline. Use the installed assemblies' real IPC conversion
// and immutable configuration merge, with a probe in place of a route handler.
var mtr = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("MTR_DLL");
var api = Environment.GetEnvironmentVariable("DALAMUD_HOME");
if (string.IsNullOrWhiteSpace(api) || !File.Exists(mtr))
    throw new ArgumentException("指定 DALAMUD_HOME 和 MTR_DLL，或把 MappingTheRealm.dll 路径作为第一个参数。");
mtr = Path.GetFullPath(mtr);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    foreach (var root in new[] { api, Path.GetDirectoryName(mtr)! })
    {
        var candidate = Path.Combine(root, $"{name.Name}.dll");
        if (File.Exists(candidate)) return context.LoadFromAssemblyPath(candidate);
    }
    return null;
};
var tests = 0;
void Check(bool result, string reason)
{
    if (!result) throw new InvalidOperationException(reason);
    tests++;
}

var dalamud = typeof(IDalamudPluginInterface).Assembly;
var plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(mtr);
DiveTests.Run(plugin, Check);
TransportTests.Run(Check);
var water = TravelGraph.SwimOptions();
Check(water["StayInZone"] is true && water["LandAndDismount"] is false &&
    new[]{"UseMount", "UseFlight", "UseAetherytes", "UseWarps", "UseAethernet", "UseChocoboPorter"}.All(k => water[k] is false),
    "开阔水域只用同图三维路径，禁用一切收费交通、骑乘和强制落地");
Check(WaterRouting.NeedsGraph(true, WaterLayer.Dry) && WaterRouting.NeedsGraph(false, WaterLayer.Dome) &&
    WaterRouting.NeedsGraph(false, WaterLayer.Open) && !WaterRouting.NeedsGraph(false, WaterLayer.Dry),
    "短途涉水、出水和干燥穹顶需使用 MTR");
Check(WaterRouting.MayContinue(true, true, false, false, false) &&
    !WaterRouting.MayContinue(false, true, false, false, false) &&
    !WaterRouting.MayContinue(true, true, true, false, false) &&
    !WaterRouting.MayContinue(true, true, false, true, false) &&
    !WaterRouting.MayContinue(true, true, false, false, true),
    "允许 MTR 原行程潜水，不放行地面骑行、搭乘、特殊载具或变身");
var options = plugin.GetType("MappingTheRealm.Ipc.MovementOptions", true)!;
var config = plugin.GetType("MappingTheRealm.MappingConfiguration", true)!;
var before = Activator.CreateInstance(config)!;
const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
var apply = config.GetMethod("WithMovementOptions", instance)!;
config.GetProperty("MinimumGilReserve")!.SetValue(before, 12345);
Check(TravelGraph.Compatible(plugin, options), "本机 MovementOptions 不兼容");
Check(!TravelGraph.Compatible(dalamud, options), "不能接受跨程序集的选项");
Check(!TravelGraph.Compatible(plugin, config), "拒绝错误类型");
var channel = dalamud.GetType("Dalamud.Plugin.Ipc.Internal.CallGateChannel", true)!;
var gate = Activator.CreateInstance(channel, "Wayfinder.OfflineTest")!;
var invoke = channel.GetMethod("InvokeFunc", instance)!.MakeGenericMethod(typeof(Task));
var register = typeof(Probe).GetMethod(nameof(Probe.Attach))!.MakeGenericMethod(options);
var probe = new Probe();
register.Invoke(probe, [gate]);
bool Flag(object entry, string name) => entry.GetType().GetProperty(name)!.GetValue(entry) is true;
int Reserve(object entry) => (int)config.GetProperty("MinimumGilReserve")!.GetValue(entry)!;
foreach (var fare in Enum.GetValues<FareMode>())
for (var mask = 0; mask < 16; mask++)
{
    bool mount = (mask & 1) != 0, flight = (mask & 2) != 0, local = (mask & 4) != 0, teleport = (mask & 8) != 0;
    var request = TravelGraph.Options(fare, mount, flight, local, teleport);
    var paid = !local && teleport && fare != FareMode.FreeOnly;
    var coords = new Vector3(24, 55, 62);
    object[] fields = [132u, coords, 1.2f, true, request];
    probe.Received = null;
    Check(invoke.Invoke(gate, [fields]) is Task { IsCompletedSuccessfully: true }, "IPC 类型转换失败");
    var received = probe.Received!;
    Check(received?.GetType() == options, "错误的实际类型");
    foreach (var (key, value) in request)
        Check(value.Equals(options.GetProperty(key)!.GetValue(received)), "选项传递失败 " + key);
    Check(options.GetProperty("QueueIfBusy")!.GetValue(received) is false &&
        options.GetProperty("ReplaceOwnRoute")!.GetValue(received) is false, "不能排队或取代现有路线");
    Check(Flag(received!, "LandAndDismount"), "到达后需要落地和下骑");
    var merged = apply.Invoke(before, [received])!;
    Check(Flag(merged, "UseMount") == mount, "骑乘");
    Check(Flag(merged, "UseFlight") == (mount && flight), "飞行依赖骑乘");
    Check(Flag(merged, "StayInZone") == local, "本地图限制");
    Check(Flag(merged, "UseAethernet") != local, "跨区允许免费城内水晶");
    Check(Flag(merged, "UseAetherytes") == paid, "大水晶");
    Check(Flag(merged, "UseWarps") == paid, "NPC 传送");
    Check(Flag(merged, "UseChocoboPorter") == paid, "陆行鸟");
    Check(Flag(merged, "PreferCheapest") == (fare == FareMode.Cheapest), "最便宜策略");
    Check(Flag(merged, "PreferFastest") == (fare != FareMode.Cheapest), "允许路线中最快策略");
    Check(Reserve(merged) == (paid ? 12345 : 999_999_999), "保留费用下限或零预算");
    Check(Reserve(before) == 12345 && !ReferenceEquals(merged, before), "不能改变原配置");
}
Check(probe.Count == 48, "应恰好收到 48 次无副作用的路由参数");
foreach (var fare in Enum.GetValues<FareMode>())
foreach (var pay in new[] { true, false })
foreach (var teleport in new[] { true, false })
{
    var soloTickets = pay && teleport && fare != FareMode.FreeOnly;
    var fares = new TravelFares(fare, teleport, pay, false);
    var request = TravelGraph.Options(fares.Strategy, true, true, false, fares.Teleport,
        autoPayFares: fares.Tickets, party: true, allowFreeWarps: fares.AllowFreeWarps);
    object[] fields = [132u, new Vector3(24, 55, 62), 1.2f, true, request];
    Check(invoke.Invoke(gate, [fields]) is Task { IsCompletedSuccessfully: true }, "组队路线 IPC");
    var merged = apply.Invoke(before, [probe.Received])!;
    Check(!Flag(merged, "UseAetherytes") && Flag(merged, "UseAethernet") &&
        Flag(merged, "UseMount") && Flag(merged, "UseFlight") && !Flag(merged, "StayInZone") &&
        Flag(merged, "UseWarps") == (teleport && pay) && Flag(merged, "UseChocoboPorter") == soloTickets &&
        Reserve(merged) == (teleport && fare != FareMode.FreeOnly ? 12345 : 999_999_999),
        "组队禁大水晶，保留城内水晶、个人交通、步行换区和飞行");
}
foreach (var mode in Enum.GetValues<FareMode>())
foreach (var grouped in new[] { false, true })
foreach (var enabled in new[] { false, true })
foreach (var pay in new[] { false, true })
{
    var normal = new TravelFares(mode, enabled, pay, false);
    Check(normal.Strategy == mode && normal.Teleport == enabled &&
        normal.Tickets == (enabled && pay && mode != FareMode.FreeOnly) &&
        normal.AllowFreeWarps == (enabled && pay && mode == FareMode.FreeOnly) &&
        normal.MayCharge(true, grouped) == (enabled && mode != FareMode.FreeOnly && (!grouped || pay)) &&
        !normal.MayCharge(false, grouped), "按本次组队和付费许可判断跨区行程，城内无扣费风险");
    var pending = normal with { Unsettled = true };
    Check(!pending.Teleport && !pending.Tickets && !pending.MayCharge(true, grouped) &&
        pending.Strategy == FareMode.FreeOnly && pending.AllowFreeWarps == (enabled && pay),
        "原行程未确认时禁止再次请求大水晶或购票，保留玩家允许的免费入口");
    var request = TravelGraph.Options(pending.Strategy, true, true, false, pending.Teleport,
        autoPayFares: pending.Tickets, party: grouped, allowFreeWarps: pending.AllowFreeWarps);
    object[] fields = [132u, new Vector3(24, 55, 62), 1.2f, true, request];
    Check(invoke.Invoke(gate, [fields]) is Task { IsCompletedSuccessfully: true }, "未决交通的免费续程 IPC");
    var merged = apply.Invoke(before, [probe.Received])!;
    Check(Flag(merged, "UseWarps") == (enabled && pay), "未决恢复尊重两个交通开关");
    Check(Reserve(merged) == 999_999_999 && !Flag(merged, "UseAetherytes") &&
        !Flag(merged, "UseChocoboPorter") && Flag(merged, "UseAethernet") &&
        Flag(merged, "UseMount") && Flag(merged, "UseFlight") && Flag(probe.Received!, "LandAndDismount"),
        "未决恢复保留免费城内水晶、地面与飞行，不允许任何收费边");
}
foreach (var strategy in Enum.GetValues<FareMode>())
foreach (var teleport in new[] { false, true })
{
    var local = TravelGraph.Options(strategy, false, false, true, teleport, cityNetwork: true, allowFreeWarps: true);
    object[] p = [132u, new Vector3(24, 55, 62), 1.2f, true, local];
    Check(invoke.Invoke(gate, [p]) is Task { IsCompletedSuccessfully: true }, "城内水晶 IPC");
    var merged = apply.Invoke(before, [probe.Received])!;
    Check(Flag(merged, "StayInZone") && Flag(merged, "UseAethernet") && !Flag(merged, "UseAetherytes") &&
        !Flag(merged, "UseWarps") && !Flag(merged, "UseChocoboPorter") && Reserve(merged) == 999_999_999,
        "同图允许城内网络，禁用大水晶、渡船和驿站，即使允许付费");
    Check(Flag(merged, "PreferFastest") == (strategy != FareMode.Cheapest) && Reserve(before) == 12345,
        "城内路线保留策略，不更改 MTR 全局设置");
}
try { TravelGraph.Options(FareMode.Fastest, false, false, false, true, cityNetwork: true); throw new Exception("未拒绝越区"); }
catch (ArgumentException) { Check(true, "城内路线不得越区"); }
foreach (var (mount, id, roulette, ferry) in new[] {
    (true, 236u, false, false), (true, 236u, false, true), (true, 0u, true, false),
    (false, 236u, false, false), (true, 0u, false, false) })
{
    var ride = TravelGraph.Options(FareMode.FreeOnly, mount, true, false, false, ferry, id, roulette);
    var sent = mount && (id > 0 || roulette);
    Check(ride.ContainsKey("MountId") == sent && ride.ContainsKey("UseMountRoulette") == sent, "坐骑继承与禁用");
    object[] request = [132u, new Vector3(24, 55, 62), 1.2f, true, ride];
    Check(invoke.Invoke(gate, [request]) is Task { IsCompletedSuccessfully: true }, "坐骑 IPC");
    var result = apply.Invoke(before, [probe.Received])!;
    if (sent)
        Check((uint)config.GetProperty("MountId", instance)!.GetValue(result)! == id &&
            Flag(result, "UseMountRoulette") == roulette, "指定坐骑、轮盘或渡船后续程");
    Check(Reserve(result) == 999_999_999 && Reserve(before) == 12345, "坐骑不改费用或原配置");
}
foreach (var fare in Enum.GetValues<FareMode>())
foreach (var pay in new[] { false, true })
{
    var fares = new TravelFares(fare, true, pay, false);
    var transport = TravelGraph.Options(fares.Strategy, true, true, false, fares.Teleport,
        autoPayFares: fares.Tickets, allowFreeWarps: fares.AllowFreeWarps);
    object[] p = [132u, new Vector3(24, 55, 62), 1.2f, true, transport];
    Check(invoke.Invoke(gate, [p]) is Task { IsCompletedSuccessfully: true }, "船费与驿站费 IPC");
    var merged = apply.Invoke(before, [probe.Received])!;
    var paid = fare != FareMode.FreeOnly;
    Check(Reserve(merged) == (paid ? 12345 : 999_999_999), "禁止付费时 NPC 入口的预算为零");
    Check(Flag(merged, "UseWarps") == pay && Flag(merged, "UseChocoboPorter") == (paid && pay) &&
        Flag(merged, "UseAetherytes") == paid, "关闭船费保留传送，禁止付费优先");
}
var noTicket = TravelGraph.Options(FareMode.Fastest, true, true, false, true,
    autoPayFares: false, allowFreeWarps: true);
Check(noTicket["UseWarps"] is false && noTicket["UseChocoboPorter"] is false,
    "即使误带免费入口许可，非零预算路线也不应绕过购票开关");
var continuation = TravelGraph.Options(FareMode.FreeOnly, true, true, false, false, afterFerry: true);
object[] continuationFields = [132u, new Vector3(24, 55, 62), 1.2f, true, continuation];
Check(invoke.Invoke(gate, [continuationFields]) is Task { IsCompletedSuccessfully: true }, "渡船后 IPC 参数");
var remaining = apply.Invoke(before, [probe.Received])!;
Check(Reserve(remaining) == 999_999_999 && Flag(remaining, "UseWarps") &&
    !Flag(remaining, "UseAetherytes") && !Flag(remaining, "UseChocoboPorter") &&
    options.GetProperty("ReplaceOwnRoute")!.GetValue(probe.Received) is false &&
    options.GetProperty("QueueIfBusy")!.GetValue(probe.Received) is false, "渡船续程仅保留零预算换区");
try { TravelGraph.Options(FareMode.Fastest, true, true, false, true, true); throw new Exception("未拒绝付费重开"); }
catch (ArgumentException) { tests++; }
Check(TravelGraph.ArrivalRadius(2.85f) < 2.85f && TravelGraph.ArrivalRadius(1.4f) < 1.4f, "收紧到达半径");
foreach (var bad in new[] { float.NaN, 0f, float.PositiveInfinity, -1f, 11f })
{
    try { TravelGraph.ArrivalRadius(bad); throw new Exception("未拒绝非法范围"); }
    catch (ArgumentOutOfRangeException) { tests++; }
}
try { TravelGraph.Options((FareMode)99, false, false, false, true); throw new Exception("未拒绝未知费用策略"); }
catch (ArgumentOutOfRangeException) { tests++; }
Console.WriteLine($"PASS WayfinderTravel · {tests} 项，48 组费用与导航选项，Dalamud {dalamud.GetName().Version}，MTR {plugin.GetName().Version}");

internal sealed class Probe
{
    internal int Count;
    internal object? Received;
    public void Attach<T>(object gate) => gate.GetType().GetProperty("Func")!.SetValue(gate,
        new Func<uint, Vector3, float, bool, T, Task>(Receive<T>));

    private Task Receive<T>(uint territory, Vector3 location, float radius, bool height, T options)
    {
        if (territory != 132 || location != new Vector3(24, 55, 62) || radius != 1.2f || !height)
            throw new ArgumentException("寻路坐标、距离或高度判定参数丢失。");
        Received = options;
        Count++;
        return Task.CompletedTask;
    }
}
