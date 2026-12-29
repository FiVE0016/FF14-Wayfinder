using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Plugin;

namespace LocalToolkit;

// Navex 1.0.4: Move.CurrentPlanID can be zero during a direct path or a separate
// query. Observe the live provider's public state instead of copying its route.
internal sealed class NavexNavigation(IDalamudPluginInterface pi)
{
    private readonly NavigationChannel currentPlan = new(pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID"));
    private static readonly ConditionalWeakTable<Delegate, Reader> Readers = new();
    internal static void ClearCache() => Readers.Clear();

    internal NavigationStatus Read(Assembly? provider)
    {
        if (provider == null) return new(NavigationState.Missing);
        try { return Observe(provider, currentPlan.Handler); }
        catch (Exception) { return new(NavigationState.Unknown, "无法读取 Navex 状态"); }
    }

    private static NavigationStatus Observe(Assembly provider, Delegate? source)
    {
        if (source is not Func<ulong> || source.Method.Module.Assembly != provider)
            return new(NavigationState.Unknown, "等待 Navex 接口");
        // Do not pin old providers after unload or reuse a stale reader on reload.
        var reader = Readers.GetValue(source, static handler => new Reader(handler));
        return reader.Sample?.Invoke() ?? new(NavigationState.Unknown, "Navex 状态接口不匹配");
    }

    private sealed class Reader
    {
        internal readonly Func<NavigationStatus>? Sample;

        internal Reader(Delegate handler)
        {
            var owner = handler.Target;
            if (owner == null || owner.GetType().FullName != "Navex.Integration.PluginIPC" ||
                owner.GetType().Assembly.GetName().Name != "Navex" || handler.Method.DeclaringType != owner.GetType()) return;
            try
            {
                // Resolve by type; the captured constructor field names are compiler generated.
                var assembly = owner.GetType().Assembly;
                object Service(string name)
                {
                    var type = assembly.GetType("Navex.Runtime." + name, true)!;
                    return owner.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                        .Single(f => f.FieldType == type).GetValue(owner) ?? throw new InvalidOperationException();
                }
                static Func<bool> Flag(object obj, string name) =>
                    obj.GetType().GetProperty(name)!.GetMethod!.CreateDelegate<Func<bool>>(obj);

                var executor = Service("NavigationMoveExecutor");
                var get = executor.GetType().GetMethod("GetState", Type.EmptyTypes)!;
                var state = get.ReturnType;
                if (state != assembly.GetType("Navex.Movement.NavigationMoveState") ||
                    Enum.GetUnderlyingType(state) != typeof(int) ||
                    !Enum.GetNames(state).SequenceEqual(["Idle", "Planning", "Moving", "Unstucking", "Paused"]) ||
                    !Enum.GetValuesAsUnderlyingType(state).Cast<int>().SequenceEqual([0, 1, 2, 3, 4])) return;
                var movement = get.CreateDelegate<Func<int>>(executor);
                var queries = Flag(Service("NavigationService"), "HasActiveQueries");
                var loader = Service("NavDataLoader");
                var ground = Flag(loader, "IsGroundReady");
                var ready = Flag(loader, "IsReady");
                var building = Flag(loader, "IsBuilding");
                Sample = () => movement() switch
                {
                    1 => new(NavigationState.Calculating),
                    2 => new(NavigationState.Moving),
                    3 => new(NavigationState.Moving, "正在脱困"),
                    4 => new(NavigationState.Paused, "保留当前路线"),
                    0 when queries() => new(NavigationState.Calculating, "有路径查询"),
                    0 when ready() => new(NavigationState.Idle),
                    0 when ground() => new(NavigationState.Idle, "地面就绪，飞行未就绪"),
                    0 => new(NavigationState.Loading, building() ? "正在生成导航网格" : "地面网格未就绪"),
                    _ => new(NavigationState.Unknown, "未知移动状态"),
                };
            }
            catch (Exception) { /* A different contract must never look idle. */ }
        }
    }
}
