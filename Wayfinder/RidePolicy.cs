namespace Wayfinder;

// One ground fallback per leg. MTR's PathTo owns its own takeoff, landing and dismount.
// This state machine never sends an input itself, or infers rider state from UseAction.
internal enum RideDecision { Wait, Submit, Ready, Stop }

internal readonly record struct RideSample(
    uint Actor, uint Zone, bool Mounted, bool Transition = false, bool Airborne = false,
    bool Busy = false, bool Restricted = false, bool Moving = false, bool Manual = false,
    bool Allowed = true, bool Locked = false);

internal sealed class RidePolicy
{
    // A mount already present at Start is not a summon request. A new
    // mount appearing between Start and handing off to MTR is manual.
    internal static bool MayCarry(uint current, bool stable, bool active, uint initial) =>
        stable && current != 0 && (!active || initial == current);

    internal static bool AwaitRelease(uint previous, uint held, long remaining) =>
        previous != uint.MaxValue && held != 0 && (held & ~previous) == 0 && remaining > 0;

    private bool? requested;
    private bool sent, terminal, reached;
    private long start, settled = -1;
    private uint actor, zone;
    internal bool Pending => requested != null && !terminal && !reached;
    internal bool Submitted => sent;
    internal string Status { get; private set; } = "";

    internal void Reset()
    {
        requested = null;
        actor = zone = 0;
        start = 0;
        settled = -1;
        reached = sent = terminal = false;
        Status = "";
    }

    internal RideDecision Stop(string reason)
    {
        terminal = true;
        Status = reason;
        return RideDecision.Stop;
    }

    private RideDecision Wait(string reason)
    {
        settled = -1;
        Status = reason;
        return RideDecision.Wait;
    }

    internal void Receipt(bool accepted)
    {
        if (!accepted) Stop("骑乘动作未受理，不重复提交。");
        else Status = requested == true ? "已请求随机坐骑，等待角色骑乘。" : "已请求跳下，等待下马确认。";
    }

    internal RideDecision Observe(bool mount, RideSample s, long now)
    {
        if (terminal) return RideDecision.Stop;
        if (s.Actor == 0 || s.Zone == 0) return Stop("角色或区域不可用。");
        if (s.Manual) return Stop("手动输入或已有动作排队，保留玩家操作。");
        if (s.Restricted) return Stop("特殊载具、搭乘或借用坐骑，请手动操作。");
        if (requested.HasValue && (actor != s.Actor || zone != s.Zone)) return Stop("骑乘期间角色或区域变化。");
        if (requested.HasValue && requested != mount)
        {
            if (!reached || mount) return Stop("本段骑乘目标已变化，不再自动请求。");
            Reset(); // Only allow confirmed mount -> dismount within a leg.
        }
        if (!requested.HasValue)
        {
            requested = mount;
            actor = s.Actor;
            zone = s.Zone;
            start = now;
        }
        if (reached && s.Mounted != mount) return Stop("骑乘状态已改变，暂停并保留手动操作。");
        if (!reached && (now < start || now - start >= 10000))
            return Stop("骑乘或着陆未确认，请手动处理。未重复提交。");
        if (s.Transition) return Wait("等待上下坐骑过渡结束。");
        if (s.Airborne) return Wait("尚未确认着陆，保留坐骑。");
        if (s.Busy || s.Moving || s.Locked) return Wait("等待角色停稳或动作结束。");
        if (s.Mounted == mount)
        {
            if (sent && !reached)
            {
                if (settled < 0) settled = now;
                if (now - settled < 350)
                {
                    Status = "等待骑乘状态稳定。";
                    return RideDecision.Wait;
                }
            }
            reached = true;
            Status = mount ? "已确认骑乘。" : "已确认步行状态。";
            return RideDecision.Ready;
        }
        if (sent) return Wait(mount ? "等待游戏确认上马。" : "等待游戏确认下马。");
        if (mount && !s.Allowed) return Stop("本区无法使用坐骑或尚未解锁。");
        if (settled < 0) settled = now;
        if (now - settled < 400)
        {
            Status = mount ? "核对上马条件。" : "核对着陆和下马条件。";
            return RideDecision.Wait;
        }
        sent = true;
        settled = -1;
        return RideDecision.Submit;
    }
}
