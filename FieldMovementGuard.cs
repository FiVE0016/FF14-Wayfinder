using System.Collections;
using System.Numerics;
using System.Reflection;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit;

// .40 may replace Current every frame while a modifier is held. Never cache the
// returned config or fall back to saved settings when the active host is missing.
internal sealed class RebornAiSettings
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly FieldInfo source;
    private readonly PropertyInfo? current;
    private readonly FieldInfo? movement;
    private readonly PropertyInfo? effective;
    internal Type ConfigType { get; }
    internal Type ModeType { get; }
    internal bool UsesModules => current != null;

    internal RebornAiSettings(Assembly assembly)
    {
        var ai = assembly.GetType("BossMod.AI.AIManager", true)!;
        ConfigType = assembly.GetType("BossMod.AI.AIConfig", true)!;
        if (assembly.GetName().Version?.Revision == 40)
        {
            if (!BossProvider.IsRebornBuild(assembly)) throw new NotSupportedException("BMR AISettings");
            var settings = assembly.GetType("BossMod.AI.AISettings", true)!;
            source = ai.GetField("_settings", Private)!;
            current = settings.GetProperty("Current")!;
            movement = ConfigType.GetField("MovementMode")!;
            if (source?.FieldType != settings || current?.PropertyType != ConfigType ||
                current.GetMethod is not { IsStatic: false } || movement == null || movement.FieldType != assembly.GetType("BossMod.AI.AIMovementMode", true))
                throw new NotSupportedException("BMR AISettings.Current");
            ModeType = movement.FieldType;
        }
        else
        {
            source = ai.GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!;
            effective = ConfigType.GetProperty("EffectiveMovementMode")!;
            if (source?.FieldType != ConfigType || effective == null) throw new NotSupportedException("BMR AIConfig");
            ModeType = effective.PropertyType;
        }
    }

    internal object? Current(object ai) => current == null ? source.GetValue(null) :
        source.GetValue(ai) is { } settings ? current.GetValue(settings) : null;
    internal object? Mode(object config) => movement != null ? movement.GetValue(config) : effective!.GetValue(config);
}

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
    private long nextDetail, nextAxes;
    private Disposition lastDisposition;
    private Vector3 lastWish;
    private enum Disposition { None, Pass, Navigation, MapCorrection, Stalled }

    // Only suppress the final unowned correction. Never zero input, cancel
    // a path, or change BMR's follow/movement options.
    internal static bool IsMapCorrection(bool hasMap, bool mapsEnabled, bool followingTarget,
        bool self, bool hasGoal, bool interaction, bool mechanic) =>
        hasMap && mapsEnabled && !followingTarget && self && !hasGoal && !interaction && !mechanic;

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
            objects.LocalPlayer is not { IsDead: false } self || client.TerritoryType == 0)
        {
            Reset();
            return;
        }
        if (territory != client.TerritoryType || player != self.EntityId)
        {
            territory = client.TerritoryType;
            player = self.EntityId;
            Reset();
        }
        if (!api.ReadSteering(executor, out var move, out var wish, out var correction, out var input))
        {
            idle.Reset();
            lastDisposition = Disposition.None;
            return;
        }
        // BMR reads its original axes independently of DesiredDirection. Its
        // cached UserMove can still be nonzero on the exact frame of key-up.
        // Filter only the extra suggestion, even on that frame.
        var decision = correction ? (exclusive ? Disposition.Navigation : Disposition.MapCorrection)
            : input ? Disposition.Pass
            : exclusive ? Disposition.Navigation
            : idle.Block(now, self.Position, false) ? Disposition.Stalled : Disposition.Pass;
        if (correction || exclusive || input) idle.Reset();
        if (decision != Disposition.Pass) api.Direction.SetValue(move, null);
#if JOURNAL
        if (JourneyJournal.Enabled && now >= nextDetail &&
            (decision != lastDisposition || Vector3.Dot(wish, lastWish) < 0 || now >= nextAxes))
        {
            nextDetail = now + 350;
            nextAxes = now + 15000;
            lastWish = wish;
            lastDisposition = decision;
            var why = decision switch
            {
                Disposition.MapCorrection => "已清除无目标障碍图纠偏",
                Disposition.Navigation => "已让出导航",
                Disposition.Stalled => "无进展已让出",
                _ => "未拦截"
            };
            var angle = MathF.Atan2(wish.X, wish.Z) - self.Rotation;
            var turn = MathF.IEEERemainder(angle, MathF.Tau) * 180 / MathF.PI;
            if (decision != Disposition.Pass) JourneyJournal.Intervention(now);
            JourneyJournal.Motion("BMR 建议", $"相对朝向 {turn:+0;-0;0}°，方向 X {wish.X:F2} Z {wish.Z:F2}，{why}。{api.AxisSnapshot(move)}",
                source:"BMR",zone:territory,here:self.Position);
        }
