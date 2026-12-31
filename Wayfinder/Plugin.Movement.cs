using System.Numerics;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly LocalToolkit.FieldMovementGuard movement;
    private Objective? settling;
    private Vector3 lastPosition;
    private long settleStart, stillSince;

    private bool WaitForStillness(long now, Objective goal)
    {
        // The game's moving flag also stays on while running against collision.
        // Sample real displacement after navigation has relinquished the controls.
        if (objects.LocalPlayer is not { } self)
        {
            run.NotSent();
            Recheck(now, "等待角色恢复后重新核对交互位置。");
            return true;
        }
        var position = self.Position;
        if (settling == null || !Expedition.Same(settling, goal))
        {
            settling = goal;
            lastPosition = position;
            settleStart = stillSince = now;
            return true;
        }
        if (nav.ManualMovement || Vector3.DistanceSquared(lastPosition, position) > 0.0025f)
        {
            stillSince = now;
            lastPosition = position;
        }
        if (now - stillSince >= 100)
        {
            settling = null;
            return false;
        }
        if (now - settleStart >= 1500)
        {
            settling = null;
            run.NotSent();
            Recheck(now, "角色尚未站稳，重新核对目标与可交互位置。");
        }
        return true;
    }
}
