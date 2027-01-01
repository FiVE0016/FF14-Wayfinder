using System.Numerics;

namespace Wayfinder;

// Local to one dry trip. Require movement away from the previous landing
// and genuine forward progress before interrupting a working ground route.
internal sealed class FlightRecovery
{
    private Vector3? landed;
    private long nextProbe;
    private int retries;
    internal bool Pending { get; private set; }

    internal void Touchdown(Vector3 point, long now)
    {
        landed = Expedition.Valid(point) ? point : null;
        Pending = false;
        nextProbe = now + 1800;
    }

    internal bool Check(Vector3 player, Vector3 goal, long now, Func<Vector3,Vector3,bool> clear)
    {
        if (landed is not { } start || retries >= 2 || !Expedition.Valid(player) ||
            !Expedition.Valid(goal) || !Pending && now < nextProbe) return false;
        float remaining = Vector2.Distance(new(player.X, player.Z), new(goal.X, goal.Z));
        float previous = Vector2.Distance(new(start.X, start.Z), new(goal.X, goal.Z));
        if (remaining < LocalToolkit.NavigationPolicy.LongDistance || previous - remaining < 14 + retries * 12)
            return false;
        nextProbe = now + 1000;
        return clear(player, goal);
    }

    internal void Releasing() => Pending = true;
    internal void Finish(bool resume)
    {
        Pending = false;
        landed = null;
        if (resume) ++retries;
    }
}
