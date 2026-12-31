using System.Reflection;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace LocalToolkit;

// The public RSR IPC provides the on/off bit, not the current targeting mode
// or a lease. Read its live mode before a write, never edit a saved setting.
internal sealed class RotationSolverLink(IDalamudPluginInterface pi)
{
    internal enum Mode { Absent, Unknown, Off, Manual, Other }
    private const string Prefix = "RotationSolverReborn.";
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly ICallGateSubscriber<bool> active = pi.GetIpcSubscriber<bool>(Prefix + "AutorotationActive");
    private readonly ICallGateSubscriber<byte> position = pi.GetIpcSubscriber<byte>(Prefix + "GetDesiredPositional");
    private WeakReference<Assembly>? cached;
    private long nextScan;

    private Assembly? Provider()
    {
        if (cached != null && cached.TryGetTarget(out var found) && Loaded(found)) return found;
        var now = Environment.TickCount64;
        if (now < nextScan) return null;
        nextScan = now + 1000;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name is "RotationSolver" or "RotationSolverReborn" && Loaded(a))
            {
                cached = new(a);
                return a;
            }
        return null;
    }

    private bool Loaded(Assembly a) => pi.GetPlugin(a) is
        { IsLoaded: true, InternalName: "RotationSolver" or "RotationSolverReborn" };

    internal bool Active
    {
        get
        {
            try { return active.HasFunction && active.InvokeFunc(); }
            catch (Exception) { return false; }
        }
    }

    private static object? Value(Type type, string name) => type.GetProperty(name, Static)?.GetValue(null);
    internal Mode Read(out Assembly? provider)
    {
        provider = null;
        try
        {
            if (!active.HasFunction)
                return pi.InstalledPlugins.Any(x => x.IsLoaded && x.InternalName is "RotationSolver" or "RotationSolverReborn")
                    ? Mode.Unknown : Mode.Absent;
            var running = active.InvokeFunc();
            provider = Provider();
            var center = provider?.GetType("RotationSolver.Engine.State.DataCenter") ??
                         provider?.GetType("RotationSolver.Basic.DataCenter");
            if (center == null || Value(center, "State") is not bool enabled ||
                Value(center, "IsManual") is not bool manual) return running ? Mode.Other : Mode.Unknown;
            if (!enabled && !manual && !running) return Mode.Off;
            if (!enabled || !manual || Value(center, "IsHenched") is true ||
                Value(center, "IsAutoDuty") is true || Value(center, "IsTargetOnly") is true ||
                Value(center, "IsPvPStateEnabled") is true) return Mode.Other;
            return Mode.Manual;
        }
        catch (Exception) { return Mode.Unknown; }
    }

    // Supply the provider's actual enum to the IPC channel. Its numeric values
    // changed when TargetOnly was added, so a hard-coded integer is unsafe.
    internal bool Change(Assembly expected, Mode from, Mode to)
    {
        if (from is not (Mode.Off or Mode.Manual) || to is not (Mode.Off or Mode.Manual) || from == to ||
            Read(out var provider) != from || provider != expected) return false;
        var type = expected.GetType("RotationSolver.Integrations.IPC.IPCProvider") ??
                   expected.GetType("RotationSolver.IPC.IPCProvider");
        var change = type?.GetMethod("ChangeOperatingMode", BindingFlags.Public | BindingFlags.Instance);
        if (change?.GetParameters() is not [{ ParameterType: { IsEnum: true, Name: "StateCommandType" } command }] ||
            !Enum.TryParse(command, to.ToString(), out var value)) return false;
        return typeof(RotationSolverLink).GetMethod(nameof(Send), BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(command).Invoke(this, [value]) is true;
    }

    private bool Send<T>(T value) where T : struct, Enum
    {
        var gate = pi.GetIpcSubscriber<T, object>(Prefix + "ChangeOperatingMode");
        if (!gate.HasAction) return false;
        gate.InvokeAction(value);
        return true;
    }

    // GetDesiredPositional does not identify its owner. Require the matching
    // next action and target from the same live provider before steering.
    internal uint NextGcd(ulong target, out byte side)
    {
        side = 0;
        try
        {
            if (target == 0 || !Active || Provider()?.GetType("RotationSolver.Updaters.ActionUpdater") is not { } updater ||
                Value(updater, "NextGCDAction") is not { } action) return 0;
            var result = action.GetType().GetProperty("Target")?.GetValue(action);
            if (result == null ||
                (result.GetType().GetProperty("Target")?.GetValue(result) ??
                 result.GetType().GetField("Target")?.GetValue(result)) is not IBattleChara enemy ||
                enemy.GameObjectId != target || action.GetType().GetProperty("AdjustedID")?.GetValue(action) is not uint id)
                return 0;
            if (position.HasFunction) side = position.InvokeFunc();
            return ReferenceEquals(Value(updater, "NextGCDAction"), action) ? id : 0;
        }
        catch (Exception) { return 0; }
    }
}
