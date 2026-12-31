using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LocalToolkit;
using SolverMode = LocalToolkit.RotationSolverLink.Mode;

namespace Wayfinder;

// Coordinate only a verified combat target. Never turn off an existing
// rotation to satisfy a preference, or turn both on while waiting for an IPC.
internal sealed class FieldRotations(IDalamudPluginInterface pi, IPluginLog log)
{
    private readonly FieldRotation wrath = new(pi, log);
    private readonly RotationSolverLink solver = new(pi);
    private WeakReference<Assembly>? owned;
    private long next, retry;
    private bool originalSolver, withdrawn, releasing;
    internal string Status { get; private set; } = "正在核对循环。";
    internal bool Active => wrath.Active || originalSolver || owned != null;
#if JOURNAL
    internal string JournalProvider => wrath.Active ? "WrathCombo" : originalSolver || owned != null ? "RSR" : "无";
#endif

    private bool? WrathEnabled()
    {
        var gate = pi.GetIpcSubscriber<bool>("WrathCombo.GetAutoRotationState");
        if (gate.HasFunction) return gate.InvokeFunc();
        return pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "WrathCombo") ? null : false;
    }

    internal void Engage(long now, int preference)
    {
        if (withdrawn || releasing || now < next) return;
        next = now + 400;
        try
        {
            var state = solver.Read(out var provider);
            var wc = WrathEnabled();
            if (owned is { } mine)
            {
                if (!mine.TryGetTarget(out var current) || provider != current || state != SolverMode.Manual || wc != false)
                    Yield("循环状态已变化，交还控制。");
                return;
            }
            if (originalSolver)
            {
                if (state is not (SolverMode.Manual or SolverMode.Other)) Yield("原有 RSR 已停止，保留当前设置。");
                return;
            }
            if (state is SolverMode.Manual or SolverMode.Other)
            {
                if (wrath.Active) wrath.End(true);
                originalSolver = true;
                Status = wc == true && WrathEnabled() == true
                    ? "检测到两个外部循环同时开启，未额外启动循环。"
                    : "沿用已开启的 Rotation Solver Reborn。";
                return;
            }
            if (wrath.Active)
            {
                wrath.Engage(now);
                Status = wrath.Status;
                if (!wrath.Active) withdrawn = true;
                return;
            }
            if (wc == true)
            {
                wrath.Engage(now);
                Status = wrath.Status;
                return;
            }
            if (state == SolverMode.Unknown || wc == null)
            {
                Status = "无法核对外部循环状态，暂用普攻。";
                return;
            }
            if (preference != 2)
            {
                wrath.Engage(now);
                Status = wrath.Status;
                if (wrath.Active || preference == 1 || wrath.Withdrawn) return;
            }
            if (state == SolverMode.Off && provider != null && WrathEnabled() == false)
            {
                // Capture before invoking so an exception after RSR has already
                // changed mode can still be rolled back.
                owned = new(provider);
                if (!solver.Change(provider, SolverMode.Off, SolverMode.Manual))
                {
                    owned = null;
                    Status = "RSR 模式接口不可用，使用普攻。";
                    return;
                }
                if (solver.Read(out var check) != SolverMode.Manual || check != provider || WrathEnabled() != false)
                {
                    Yield("RSR 未确认仅攻击当前目标，交还控制。");
                    return;
                }
                Status = "已临时开启 RSR 手动选敌循环。";
            }
            else if (preference == 2) Status = "RSR 未就绪，使用普攻。";
        }
        catch (Exception error)
        {
            log.Warning("[WAYFINDER] 外部循环状态不可用。{Error}", error.GetType().Name);
            Yield("循环协调不可用，改用普攻。");
        }
    }

    private void Yield(string message)
    {
        withdrawn = true;
        Status = message;
        End(false);
    }

    internal void RetryRelease(long now)
    {
        wrath.RetryRelease(now);
        if (releasing && now >= retry) ReleaseSolver();
    }

    internal void End(bool reset)
    {
        if (reset) withdrawn = false;
        originalSolver = false;
        wrath.End(reset);
        if (owned != null && (!releasing || Environment.TickCount64 >= retry)) ReleaseSolver();
        next = 0;
    }

    private void ReleaseSolver()
    {
        try
        {
            if (owned != null && owned.TryGetTarget(out var current) && pi.GetPlugin(current) is { IsLoaded: true })
            {
                var mode = solver.Read(out var provider);
                if (mode == SolverMode.Unknown || mode == SolverMode.Manual && provider == current &&
                    (!solver.Change(current, SolverMode.Manual, SolverMode.Off) ||
                     solver.Read(out var check) == SolverMode.Manual && check == current))
                    throw new InvalidOperationException();
            }
            owned = null;
            releasing = false;
        }
        catch (Exception error)
        {
            if (!releasing) log.Warning("[WAYFINDER] 将重试释放 RSR 临时模式。{Error}", error.GetType().Name);
            releasing = true;
            retry = Environment.TickCount64 + 1000;
        }
    }
}
