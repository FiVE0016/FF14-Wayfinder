using System.Numerics;

namespace Wayfinder;

// Retain rejected ground columns across local travel/replanning, not across different actors or steps.
internal sealed class NpcLanding(RecoveryPolicy.Scope scope, Objective goal)
{
    internal const float Tolerance = .55f;
    private const float Hover = 1.55f;
    private const float Layer = 1.25f;
    private const int Directions = 12;
    private const int Limit = 5;
    private readonly List<Vector3> rejected = [];
    private int next;
    private float initialAngle;

    internal Objective Actor => goal;
    internal Vector3? Floor { get; private set; }
    internal Vector3 Aim => Floor is { } floor ? floor + Vector3.UnitY * Hover : default;
    internal int Failures { get; private set; }
    internal bool Exhausted => Floor == null && (Failures >= Limit || next >= Directions * 3);

    internal static bool Scenery(Objective target) =>
        target is { Kind: GoalKind.Interact, DataId: >= 2000000 and < 3000000, GateTo: 0,
            Confidence: >= 80 and <= 100 } &&
        (target.Discovered || target.EventItemId is >= 2000000 and < 3000000 &&
            (!target.AllRequired || target.ProgressVerified));

    internal static bool Applies(Objective target) =>
        target.Territory != 0 && !target.Probe && !target.RoamingHunt &&
        target.Position != default && Expedition.Valid(target.Position) && (Scenery(target) ||
        target.DataId is >= 1000000 and < 2000000 && (target.Kind is GoalKind.Talk or GoalKind.TurnIn ||
        target.Kind == GoalKind.Interact && Objective.UsesNpc(target.DataId, target.EventItemId) ||
        target.Emote?.Aim == EmoteAim.Npc));

    internal bool Matches(RecoveryPolicy.Scope current, Objective target) =>
        current == scope && goal.ObjectId == target.ObjectId && Expedition.Same(goal, target) && goal.Marker == target.Marker &&
        Vector3.DistanceSquared(target.Position, goal.Position) <= 1;

    private static float Horizontal2(Vector3 a, Vector3 b) =>
        (a.X-b.X)*(a.X-b.X) + (a.Z-b.Z)*(a.Z-b.Z);

    private bool Supported(Vector3 requested, Vector3? hit) =>
        hit is { } ground && Expedition.Valid(ground) &&
        MathF.Abs(ground.Y - goal.Position.Y) <= Layer &&
        Horizontal2(requested, ground) <= .0025f;

    internal bool Select(Vector3 player, Func<Vector3, Vector3, Vector3?> probe)
    {
        if (Floor.HasValue) return true;
        if (!Applies(goal) || !Expedition.Valid(player)) return false;
        if (next == 0)
        {
            // When approaching from below, cross the lip instead of dropping back down its near side.
            var d = player - goal.Position;
            initialAngle = MathF.Atan2(d.Z, d.X) + (d.Y < -Layer ? MathF.PI : 0);
        }
        ReadOnlySpan<float> rings = [1.65f, 2.30f, .95f];
        ReadOnlySpan<int> turns = [0, 6, 3, 9, 1, 7, 4, 10, 2, 8, 5, 11];
        for (int budget = 4; budget > 0 && !Exhausted;)
        {
            var index = next++;
            var ring = index / Directions;
            float angle = initialAngle + (turns[index % Directions] + ring * .5f) * (MathF.Tau / Directions);
            var p = goal.Position + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * rings[ring];
            if (rejected.Exists(old => Horizontal2(old, p) < 1.30f * 1.30f) ||
                player.Y < goal.Position.Y - 2 && Horizontal2(player, p) < 1) continue;
            budget--;
            var hit = probe(p, goal.Position);
            if (!Supported(p, hit)) continue;
            Floor = hit;
            return true;
        }
        return false;
    }

    internal bool Aligned(Vector3 player, Func<Vector3, Vector3, Vector3?> probe)
    {
        if (Floor is not { } floor || !Expedition.Valid(player) ||
            Horizontal2(player, floor) > .8f * .8f || player.Y - floor.Y is < -.15f or > 2.6f)
            return false;
        var here = player with { Y = goal.Position.Y };
        var hit = probe(here, goal.Position);
        return Supported(here, hit) && Math.Abs(hit!.Value.Y - floor.Y) <= .65f;
    }

    internal bool Reached(Vector3 player, bool canInteract) =>
        canInteract && Floor is { } floor && Expedition.Valid(player) &&
        Math.Abs(player.Y - floor.Y) <= 1 && Math.Abs(player.Y - goal.Position.Y) <= 1.65f &&
        Vector3.DistanceSquared(player, goal.Position) <= 3.5f * 3.5f;

    internal void Reject(Vector3? actual)
    {
        if (Floor is not { } planned) return;
        rejected.Add(planned);
        if (actual is { } p && Expedition.Valid(p)) rejected.Add(p);
        Floor = null;
        Failures++;
    }
}
