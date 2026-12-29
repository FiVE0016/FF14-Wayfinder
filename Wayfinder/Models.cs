using System.Numerics;

namespace Wayfinder;

internal sealed record QuestEntry(uint Id, string Name, byte Sequence);
internal sealed record Objective(uint DataId, ulong ObjectId, string Name, ushort Territory, Vector3 Position,
    GoalKind Kind, int Confidence, string Evidence, bool Marked = false, bool AllRequired = false,
    bool ProgressVerified = false, ushort GateTo = 0);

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

    internal bool Matches(uint id) => id == Actor;

    internal static bool Confirm(Objective goal, string prompt)
    {
        if (goal.GateTo == 0 || goal.Kind != GoalKind.Interact || goal.ObjectId == 0) return false;
        var gate = Next(goal.Territory, [goal with { Territory = goal.GateTo }], true);
        if (gate is not { } link || !link.Matches(goal.DataId) || link.Title != goal.Name) return false;
        // The CN Warp questions (131348..131351) are exact. A second actor
        // at the same entrance belongs to another quest and is not a gate.
        return prompt == $"要{link.Title}吗？";
    }
}

internal enum GoalKind { Unknown, Talk, Interact, TurnIn, Fight, Visit, Special }
internal enum TravelState { Waiting, Moving, Arrived, Blocked }
internal enum DialogState { Waiting, Progress, Finished, NeedsUser }

