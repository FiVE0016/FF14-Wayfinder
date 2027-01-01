using System.Numerics;
using System.Text.Json;

namespace Wayfinder;

internal enum AttemptResult { Proposed, Sent, Unavailable, NoReply, Rejected, Confirmed }

// Only fixed strategy names and aggregate scores survive a restart. A score
// can break a tie between valid actions, never supply an actor or authorize one.
internal sealed class TacticMemory
{
    private const int Capacity = 96;
    private readonly Dictionary<string, int> scores = new(StringComparer.Ordinal);
    private string? file;
    private long saveAt;
    private static string Key(string situation, string tactic) => situation + "/" + tactic;
    internal int Score(string situation, string tactic) => scores.GetValueOrDefault(Key(situation, tactic));

    internal void Observe(string situation, string tactic, AttemptResult result, long now)
    {
        var change = result switch { AttemptResult.Confirmed => 1, AttemptResult.Rejected => -1, _ => 0 };
        if (change == 0) return;
        var key = Key(situation, tactic);
        if (key.Length > 64 || !scores.ContainsKey(key) && scores.Count >= Capacity) return;
        int old = scores.GetValueOrDefault(key);
        int value = Math.Clamp(old + change, -5, 5);
        if (old == value) return;
        if (value == 0) scores.Remove(key);
        else scores[key] = value;
        if (saveAt == 0) saveAt = now + 15_000;
    }

    internal void Load(string directory)
    {
        try
        {
            file = Path.Combine(directory, "tactics-v1.json");
            if (!File.Exists(file) || new FileInfo(file).Length > 32_768) return;
            var values = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(file));
            if (values == null || values.Count > Capacity) return;
            foreach (var (key, score) in values)
                if (key.Length <= 64 && key.Contains('/') && score is >= -5 and <= 5) scores[key] = score;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    internal bool Flush(long now)
    {
        if (file == null || saveAt == 0 || now < saveAt) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(scores));
            File.Move(file + ".tmp", file, true);
            saveAt = 0;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            saveAt = now == long.MaxValue ? 0 : now + 120_000;
            return false;
        }
    }
}

// A search is scoped to a stable journal revision and territory. Only retain
// marker and position values here, never a live instance or game object.
internal sealed class QuestSearch
{
    internal readonly record struct Scope(uint Quest, byte Stage, ulong Stamp, ushort Area);
    internal readonly record struct Point(uint Marker, Vector3 Position, string Method, bool Center);
    internal const string Situation = "区域查找", Layout = "任务布置", Center = "标记中心",
        Edge = "分区搜索", Surface = "同层搜索", CenterFloor = "中心地面复核";
    private readonly List<Point> tried = [];
    private readonly List<Point> recent = [];
    private int sweep;
    private readonly Dictionary<(uint Marker,uint Actor), (int Failures,long Retry)> unavailable = [];
    internal Point? Focus { get; private set; }
    private long arrived, lastSeen, renew;
    internal static bool Encounter(Objective goal) => goal is
        { Kind: GoalKind.Fight, Marked: true, Confidence: >= 80, Search: { Length: > 0 },
          DataId: 0, ObjectId: 0, RoamingHunt: false, Drop: null, EventItemId: 0, RewardItemId: 0,
          SearchRadius: > 0 and <= 240, Marker: > 0 } && Expedition.Valid(goal.Position);
    internal static bool Circle(Objective goal) => goal is
        { DataId: 0, ObjectId: 0, Marked: true, Marker: > 0,
          Confidence: >= 70 and < 80, Probe: false, Discovered: false,
          EventItemId: 0, RewardItemId: 0, Drop: null, GateTo: 0, Emote: null, SearchRadius: > 0 and <= 240 } &&
        (goal.Kind == GoalKind.Unknown || goal.Kind == GoalKind.Fight && goal.Search is { Length: > 0 }) &&
        Expedition.Valid(goal.Position) && goal.Position != default;

    internal static Objective[] InOrder(Objective[] goals)
    {
        if (goals.Length < 2 || !goals.Any(g => g.InstructionOrder > 0)) return goals;
        var first = goals.Where(g => g.InstructionOrder > 0).Min(g => g.InstructionOrder);
        return goals.Where(g => g.InstructionOrder == first).ToArray();
    }

