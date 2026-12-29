using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Wayfinder;

// Exercise real MTR 2.0.0.5 and 2.0.0.6 queue, report and property types offline. No
// services, IPC endpoints, game objects or navigation commands are started.
var dll = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("MTR_DLL");
var api = Environment.GetEnvironmentVariable("DALAMUD_HOME");
if (!File.Exists(dll) || !Directory.Exists(api)) throw new ArgumentException("请指定 MTR_DLL 和 DALAMUD_HOME。");
var mtr = Path.GetDirectoryName(Path.GetFullPath(dll))!;
var loader = AssemblyLoadContext.Default;
loader.Resolving += (ctx, n) =>
{
    foreach (var dir in new[] { mtr, api })
    {
        var file = Path.Combine(dir, n.Name + ".dll");
        if (File.Exists(file)) return ctx.LoadFromAssemblyPath(file);
    }
    return null;
};
var plugin = loader.LoadFromAssemblyPath(Path.GetFullPath(dll));
var travel = loader.LoadFromAssemblyPath(Path.Combine(mtr, "MappingTheRealm.WorldTravel.dll"));
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
Type T(string name) => plugin.GetType("MappingTheRealm." + name, true)!;
object Empty(string name) => RuntimeHelpers.GetUninitializedObject(T(name));
void Field(object o, string key, object? v) => o.GetType().GetField(key, flags)!.SetValue(o, v);
void Set(object o, string key, object? v)
{
    var p = o.GetType().GetProperty(key, flags)!;
    p.SetValue(o, p.PropertyType.IsEnum ? Enum.Parse(p.PropertyType, (string)v!) : v);
}
object? Call(object o, string name, params object?[] argv)
{
    var method = o.GetType().GetMethod(name, flags)!;
    // 2.0.0.6 appends an optional IPC caller to the report entry.
    if (name == "Record" && method.GetParameters() is [_, _, _, { IsOptional: true }])
        argv = [.. argv, Type.Missing];
    return method.Invoke(o, argv);
}
int count = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
    ++count;
}

var host = Empty("TravelHost");
var status = T("TravelHost").GetMethod("NavigationStatus", flags)!.CreateDelegate<Func<string>>(host);
var queue = Activator.CreateInstance(T("RouteQueue"))!;
using var cancel = new CancellationTokenSource();
var route = Activator.CreateInstance(T("ActiveRoute"), "Wayfinder", cancel)!;
((Task)Call(queue, "Enqueue", route, false, false)!).GetAwaiter().GetResult();
Field(host, "routeQueue", queue);
var nav = Empty("RealmNavigator");
var executor = Empty("RouteExecutor");
Field(nav, "executor", executor);
Field(host, "navigator", typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(nav.GetType()).Invoke(null, [nav]));
var source = new Vector3(102.44f, 0.279f, -550.941f);
var end = new Vector3(561.983f, 0.94f, 840.513f);
var command = Activator.CreateInstance(travel.GetType("MappingTheRealm.MappingCommand", true)!)!;
Set(command, "Type", "UseWarp");
Set(command, "FromTerritoryId", 613u);
Set(command, "TargetTerritoryId", 613u);
Set(command, "Position", end);
Set(command, "FallbackPosition", source);
Set(command, "PrimaryId", 131290u);
Set(command, "SecondaryId", 1024622u);
Field(executor, "activeCommand", command);
var step = Activator.CreateInstance(T("CoreTravelStep"))!;
Set(step, "Mode", "Warp");
Set(step, "FromTerritoryId", 613u);
Set(step, "ToTerritoryId", 613u);
Set(step, "From", source);
Set(step, "To", end);
Set(step, "GilCost", 30UL);
Set(step, "MetadataId", "131290:1024622:npc");
var steps = Array.CreateInstance(step.GetType(), 5);
steps.SetValue(step, 2);
Set(executor, "CurrentRouteSteps", steps);
Set(executor, "CurrentRouteStepIndex", 2);

