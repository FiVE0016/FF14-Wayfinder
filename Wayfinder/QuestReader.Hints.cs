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
        internal readonly Dictionary<uint, (int Completed, int Total)> ByMarker = [];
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
                    {
                        (goal.IsTodoChecked ? hints.Done : hints.Active).Add(level.LevelId);
                        if (goal.TodoArg1 >= 1 && goal.TodoArg0 >= 0 && goal.TodoArg0 <= goal.TodoArg1)
                            hints.ByMarker[level.LevelId] = (goal.TodoArg0, goal.TodoArg1);
                    }
            }
        }
        return hints;
    }

    // Combat can outlive the last objective refresh when a drop changes the
    // journal without advancing the sequence. Check only the active slot.
    internal bool DropFinished(QuestEntry quest, HuntDrop drop)
    {
        var hints = ReadHints(quest);
        return hints.Done.Contains(drop.Marker) ||
            hints.ByMarker.TryGetValue(drop.Marker, out var count) && count.Completed >= count.Total;
    }

    internal static Site[] Select(Site[] sites, Hints hints, ReadOnlySpan<byte> variables = default)
    {
        if (sites.Length == 0) return [];
        if (sites[0].Drop != null && sites.All(s => s.Drop != null))
        {
            // Each TODO can have several markers. Finishing one counter
            // retires only that slot, even when two totals happen to match.
            HashSet<int> finished = [];
            List<Site> available = [];
            foreach (var site in sites)
            {
                var slot = site.Drop!.Value.Slot;
                var have = 0;
                var total = 0;
                if (hints.ByMarker.TryGetValue(site.LevelId, out var count))
                    (have, total) = count;
                if (variables.Length == 6 && site.HuntTotal != 0)
                {
                    var value = site.UpperCount ? variables[0] >> 4 : variables[0] & 15;
                    if (total == 0 || total == site.HuntTotal && value > have)
                        (have, total) = (value, site.HuntTotal);
                }
                if (hints.Done.Contains(site.LevelId) || total > 0 && have >= total)
                    finished.Add(slot);
                else available.Add(total == 0 ? site : site with { ProgressVerified = true, DropTally = (have, total),
                    Reason = $"已核实讨伐掉落，收集进度 {have}/{total}" });
            }
            var active = available.Any(s => hints.Active.Contains(s.LevelId));
            return available.Where(s => !finished.Contains(s.Drop!.Value.Slot) &&
                (!active || hints.Active.Contains(s.LevelId))).ToArray();
        }
        if (sites is [{ RewardItemId: > 0, EventItemId: > 0 } hunt])
        {
            if (variables.Length != 6 || hunt.CompletionMask == 0 || hunt.HuntTotal == 0)
                return [hunt with { Kind = GoalKind.Special, Confidence = 75, EventItemId = 0,
                    Reason = "正在核实引怪道具和收集进度" }];
            var collected = hunt.UpperCount ? variables[0] >> 4 : variables[0] & 15;
            if (collected >= hunt.HuntTotal) return [];
            // The marker for the item may disappear as soon as it is used.
            if ((variables[5] & hunt.CompletionMask) != 0)
                return [hunt with { Kind = GoalKind.Fight, ProgressVerified = true, BaseId = 0, EventItemId = 0,
                    Reason = $"已触发任务怪，收集进度 {collected}/{hunt.HuntTotal}" }];
        }
        var pending = sites.Where(s => !hints.Done.Contains(s.LevelId)).ToArray();
        var journal = pending.Any(s => hints.Active.Contains(s.LevelId));
        var map = pending.Any(s => hints.Map.Contains(s.LevelId));
        if (pending.Length > 0 && pending.All(s => s.AllRequired))
        {
            var conflict = journal && map && !pending.Any(s => hints.Active.Contains(s.LevelId) && hints.Map.Contains(s.LevelId));
            var useItem = sites.Any(s => s.EventItemId != 0);
            var verified = false;
            var remaining = hints.Counts is [var tally] && tally.Total == sites.Length ? tally.Total - tally.Completed : -1;
            // Completion on the entire group cannot be inferred from the absence of markers.
            // A count plus *both* complete, identical sets is independent corroboration.
            var marked = pending.Where(s => hints.Active.Contains(s.LevelId)).ToArray();
            // A shared circle identifies the group, never its individual members.
            var completeSet = remaining > 0 && marked.Length == remaining &&
                sites.Select(s => s.LevelId).Distinct().Count() == sites.Length &&
                pending.Count(s => hints.Map.Contains(s.LevelId)) == remaining && marked.All(s => hints.Map.Contains(s.LevelId));
            if (variables.Length == 6 && sites.All(s => s.CompletionMask != 0))
            {
                // UI8AH can hold the total while AL, BH, BL, ... each veto
                // an individual action. Never reuse one object's gate for another.
                // GetQuestBitFlag8 indexes the final byte from the high bit down.
                var flags = variables[5];
                var low = variables[0] & 15;
                var completed = sites[0].UpperCount ? variables[0] >> 4 : low;
                if (useItem)
                {
                    conflict |= hints.Counts.Any(t => t.Total != sites.Length || t.Completed != completed);
                    foreach (var site in sites)
                    {
                        conflict |= site.UpperCount != sites[0].UpperCount;
                        var slot = site.ItemGate;
                        if (slot == 0 || (flags & site.CompletionMask) != 0) continue;
                        conflict |= !site.UpperCount || slot > 9 ||
                            (variables[slot / 2] & (slot % 2 == 0 ? 0xF0 : 0x0F)) != 0;
                    }
                }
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
            else if (completeSet && (!useItem || sites.All(s => s.CompletionMask == 0)))
            {
                pending = marked;
                verified = true;
            }
            if (conflict)
                return pending.Select(s => s with { Confidence = 45, Reason = "任务进度或标记不一致，等待刷新" }).ToArray();
            if (useItem && !verified)
                return pending.Select(s => s with { Kind = GoalKind.Special, EventItemId = 0,
                    Confidence = 75, Reason = "等待任务计数和逐个地点的进度一致，再使用道具" }).ToArray();
            if (verified)
                return pending.Select(s => s with { ProgressVerified = true,
                    Reason = $"已核实{(useItem ? "使用道具" : s.Kind == GoalKind.Interact ? "调查" : "对话")}进度 {sites.Length - pending.Length}/{sites.Length}" }).ToArray();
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
        // Multiple ordinary interaction candidates still need an exact local
        // object match. A missing marker alone cannot authorize a remote click.
        if (pending.Length > 1 && !journal && !map && !pending.All(s => s.Alternatives))
            return pending.Select(s => s with { Confidence = Math.Min(s.Confidence, 65), Reason = "多个候选地点，正在核对现场对象" }).ToArray();
        if (pending.Length == 1 && pending[0].Kind == GoalKind.Visit && (journal || map))
            pending[0] = pending[0] with { Confidence = 86, Reason = "任务标记和本阶段空间触发区重合" };
        if (pending.Length == 1 || journal || map)
            for (var i = 0; i < pending.Length; i++)
            {
                var site = pending[i];
                if (site.Kind is GoalKind.Unknown or GoalKind.Special or GoalKind.Fight && site.Confidence is >= 50 and < 75 &&
                    site.Position != default && Valid(site.Position))
                    pending[i] = site with { Confidence = 75, Reason = "阶段地点已确定，到达附近后复核任务要求" };
            }
        return pending;
    }
}