    internal void Missed(Objective g, long now)
    {
        if (!g.Discovered) return;
        var key = (g.Marker, g.DataId);
        var n = Math.Min(3, unavailable.GetValueOrDefault(key).Failures + 1);
        unavailable[key] = (n, now + (n == 1 ? 4000 : n == 2 ? 15_000 : 45_000));
    }

    internal bool Available(Objective g, long now) =>
        !unavailable.TryGetValue((g.Marker,g.DataId), out var state) || now >= state.Retry;

    internal void Blocked(Objective g, long now)
    {
        // A ground-route failure is evidence about the approach, not the quest.
        unavailable[(g.Marker,g.DataId)] = (3, now + 45_000);
        if (Focus is { } current && current.Marker == g.Marker &&
            Vector3.DistanceSquared(current.Position, g.Position) <= 36) Retire();
    }

    internal void ResetWait() => arrived = lastSeen = 0;

    internal bool Dwell(long now)
    {
        if (Focus == null) return false;
        if (arrived == 0 || now - lastSeen > 1200 || now < lastSeen) arrived = now;
        lastSeen = now;
        return now - arrived >= 2000;
    }

    internal void Retire()
    {
        if (Focus is { } point && tried.Count < 16) tried.Add(point);
        Focus = null;
        arrived = 0;
    }

    private bool Fresh(uint marker, Vector3 p) =>
        !tried.Any(t => t.Marker == marker && Vector3.DistanceSquared(t.Position, p) < 25) &&
        !recent.Any(t => t.Marker == marker && Vector3.DistanceSquared(t.Position, p) < 25);

    internal static bool Applies(Point point, Objective[] circles) => circles.Any(c =>
        c.Marker == point.Marker && Circle(c) && QuestReader.InCircle(c.Position, c.SearchRadius, point.Position) &&
        (point.Method != Layout || c.Search?.Any(t => t.Placement == point.Position) == true));

    // A type 51 center can be embedded beneath terrain. Confirm the same dry
    // surface under the player and the center, and reject a competing lower
    // floor. Replace only the observation point, never the marker or an actor.
    internal bool RefineCenter(Objective area, Vector3 player, Func<Vector3,float,Vector3?> ground)
    {
        if (Focus is not { Center: true } old || old.Marker != area.Marker || old.Position != area.Position ||
            !Circle(area) || area.Kind != GoalKind.Unknown || area.RoamingHunt || area.EncounterEnemy != 0 ||
            !Expedition.Valid(player)) return false;
        var delta = player - area.Position;
        if (delta.Y is <= 8 or > 24 || delta.X * delta.X + delta.Z * delta.Z > 25 ||
            !QuestReader.InCircle(area.Position, area.SearchRadius, player) ||
            ground(area.Position, 8) != null || ground(player, 4) is not { } feet ||
            !Expedition.Valid(feet) || player.Y - feet.Y is < -.2f or > 4 ||
            Vector2.DistanceSquared(new(player.X, player.Z), new(feet.X, feet.Z)) > .01f) return false;
        var column = area.Position with { Y = feet.Y };
        if (ground(column, 2) is not { } floor || Vector3.DistanceSquared(column, floor) > 4 ||
            Vector2.DistanceSquared(new(column.X, column.Z), new(floor.X, floor.Z)) > .01f ||
            floor.Y - area.Position.Y <= 8 || !QuestReader.InCircle(area.Position, area.SearchRadius, floor) ||
            area.Search?.Any(t => t.Placement is { } p && Math.Abs(p.Y - floor.Y) > 4 ||
                t.Enemy != 0 && Math.Abs(t.Spawn.Y - floor.Y) > 4) == true) return false;
        Focus = new(area.Marker, floor, CenterFloor, false);
        ResetWait();
        return true;
    }

    // A nearby dry surface may be above the data marker. This changes only
    // the observation point. A real actor, trigger or item never uses this path.
    internal bool ProjectCenter(Objective area, Vector3 player, Func<Vector3, Vector3?> probe)
    {
        if (Focus is not { Center: true } focus || focus.Marker != area.Marker ||
            focus.Position != area.Position || area.Kind != GoalKind.Unknown || !Circle(area) ||
            area.EncounterEnemy != 0 || area.RoamingHunt || !Expedition.Valid(player) ||
            Vector3.DistanceSquared(player, area.Position) > 32 * 32 ||
            probe(area.Position) is not { } floor || !Expedition.Valid(floor) ||
            floor.Y - area.Position.Y is <= 1.25f or > 8 ||
            Vector2.DistanceSquared(new(floor.X, floor.Z), new(area.Position.X, area.Position.Z)) > .01f ||
            !QuestReader.InCircle(area.Position, area.SearchRadius, floor) ||
            area.Search?.Any(t => t.Placement is { } p && Math.Abs(p.Y - floor.Y) > 4 ||
                t.Enemy != 0 && Math.Abs(t.Spawn.Y - floor.Y) > 4) == true) return false;
        Focus = new(area.Marker, floor, CenterFloor, false);
        ResetWait();
        return true;
    }