const string plan = """
Mount True, flight True, jumps True, sprint True, teleport True, aethernet True, warps True, porter True
Mount available here False, flight available here False, minimum mount distance 0, minimum teleport distance 0, minimum gil reserve 1200, minimum paid travel savings 0s
Connection checks True, prefer cheapest False, prefer fastest True, excluded aetherytes []
1. Teleport T819
2. Flying T613
3. Warp T613 (红玉海) <102.44, 0.279, -550.941> to T613 (红玉海) <561.983, 0.94, 840.513>, cost 7.0, fare 30 gil, metadata 131290:1024622:npc
4. Flying T613
5. Warp T613 to T764
""";
const string detail = "Leg 3/5, from T613 (红玉海), position <561.983, 0.94, 840.513>, fallback <102.44, 0.279, -550.941>, IDs 131290/1024622/0, flags 0x0";
object Report(string text = plan, string cmd = detail, string caller = "Wayfinder", string request = "PathToArea")
{
    var o = Activator.CreateInstance(T("TravelReport"), request, caller, "T819 (水晶都)", "T764 (醴泉神社) <61.7695, -90, -478.109>, radius 2.6")!;
    Call(o, "Record", "Planned route (5 legs)", text, true);
    Call(o, "Record", "Using warp to T613 (红玉海)", cmd, true);
    Field(host, "latestReport", o);
    return o;
}
var reader = new BoardingEvidence();
bool Candidate() => reader.Read(plugin, status, 613, out _);
var report = Report();
Check(reader.Read(plugin, status, 613, out var leg) &&
    leg == new FerryLeg(131290, 1024622, 613, source, end, 30, 1200), "取得当前船票及原计划保留金额");
Check(reader.Read(plugin, status, 613, out var repeat) && ReferenceEquals(leg, repeat), "同一份快照不重复遍历");
Call(report, "Record", "Game error", "当前状态无法使用。", false);
Check(Candidate(), "579 仍在原登船步骤");
Check(!reader.Read(plugin, status, 628, out var none) && none == null, "当前地图已经改变");
Check(!reader.Read(travel, status, 613, out _), "不是当前 MTR 实例");
Check(!reader.Read(plugin, new Func<string>(() => "UseWarp"), 613, out _), "不采信其他回调");
Call(report, "Record", "Planned route (5 legs)", plan, true);
Check(!Candidate(), "重算作废此前登船步骤");
Report(caller: "Other");
Check(!Candidate(), "报告不属于 WAYFINDER");
Report(request: "MoveTo");
Check(!Candidate(), "同一插件短途移动不可购票");
Report(cmd: detail.Replace("3/5", "2/5"));
Check(!Candidate(), "步骤不符");
Report(cmd: detail.Replace("131290", "131291"));
Check(!Candidate(), "当前命令与记录航线不符");
foreach (var (a, b) in new[] { ("warps True", "warps False"), ("1200", "-1"), ("1200", "999999999"),
    ("reserve 1200", "missing"), ("30 gil", "0 gil"), ("1024622:npc", "1024622:obj"), ("3. Warp", "4. Warp"),
    ("102.44", "202.44"), ("561.983", "561.986") })
{
    Report(text: plan.Replace(a,b));
    Check(!Candidate() && !Candidate(), "拒绝不一致报价 " + b);
}
report = Report();
Check(Candidate(), "恢复正常报告");
foreach (var (key, value) in new (string, object?)[] { ("Type", "Teleport"), ("Flags", 1u), ("PrimaryId", 131291u),
    ("SecondaryId", 0u), ("TargetTerritoryId", 764u), ("FallbackPosition", null), ("Position", source) })
{
    var altered = RuntimeHelpers.GetObjectValue(command);
    Set(altered, key, value);
    Field(executor, "activeCommand", altered);
    Check(!Candidate(), "复核命令 " + key);
}
Field(executor, "activeCommand", command);
Set(step, "GilCost", 50UL);
steps.SetValue(step, 2);
Check(!Candidate(), "同一步变更票价");
Set(step, "GilCost", 30UL);
steps.SetValue(step, 2);
Call(report, "Finish", "Route cancelled", null);
Check(!Candidate(), "已终止的行程");
if (args.Length > 1)
{
    var lines = File.ReadAllLines(args[1]);
    var first = Array.FindIndex(lines, x => x.EndsWith("Planned route (5 legs)", StringComparison.Ordinal)) + 1;
    var movement = Array.FindIndex(lines, x => x.EndsWith("Using warp to T613 (红玉海)", StringComparison.Ordinal)) + 1;
    Check(first > 0 && movement > first, "定位历史行程");
    Report(string.Join('\n', lines[first..(first + 8)]), lines[movement]);
    Check(reader.Read(plugin, status, 613, out var actual) && actual == leg with { Reserve = 0 },
        "使用国服实战计划及命令文本复核路线");
}
Report();
cancel.Cancel();
Check(!Candidate(), "正在停止的路线");
Console.WriteLine($"PASS WayfinderBoarding · {count} 项，MTR {plugin.GetName().Version}");