#endif
        if (decision == Disposition.Pass || now < nextLog) return;
        nextLog = now + 15000;
        log.Information(decision == Disposition.Navigation ? "野外移动协调，普通自动移动让出任务或导航控制。" :
            decision == Disposition.MapCorrection ? "野外移动协调，已拦截 BMR 无目标障碍图纠偏，保留原始输入。" :
            "野外移动协调，持续 1.5 秒没有移出半米，暂停无目标自动移动。");
    }

    private void Reset()
    {
        idle.Reset();
        lastDisposition = Disposition.None;
        nextDetail = nextAxes = 0;
    }

    private sealed class Binding
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private readonly FieldInfo movement, hints, source, vector, destination, interact, spin, input, manager, master;
        private readonly FieldInfo[] zones;
        private readonly FieldInfo? following, useMaps, map, bitmap, actual;
        private readonly RebornAiSettings settings;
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
            actual = movement.FieldType.GetField("ActualMove", Instance);
            // Optional metadata. An unknown version cannot opt in to instant filtering.
            settings = new RebornAiSettings(asm);
            following = settings.ConfigType.GetField("FollowTarget", Instance);
            useMaps = settings.ConfigType.GetField("UseObstacleMaps", Instance);
            map = type.GetField("PathfindMapObstacles", Instance);
            bitmap = map?.FieldType.GetField("<Bitmap>k__BackingField", Instance);
            if (manager?.FieldType != ai || master.FieldType != typeof(int) ||
                Direction.FieldType != typeof(Vector3?) || Direction.IsInitOnly ||
                vector.FieldType != typeof(Vector3?) || !input.FieldType.IsValueType ||
                zones.Any(f => !typeof(ICollection).IsAssignableFrom(f.FieldType)))
                throw new NotSupportedException("MovementOverride");
            zero = Activator.CreateInstance(input.FieldType)!;
        }

        internal bool ReadSteering(object executor, out object move, out Vector3 wish, out bool correction, out bool hasInput)
        {
            move = null!;
            wish = default;
            correction = hasInput = false;
            if (!Execute.DeclaringType!.IsInstanceOfType(executor) ||
                movement.GetValue(executor) is not { } m || Direction.GetValue(m) is not Vector3 v ||
                !float.IsFinite(v.LengthSquared()) || v.X == 0 && v.Z == 0 || hints.GetValue(executor) is not { } h ||
                !ordinary.Equals(source.GetValue(h)) || !v.Equals(vector.GetValue(h)) ||
                spin.GetValue(m) != null || manager.GetValue(null) is not { } ai) return false;
            bool self = master.GetValue(ai) is 0;
            bool interaction = interact.GetValue(h) != null;
            bool goal = destination.GetValue(h) != null || zones[3].GetValue(h) is not ICollection { Count: 0 };
            bool mechanic = zones[0].GetValue(h) is not ICollection { Count: 0 } ||
                zones[1].GetValue(h) is not ICollection { Count: 0 } || zones[2].GetValue(h) is not ICollection { Count: 0 };
            if (!self || goal || interaction || mechanic) return false;
            var cfg = settings.Current(ai);
            if (cfg == null) return false;
            if (following?.GetValue(cfg) is true) return false;
            hasInput = !zero.Equals(input.GetValue(m));
            if (following?.GetValue(cfg) is bool follow && useMaps?.GetValue(cfg) is bool enabled)
                correction = IsMapCorrection(bitmap?.GetValue(map!.GetValue(h)) != null,
                    enabled, follow, self, goal, interaction, mechanic);
            move = m;
            wish = v;
            return true;
        }

        internal string AxisSnapshot(object move)
        {
            if (actual?.GetValue(move) is not { } after || input.GetValue(move) is not { } before)
                return "轴读数不可用";
            // Last sampled by MovementOverride, not necessarily this frame.
            return "最近轴快照 " + (zero.Equals(before) ? "原轴零" : "原轴非零") +
                (zero.Equals(after) ? "，结果零" : before.Equals(after) ? "，结果相同" : "，结果非零且不同");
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
