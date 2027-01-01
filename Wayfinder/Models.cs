using System.Numerics;

namespace Wayfinder;

internal sealed record QuestEntry(uint Id, string Name, byte Sequence);
internal sealed record Objective(uint DataId, ulong ObjectId, string Name, ushort Territory, Vector3 Position,
    GoalKind Kind, int Confidence, string Evidence, bool Marked = false, bool AllRequired = false,
    bool ProgressVerified = false, ushort GateTo = 0, string? GatePrompt = null,
    uint EventItemId = 0, bool Alternatives = false, bool RoamingHunt = false, uint RewardItemId = 0)
{
    internal static bool UsesNpc(uint dataId, uint item) =>
        item is >= 2000000 and < 3000000 && dataId is >= 1000000 and < 2000000;
}

// Free event-area connections. Use the client's own Level rows for the
// coordinates. These links describe geography, independent of quest IDs.
internal readonly record struct AreaGate(ushort From, ushort To, uint Level, uint Actor, string Title)
{
    internal static AreaGate? Next(ushort here, Objective[] sites, bool enabled)
    {
        if (!enabled || sites.Length == 0) return null;
        var there = sites[0].Territory;
        if (there == here || sites.Any(s => s.Territory != there || s.Confidence < 70 ||
            sites.Length > 1 && !s.AllRequired)) return null;
        return (here, there) switch
        {
            (814, 895 or 896) => new(814, 895, 8143257, 2010832, "进入机械遗迹坑道"),
            (895, 814) => new(895, 814, 0, 2010829, "离开机械遗迹坑道"),
            (895, 896) => new(895, 896, 8143275, 2010830, "进入复制工厂废墟"),
            (896, 895 or 814) => new(896, 895, 8144723, 2010831, "离开复制工厂废墟"),
            _ => null
        };
    }

    // There is no continuous walking surface from the salvage floor back
    // to the entrance. This free warp is distinct from the raid access point.
    internal static AreaGate ReturnToFirst => new(896, 896, 0, 2010879, "移动到第一区");

    internal bool Matches(uint id) => id == Actor;

    internal static bool Confirm(Objective goal, string prompt)
    {
        if (goal.GateTo == 0 || goal.ObjectId is 0 or 0xE0000000 or ulong.MaxValue) return false;
        if (goal.Kind == GoalKind.Talk)
            return goal.Territory != goal.GateTo && goal.DataId is >= 1000000 and < 2000000 &&
                goal.Confidence >= 80 && goal.GatePrompt is { Length: > 0 } && prompt == goal.GatePrompt;
        if (goal.Kind != GoalKind.Interact) return false;
        if (goal is { Territory: 896, GateTo: 896, DataId: 2010879 })
            return goal.Name == ReturnToFirst.Title && prompt == "要前往第一区吗？";
        var gate = Next(goal.Territory, [goal with { Territory = goal.GateTo }], true);
        if (gate is not { } link || !link.Matches(goal.DataId) || link.Title != goal.Name) return false;
        // The CN Warp questions (131348..131351) are exact. A second actor
        // at the same entrance belongs to another quest and is not a gate.
        return prompt == $"要{link.Title}吗？";
    }
}

// Exploration version of the factory only. Adjacent floors have separate
// ground meshes. Only the short, surveyed one-way connectors use a straight
// approach. Never infer a crossing from an arbitrary incomplete ground path.
internal readonly record struct FactoryLink(int Index, Vector3 Start, Vector3 End)
{
    internal static bool AtFirstArea(Vector3 p) =>
        Vector3.DistanceSquared(p, new(-493.9364f, 484.0027f, 246.5726f)) < 100;

    internal static bool SalvageFloor(Vector3 p) =>
        p is { X: >= -735 and <= -525, Y: >= 320 and < 365, Z: >= -405 and < -225 };

    internal static FactoryLink? Next(ushort zone, Vector3 p, Objective target)
    {
        if (zone != 896 || target.Territory != zone || !SalvageFloor(target.Position) ||
            !float.IsFinite(p.LengthSquared()) || p.X is < -610 or > -444) return null;
        if (p.Y is >= 480 and < 490 && p.Z is >= 214 and < 290)
            return new(1, new(-500, 484.25f, 221), new(-500, 484.25f, 215));
        if (p.Y is >= 420 and <= 469 && p.Z is >= 16 and < 235)
            return new(2, new(-500, 424.25f, 25), new(-500, 424.25f, 17));
        if (p.Y is >= 380 and <= 405 && p.Z is >= -146 and < 32)
            return new(3, new(-558.0682f, 383.3f, -139), new(-558.0682f, 383.3f, -142.05f));
        return null;
    }

    internal bool AtStart(Vector3 p) => Math.Abs(p.X - Start.X) < (Index == 3 ? .8f : 1.8f) &&
        Math.Abs(p.Y - Start.Y) < 1.6f && p.Z <= Start.Z + 1.6f && p.Z > End.Z - .3f;
    internal bool Landed(Vector3 p) => Index switch
    {
        1 => p is { X: > -506 and < -494, Y: > 462 and < 466, Z: > 195 and < 219 },
        2 => p is { X: > -506 and < -494, Y: > 399 and < 403, Z: > -4 and < 22 },
        3 => p is { X: > -582 and < -540, Y: > 349 and < 356, Z: > -260 and < -233 },
        _ => false
    };
    internal bool Departed(Vector3 p) => p.Y < Start.Y - 2 || p.Z < End.Z - 1;
}

internal enum GoalKind { Unknown, Talk, Interact, TurnIn, Fight, Visit, Special }
internal enum TravelState { Waiting, Moving, Arrived, Blocked }
internal enum DialogState { Waiting, Progress, Finished, NeedsUser, NoResponse }

