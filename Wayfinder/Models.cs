using System.Numerics;

namespace Wayfinder;

internal sealed record QuestEntry(uint Id, string Name, byte Sequence);
internal sealed record Objective(uint DataId, ulong ObjectId, string Name, ushort Territory, Vector3 Position,
    GoalKind Kind, int Confidence, string Evidence, bool Marked = false, bool AllRequired = false,
    bool ProgressVerified = false);

internal enum GoalKind { Unknown, Talk, Interact, TurnIn, Fight, Visit, Special }
internal enum TravelState { Waiting, Moving, Arrived, Blocked }
internal enum DialogState { Waiting, Progress, Finished, NeedsUser }

