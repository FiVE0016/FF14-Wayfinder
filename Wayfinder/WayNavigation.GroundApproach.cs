using System.Numerics;

namespace Wayfinder;

// A relay only changes the local walk. The task, its original position and
// its arrival/interaction checks remain owned by Expedition or the issuer.
internal sealed class GroundApproach(RecoveryPolicy.Scope key, Objective target, Vector3 origin, long started)
{
    internal readonly record struct Step(GroundApproach Plan, Vector3 Position, string Tactic);
    private readonly List<Step> tried = [];
    internal int Attempts => tried.Count;
    internal const string AroundPlayer = "绕开当前障碍";
    internal const string NearTarget = "目标侧面落脚";
    internal const string SameFloor = "同层接近标记";

    internal bool Matches(RecoveryPolicy.Scope current, Objective goal) =>
        current == key && !goal.Probe && Expedition.Same(target, goal) &&
        Vector3.DistanceSquared(target.Position, goal.Position) <= 9;

    internal bool Recent(long now) => now >= started && now - started < 120_000;

    internal Step? Next(Vector3 player, Func<Vector3, Vector3?> floor, Func<string, int> experience)
    {
        if (tried.Count >= 2 || target.Probe || !Expedition.Valid(target.Position) ||
            target.Position == default || !Expedition.Valid(player) || !Expedition.Valid(origin)) return null;

        // Keep the initial bearing even after a partial walk, so a retry
        // cannot rotate a previous proposal back into the same obstacle.
        var delta = target.Position - origin;
        var horizontal = new Vector3(delta.X, 0, delta.Z);
        var distance = horizontal.Length();
        if (distance < 4) return null;
        // A long relay may already have brought us next to the objective.
        // Do not walk back to a candidate near the original obstruction.
        var furthest = Vector3.Distance(player, target.Position) + 2;
        var ahead = horizontal / distance;
        var side = new Vector3(-ahead.Z, 0, ahead.X);
        var near = target.Position - ahead * 2;
        var local = origin + ahead * 1.5f;
        var area = target is { ObjectId: 0, DataId: 0, Marked: true, Kind: GoalKind.Unknown or GoalKind.Fight };
        var high = Math.Abs(delta.Y) >= 3;
        var choices = new List<(string Name, Vector3 Center, float Width, int Score)>(3);
        if (area && high && Math.Abs(delta.Y) <= 8)
            Add(SameFloor, near with { Y = origin.Y }, 4, 3);
        Add(NearTarget, near, 4, distance < 12 ? 2 : 0);
        if (distance >= 10) Add(AroundPlayer, local, 5, distance >= 18 ? 2 : 0);

        // At most six single-column floor probes on an exhausted route.
        // Reject points on a different deck, inside either arrival radius
        // or close to the attempted relay. Never fabricate a walkable Y.
        foreach (var choice in choices.OrderByDescending(c => c.Score))
        foreach (var sign in new[] { 1, -1 })
        {
            var requested = choice.Center + side * (sign * choice.Width);
            if (tried.Any(old => Vector3.DistanceSquared(old.Position, requested) <= 9) ||
                Vector3.DistanceSquared(requested, target.Position) > furthest * furthest ||
                Vector3.DistanceSquared(player, requested) <= 9 ||
                floor(requested) is not { } point || !Expedition.Valid(point) || point == default ||
                Math.Abs(point.Y - requested.Y) > 1.8f ||
                Vector2.DistanceSquared(new(requested.X, requested.Z), new(point.X, point.Z)) > .04f ||
                Vector3.DistanceSquared(target.Position, point) <= 9 ||
                Vector3.DistanceSquared(target.Position, point) > furthest * furthest ||
                Vector3.DistanceSquared(player, point) <= 9 ||
                tried.Any(old => Vector3.DistanceSquared(old.Position, point) <= 9)) continue;
            var step = new Step(this, point, choice.Name);
            tried.Add(step);
            return step;
        }
        return null;

        void Add(string name, Vector3 center, float width, int priority)
        {
            var score = priority + Math.Clamp(experience(name), -4, 4);
            if (tried.Any(old => old.Tactic == name)) score -= 12;
            choices.Add((name, center, width, score));
        }
    }
}

internal sealed partial class WayNavigation
{
    internal GroundApproach.Step? GroundRelay { get; set; }

    private bool IdleGround(long now) =>
        !disposed && !Running && !Stopping && !ManualMovement && Territory?.Invoke() is > 0 &&
        !Snapshot(now).Yield && sparrow.Ready(sp) && !sparrow.Busy(sp);

    internal Vector3? SearchFloor(Vector3 point)
    {
        if (!Expedition.Valid(point) || point == default) return null;
        try
        {
            if (!IdleGround(Environment.TickCount64) || sparrow.Ground(sp!, point, 2, 8) is not { } floor ||
                !Expedition.Valid(floor) || floor == default || Math.Abs(floor.Y - point.Y) > 8.001f ||
                Vector2.DistanceSquared(new(point.X, point.Z), new(floor.X, floor.Z)) > 4.01f) return null;
            return floor;
        }
        catch (InvalidOperationException) { return null; } // Provider reload in progress.
    }

    internal bool RefineCenter(QuestSearch search, Objective target, Vector3 player, long now)
    {
        if (target.Territory == 0 || Territory?.Invoke() != target.Territory ||
            !IdleGround(now) || GroundLeg || Layer(target.Territory, target.Position, now) is WaterLayer.Open or WaterLayer.Dome)
            return false;
        return search.RefineCenter(target, player, (at, height) => sparrow.Ground(sp!, at, 0, height));
    }

    internal GroundApproach.Step? TryRelay(GroundApproach plan, Vector3 player, long now, Func<string, int> score)
    {
        try
        {
            if (!Exhausted || !IdleGround(now)) return null;
        }
        catch (InvalidOperationException) { return null; }
        return plan.Next(player, point => sparrow.Ground(sp!, point, 0, 1.8f), score);
    }
}