    internal Objective? Next(Objective[] circles, Vector3 player, long now,
        Func<Vector3,Vector3?> ground, Func<string,int> experience)
    {
        if (Focus is { } old && !Applies(old, circles)) { Focus = null; arrived = renew = 0; }
        if (Focus == null)
        {
            if (renew > now) return null;
            if (renew != 0)
            {
                // One completed sweep is still useful evidence. Move on to
                // another ring first. If nothing is reachable, age it out on
                // the following review so a changed scene remains discoverable.
                recent.Clear();
                recent.AddRange(tried);
                tried.Clear();
                sweep = (sweep + 1) % 3;
                renew = 0;
            }
            if (tried.Count < 16) Focus = Pick(circles, player, now, ground, experience);
            if (Focus == null) { renew = now + 60_000; return null; }
        }
        var point = Focus.Value;
        var basis = circles.First(c => c.Marker == point.Marker);
        if (basis.Kind == GoalKind.Fight) basis = basis with { Kind = GoalKind.Unknown };
        return point.Center ? basis : basis with
        {
            Position = point.Position, Probe = true, SearchRadius = 0, Search = null,
            Evidence = $"前往{point.Method}位置核对现场，抵达不计任务进度"
        };
    }

    private Point? Pick(Objective[] circles, Vector3 player, long now,
        Func<Vector3,Vector3?> ground, Func<string,int> experience)
    {
        // First inspect actual placements, then visit all other active markers
        // before spending time on additional viewpoints in the same circle.
        var areas = circles.Where(Circle).OrderBy(g => Vector3.DistanceSquared(g.Position, player)).ToArray();
        foreach (var area in areas)
            if (area.Search != null)
                foreach (var t in area.Search.OrderBy(t => Vector3.DistanceSquared(t.Placement ?? area.Position, player)))
                    if (t.Placement is { } p && Fresh(area.Marker,p) &&
                        (!unavailable.TryGetValue((area.Marker, t.Actor), out var blocked) || blocked.Retry <= now) &&
                        QuestReader.InCircle(area.Position, area.SearchRadius, p))
                        return new(area.Marker, p, Layout, false);
        foreach (var area in areas)
            if (Fresh(area.Marker,area.Position) && !tried.Any(t => t.Marker == area.Marker && t.Method == CenterFloor) &&
                !recent.Any(t => t.Marker == area.Marker && t.Method == CenterFloor))
                return new(area.Marker, area.Position, Center, true);

        var sameFirst = experience(Surface) > experience(Edge);
        int queries = 0;
        foreach (var area in areas.OrderBy(g => tried.Count(t => t.Marker == g.Marker)))
        {
            if (area.SearchRadius < 10) continue;
            float span = sweep switch
            {
                1 => Math.Min(area.SearchRadius * .38f, 42f),
                2 => Math.Min(area.SearchRadius * .82f, 98f),
                _ => Math.Min(area.SearchRadius * .67f, 75f)
            };
            for (int i = 0; i < 8; ++i)
            {
                var angle = (i % 4 + (i >= 4 ? .5f : 0) + sweep * .625f) * MathF.PI / 2;
                var offset = new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * span;
                var p = area.Position + offset;
                if (!Fresh(area.Marker, p)) continue;
                for (int layer = 0; layer < 2; ++layer)
                {
                    bool same = layer == 0 ? sameFirst : !sameFirst;
                    if (same && Math.Abs(player.Y - p.Y) < 3) continue;
                    if (++queries > 12) return null;
                    var seed = same ? new Vector3(p.X, player.Y, p.Z) : p;
                    if (ground(seed) is not { } floor || !Fresh(area.Marker, floor) ||
                        !QuestReader.InCircle(area.Position, area.SearchRadius, floor)) continue;
                    return new(area.Marker, floor, same ? Surface : Edge, false);
                }
            }
        }
        return null;
    }
}
