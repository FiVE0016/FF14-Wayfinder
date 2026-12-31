using System.Collections;
using System.Numerics;
using System.Reflection;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit;

// No persisted switch in the other plugin. Every decision expires with the frame's
// input. Restrict this to the final ordinary steering vector, never the executor.
internal sealed class FieldMovementGuard(IDalamudPluginInterface pi, IClientState client,
    IObjectTable objects, ICondition flags, IPluginLog log) : IDisposable
{
    private static FieldMovementGuard? current;
    private readonly IdleWatch idle = new();
    private TargetHarmonyPatch? patch;
    private Binding? binding;
    private long next, sampled, nextLog;
    private bool exclusive, yielding, disposed, reported;
    private uint territory, player;

    internal sealed class IdleWatch
    {
        private long start, last;
        private Vector3 origin;
        internal void Reset() => start = last = 0;
        internal bool Block(long now, Vector3 position, bool ownsRoute)
        {
            if (ownsRoute) { Reset(); return true; }
            // Measure net displacement, not input, facing or the run animation.
            if (last == 0 || now - last > 500 || now < last ||
                Vector3.DistanceSquared(position, origin) >= 0.25f)
            {
                origin = position;
                start = now;
            }
            last = now;
            return now - start >= 1500;
        }
    }

    internal void Update(long now, bool ownsRoute, bool yield)
    {
        if (disposed) return;
        exclusive = ownsRoute;
        yielding = yield;
        sampled = now;
        if (now < next) return;
        next = now + 3000;
        try
        {
            if (patch is { Owned: true } && BossProvider.IsLoaded(pi, patch.Assembly)) return;
            Remove();
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => !a.IsDynamic &&
                a.GetName().Name == BossProvider.Reborn && BossProvider.IsLoaded(pi, a));
            if (asm == null) return;
            var adapter = new Binding(asm);
            var callback = typeof(FieldMovementGuard).GetMethod(nameof(AfterHints),
                BindingFlags.Static | BindingFlags.NonPublic)!;
            patch = new(adapter.Execute, callback, "LocalToolkit.FieldMovement." + callback.Module.Assembly.GetName().Name);
            patch.InstallPostfix();
            binding = adapter;
            Volatile.Write(ref current, this);
            reported = false;
            log.Information("野外移动协调已就绪，保留手动移动、独立路线与战斗避险。");
        }
        catch (Exception e)
        {
            Remove();
            next = now + 30000;
            if (!reported) log.Warning(e, "野外移动接口未通过检查，保留原有移动。");
            reported = true;
        }
    }

    private static void AfterHints(object __instance)
    {
        if (Volatile.Read(ref current) is not { disposed: false } guard) return;
        try { guard.OnHints(__instance); }
        catch (Exception e)
        {
            guard.idle.Reset();
            if (!guard.reported) guard.Report(e);
        }
    }

    private void Report(Exception e)
    {
        reported = true;
        log.Warning(e, "本帧未接管野外移动，保留原有方向。");
    }

    private void OnHints(object executor)
    {
        var now = Environment.TickCount64;
        if (binding is not { } api || now - sampled > 500 || yielding ||
            !client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.InCombat] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon] ||
            objects.LocalPlayer is not { IsDead: false } self || client.TerritoryType == 0 ||
            !api.Ordinary(executor, out var move))
        {
            idle.Reset();
            return;
        }
        if (territory != client.TerritoryType || player != self.EntityId)
        {
            territory = client.TerritoryType;
            player = self.EntityId;
            idle.Reset();
        }
        if (!idle.Block(now, self.Position, exclusive)) return;
        api.Direction.SetValue(move, null);
        if (now < nextLog) return;
        nextLog = now + 15000;
        log.Information(exclusive ? "野外移动协调，普通自动移动让出任务或导航控制。" :
            "野外移动协调，持续 1.5 秒没有移出半米，暂停无目标自动移动。");
    }

    private sealed class Binding
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private readonly FieldInfo movement, hints, source, vector, destination, interact, spin, input, manager, master;
        private readonly FieldInfo[] zones;
        private readonly object ordinary, zero;
        internal readonly FieldInfo Direction;
        internal readonly MethodInfo Execute;

        internal Binding(Assembly asm)
        {
            static FieldInfo Field(Type type, string name) => type.GetField(name, Instance) ??
                throw new MissingFieldException(type.FullName, name);
            var executor = asm.GetType("BossMod.HintExecutor", true)!;
            Execute = executor.GetMethod("Execute", Instance, []) ?? throw new MissingMethodException();
            if (!PluginCompatibility.MatchesMethods(asm, Execute)) throw new NotSupportedException("HintExecutor");
            movement = Field(executor, "_movementOverride");
            hints = Field(executor, "_hints");
            var type = hints.FieldType;
            source = Field(type, "_forcedMovementSource");
            ordinary = Enum.Parse(source.FieldType, "Automovement");
            vector = Field(type, "_forcedMovement");
            destination = Field(type, "_forcedDestination");
            interact = Field(type, "InteractWithTarget");
            zones = [Field(type, "ForbiddenZones"), Field(type, "TemporaryObstacles"),
                Field(type, "ForbiddenDirections"), Field(type, "GoalZones")];
            var ai = asm.GetType("BossMod.AI.AIManager", true)!;
            manager = ai.GetField("Instance", BindingFlags.Static | BindingFlags.Public)!;
            master = Field(ai, "MasterSlot");
            Direction = Field(movement.FieldType, "DesiredDirection");
            spin = Field(movement.FieldType, "DesiredSpinDirection");
            input = Field(movement.FieldType, "UserMove");
            if (manager?.FieldType != ai || master.FieldType != typeof(int) ||
                Direction.FieldType != typeof(Vector3?) || Direction.IsInitOnly ||
                vector.FieldType != typeof(Vector3?) || !input.FieldType.IsValueType ||
                zones.Any(f => !typeof(ICollection).IsAssignableFrom(f.FieldType)))
                throw new NotSupportedException("MovementOverride");
            zero = Activator.CreateInstance(input.FieldType)!;
        }

        internal bool Ordinary(object executor, out object? move)
        {
            move = null;
            if (!Execute.DeclaringType!.IsInstanceOfType(executor) ||
                movement.GetValue(executor) is not { } m || Direction.GetValue(m) is not Vector3 v ||
                v == Vector3.Zero || hints.GetValue(executor) is not { } h ||
                !ordinary.Equals(source.GetValue(h)) || !v.Equals(vector.GetValue(h)) ||
                spin.GetValue(m) != null || !zero.Equals(input.GetValue(m)) ||
                destination.GetValue(h) != null || interact.GetValue(h) != null ||
                manager.GetValue(null) is not { } ai || master.GetValue(ai) is not 0) return false;
            foreach (var zone in zones)
                if (zone.GetValue(h) is not ICollection { Count: 0 }) return false;
            move = m;
            return true;
        }
    }

    private void Remove()
    {
        Interlocked.CompareExchange(ref current, null, this);
        idle.Reset();
        binding = null;
        try { patch?.Remove(); }
        catch (Exception e) { log.Warning(e, "野外移动回调已停用，卸载时遇到异常。"); }
        patch = null;
    }

    public void Dispose()
    {
        disposed = true;
        Remove();
    }
}
