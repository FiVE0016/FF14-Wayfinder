using FFXIVClientStructs.FFXIV.Client.Game.UI;
using QuestMap = FFXIVClientStructs.FFXIV.Client.Game.UI.Map;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    internal sealed class Hints
    {
        internal readonly HashSet<uint> Map = [];
        internal readonly HashSet<uint> Active = [];
        internal readonly HashSet<uint> Done = [];
        internal readonly List<(int Completed, int Total)> Counts = [];
    }

    // Only bind a native marker to a Level row already belonging to this quest
    // step. Transition arrows may point to a zone exit, not the objective.
    private static Hints ReadHints(QuestEntry quest)
    {
        Hints hints = new();
        var map = QuestMap.Instance();
        if (map != null)
        {
            foreach (ref var group in map->QuestMarkers)
            {
                if ((group.ObjectiveId != quest.Id && group.ObjectiveId != (ushort)quest.Id) ||
                    !group.ShouldRender) continue;
                ref var entries = ref group.MarkerData;
                if (entries.First == null || entries.Last < entries.First || entries.Last > entries.End ||
                    entries.Count is <= 0 or > 64) continue;
                for (var i = 0; i < entries.Count; i++)
                {
                    ref var marker = ref entries[i];
                    if (marker.LevelId != 0) hints.Map.Add(marker.LevelId);
                }
            }
        }

        var ui = UIState.Instance();
        if (ui == null) return hints;
        ref var list = ref ui->QuestTodoList.Todo.TrackedQuests;
        if (list.First == null || list.Last < list.First || list.Last > list.End ||
            list.Count is <= 0 or > 64) return hints;
        for (var i = 0; i < list.Count; i++)
        {
            ref var item = ref list[i];
            if (item.QuestId != (ushort)quest.Id || item.Sequence != quest.Sequence ||
                item.ObjectivesCount < 1 || item.ObjectivesCount > item.Objectives.Length) continue;
            foreach (ref var goal in item.Objectives[..item.ObjectivesCount])
            {
                if (goal.Sequence != quest.Sequence) continue;
                if (goal.TodoArg1 is >= 2 and <= 8 && goal.TodoArg0 >= 0 && goal.TodoArg0 <= goal.TodoArg1)
                    hints.Counts.Add((goal.TodoArg0, goal.TodoArg1));
                foreach (ref var level in goal.LevelEntries)
                    if (level.LevelId != 0)
                        (goal.IsTodoChecked ? hints.Done : hints.Active).Add(level.LevelId);
            }
        }
        return hints;
    }

    internal static Site[] Select(Site[] sites, Hints hints, ReadOnlySpan<byte> variables = default)
    {
        if (sites.Length == 0) return [];
        var pending = sites.Where(s => !hints.Done.Contains(s.LevelId)).ToArray();
        var journal = pending.Any(s => hints.Active.Contains(s.LevelId));
        var map = pending.Any(s => hints.Map.Contains(s.LevelId));
        if (pending.Length > 0 && pending.All(s => s.AllRequired))
        {
            var conflict = journal && map && !pending.Any(s => hints.Active.Contains(s.LevelId) && hints.Map.Contains(s.LevelId));
            var verified = false;
            var remaining = hints.Counts is [var tally] && tally.Total == sites.Length ? tally.Total - tally.Completed : -1;
            // Completion on the entire group cannot be inferred from the absence of markers.
            // A count plus *both* complete, identical sets is independent corroboration.
            var marked = pending.Where(s => hints.Active.Contains(s.LevelId)).ToArray();
            var completeSet = remaining > 0 && marked.Length == remaining &&
                pending.Count(s => hints.Map.Contains(s.LevelId)) == remaining && marked.All(s => hints.Map.Contains(s.LevelId));
            if (variables.Length == 6 && sites.All(s => s.CompletionMask != 0))
            {
                // Native GetQuestUI8AL reads the low nibble of the first variable.
                // GetQuestBitFlag8 indexes the final byte from the high bit down.
                var flags = variables[5];
                var completed = variables[0] & 15;
                if (completed == sites.Count(s => (flags & s.CompletionMask) != 0))
                {
                    pending = pending.Where(s => (flags & s.CompletionMask) == 0).ToArray();
                    conflict |= pending.Length != sites.Length - completed ||
                        remaining >= 0 && remaining != pending.Length ||
                        completeSet && marked.Any(s => (flags & s.CompletionMask) != 0);
                    verified = true;
                }
                else conflict = true;
            }
            else if (completeSet)
            {
                pending = marked;
                verified = true;
            }
            if (conflict)
                return pending.Select(s => s with { Confidence = 45, Reason = "任务进度或标记不一致，等待刷新" }).ToArray();
            if (verified)
                return pending.Select(s => s with { ProgressVerified = true,
                    Reason = $"已核实对话进度 {sites.Length - pending.Length}/{sites.Length}" }).ToArray();
            return pending;
        }
        if (journal) pending = pending.Where(s => hints.Active.Contains(s.LevelId)).ToArray();
        if (map)
        {
            var linked = pending.Where(s => hints.Map.Contains(s.LevelId)).ToArray();
            if (linked.Length == 0)
                return pending.Select(s => s with { Confidence = 45, Reason = "任务栏和地图标记不一致，等待刷新" }).ToArray();
            pending = linked;
        }
        // A single ambiguous ToDo may advertise several alternatives. Let the
        // player decide unless a live objective or map entry narrows it down.
        if (pending.Length > 1 && !journal && !map)
            return pending.Select(s => s with { Confidence = Math.Min(s.Confidence, 65), Reason = "多个候选地点，等待任务栏或地图确认" }).ToArray();
        if (pending.Length == 1 && pending[0].Kind == GoalKind.Visit && (journal || map))
            pending[0] = pending[0] with { Confidence = 86, Reason = "任务标记和本阶段空间触发区重合" };
        return pending;
    }
}
