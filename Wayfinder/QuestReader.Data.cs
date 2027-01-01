using System.Numerics;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

// Resolve only the current step. Listener rows may also belong to scenery, enemies,
// cutscenes or item hand-ins. Their presence on the quest as a whole proves nothing.
internal sealed unsafe partial class QuestReader
{
    internal readonly record struct Site(uint LevelId, uint BaseId, ushort Territory,
        Vector3 Position, GoalKind Kind, int Confidence, string Reason, bool AllRequired = false,
        byte CompletionMask = 0, bool ProgressVerified = false, uint EventItemId = 0, bool Alternatives = false,
        bool RoamingHunt = false, bool UpperCount = false, byte ItemGate = 0,
        uint RewardItemId = 0, byte HuntTotal = 0, HuntDrop? Drop = null, float SearchRadius = 0,
        (int Have, int Need) DropTally = default, EmoteOrder? Emote = null, byte InstructionOrder = 0,
        SearchTarget[]? Search = null);

    internal static bool IsDutyArea(ExcelSheet<TerritoryType> areas, uint territory) =>
        territory != 0 && areas.GetRowOrDefault(territory) is { } area &&
        (area.ContentFinderCondition.RowId != 0 || area.IsPvpZone);

    internal static bool OnlyDutyTargets(ExcelSheet<TerritoryType> areas, Objective[] goals) =>
        goals.Length > 0 && goals.All(goal => IsDutyArea(areas, goal.Territory));

    // Batch runs can reach a mandatory instance before the route planner has a
    // usable coordinate. Inspect the current objective in the game tables first.
    internal static bool RequiresDuty(Quest row, byte sequence, ExcelSheet<Level> levels,
        ExcelSheet<TerritoryType> areas, Func<string, ExcelSheet<RawRow>> script)
    {
        if (sequence == 0) return false;
        int current = -1, previousDuty = -1;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence && todo.ToDoCompleteSeq != sequence - 1) continue;
            if (todo.ToDoCompleteSeq == 0) continue;
            if (todo.ToDoCompleteSeq == sequence) current = i;
            var duty = false;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0) continue;
                if (levels.GetRowOrDefault(link.RowId) is not { } level || !IsDutyArea(areas, level.Territory.RowId))
                {
                    // Alternative open-world locations may still be accessible.
                    duty = false;
                    break;
                }
                duty = true;
            }
            if (!duty) continue;
            if (todo.ToDoCompleteSeq == sequence) return true;
            previousDuty = i;
        }

        // Some duty entrances and roulettes have only an outdoor marker or no
        // location at all. Neither a quest-wide instance key nor a generic event
        // listener is sufficient evidence by itself (e.g. field fights or FATEs).
        if (current < 0 || sequence == 255) return false;
        var trigger = false;
        foreach (var listener in row.QuestListenerParams)
            if (listener.ActorSpawnSeq == sequence && listener.Listener is 5010000 or 5020000)
                trigger = true;
        if (!trigger) return false;
        var instance = false;
        foreach (var p in row.QuestParams)
            if (p.ScriptArg != 0 && p.ScriptInstruction.ToString().StartsWith("INSTANCEDUNGEON", StringComparison.Ordinal))
                instance = true;
        if (!instance) return false;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{current:00}";
            var previous = previousDuty < 0 ? null : $"TEXT_{row.Id}_TODO_{previousDuty:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return false;
            string? text = null, prior = null;
            foreach (var line in lines)
            {
                var key = line.ReadStringColumn(0).ToString();
                if (key.Equals(label, StringComparison.OrdinalIgnoreCase)) text = line.ReadStringColumn(1).ToString();
                if (key.Equals(previous, StringComparison.OrdinalIgnoreCase)) prior = line.ReadStringColumn(1).ToString();
            }
            return !string.IsNullOrWhiteSpace(text) && (text == prior ||
                text.StartsWith("突破", StringComparison.Ordinal) || text.StartsWith("完成随机任务", StringComparison.Ordinal));
        }
        catch (Exception) { return false; } // The optional quest script can be unavailable.
    }

    // A tracked objective is scoped to this quest and sequence. Map groups
    // have no sequence, so a map-only entry also needs an exact event link.
    internal static Site[] Recover(QuestEntry quest, Quest? row, Hints hints, ExcelSheet<Level> levels)
    {
        if (quest.Sequence == 0 || row.HasValue && row.Value.RowId != quest.Id) return [];
        List<Site> sites = [];
        foreach (var id in hints.Active.Union(hints.Map))
        {
            if (id == 0 || hints.Done.Contains(id) || levels.GetRowOrDefault(id) is not { } level ||
                level.Territory.RowId is 0 or > ushort.MaxValue || level.Type is not (8 or 45 or 49 or 51)) continue;
            var point = new Vector3(level.X, level.Y, level.Z);
            if (!Valid(point) || point == default) continue;
            var actor = level.Object.RowId;
            var (kind, score, reason) = row is { } valid
                ? Classify(valid, quest.Sequence, level.Type, actor)
                : (GoalKind.Unknown, 55, "当前任务栏地点，尚未确认交互");
            if (!hints.Active.Contains(id) && (hints.Active.Count != 0 ||
                level.EventId.RowId != quest.Id && kind is not (GoalKind.Talk or GoalKind.TurnIn or GoalKind.Interact))) continue;
            if (row is { } existing && level.Type is 49 or 51 &&
                Trigger(existing, quest.Sequence, levels, level, point) is { } trigger)
            {
                point = trigger;
                actor = 0;
                (kind, score, reason) = (GoalKind.Visit, 86, "当前任务标记与本阶段触发区一致");
            }
            sites.Add(new(id, actor, (ushort)level.Territory.RowId, point, kind, score, reason));
        }
        return sites.ToArray();
    }

    internal static Site[] Resolve(Quest row, byte sequence, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>>? script = null, Func<uint, string?>? npcName = null)
    {
        if (sequence == 0) return [];
        List<Site> sites = [];
        int tasks = 0, index = -1, locations = 0, required = 0;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            tasks++;
            index = i;
            required = todo.ToDoQty;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0) continue;
                locations++;
                if (levels.GetRowOrDefault(link.RowId) is not { } level ||
                    level.Territory.RowId is 0 or > ushort.MaxValue) continue;
                var point = new Vector3(level.X, level.Y, level.Z);
                if (!Valid(point) || sites.Exists(x => x.LevelId == level.RowId)) continue;
                var id = level.Object.RowId;
                var (kind, confidence, reason) = Classify(row, sequence, level.Type, id);
                if (kind == GoalKind.Unknown && level.Type is 49 or 51 &&
                    Trigger(row, sequence, levels, level, point) is { } zone)
                {
                    point = zone;
                    id = 0;
                    (kind, confidence, reason) = (GoalKind.Visit, 65, "位置触发区，等待当前任务标记确认");
                }
                sites.Add(new(level.RowId, id, (ushort)level.Territory.RowId, point, kind, confidence, reason,
                    SearchRadius: kind is GoalKind.Unknown or GoalKind.Fight && level.Type == 51 && id == 0 &&
                        (level.EventId.RowId == 0 || level.EventId.RowId == row.RowId) &&
                        level.Radius is > 0 and <= 240 ? level.Radius : 0));
            }
        }
        // ToDo text uses the slot in TodoParams, not the stage number. Only
        // consult the local script for a complete, unambiguous set of targets.
        if (tasks == 1 && locations > 0 && sites.Count == locations && script != null)
        {
            if (required is >= 1 and <= 8 && locations >= required &&
                CompanionTalk(row, sequence, index, required, sites, levels, script) is { } talks)
                return talks;
            if (locations == required) ConfirmDialogue(row, sequence, index, sites, script, npcName);
        }
        return sites.ToArray();
    }

    private static void ConfirmDialogue(Quest row, byte sequence, int index, List<Site> sites,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?>? npcName)
    {
        var group = sites.Count > 1;
        var first = sites[0];
        if (group)
        {
            if (sequence == byte.MaxValue || sites.Any(s => s.Kind != GoalKind.Talk)) return;
        }
        else if (first.Kind != GoalKind.Special || sequence == byte.MaxValue && row.TargetEnd.RowId != first.BaseId)
            return;
        HashSet<uint> actors = [];
        foreach (var s in sites)
        {
            if (s.Territory != first.Territory || s.BaseId is < 1000000 or >= 2000000 ||
                s.Position == Vector3.Zero || !actors.Add(s.BaseId)) return;
            int matched = 0;
            foreach (var listener in row.QuestListenerParams)
            {
                if (listener.ActorSpawnSeq != sequence || listener.Listener != s.BaseId ||
                    listener.ActorDespawnSeq == byte.MaxValue) continue;
                // Behavior is also populated on many ordinary dialogues. Its
                // numeric value alone never identifies the requested action.
                matched++;
                if (listener.QuestUInt8A != 1 || listener.ItemBool || listener.BehaviorBool ||
                    listener.AcceptBool || listener.ConditionType != 0 || listener.ConditionValue != 0 ||
                    (group ? listener.Behavior != 0 : listener.Behavior == 0)) return;
            }
            if (matched != 1) return;
        }

        try
        {
            var label = $"TEXT_{row.Id}_TODO_{index:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return;
            string? text = null;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.ReadStringColumn(1);
                // ToString drops macros, including item names. Never infer a
                // conversation by stripping part of the actual instruction.
                if (text != null || value.IsEmpty) return;
                foreach (var token in value.AsSpan())
                    if (token.Type != ReadOnlySePayloadType.Text) return;
                text = value.ToString();
            }
            if (!TalkInstruction(text, group ? null : npcName?.Invoke(first.BaseId), group)) return;
        }
        catch (Exception)
        {
            // Optional sheet data may be missing. Keep the original classification.
            return;
        }

        if (group)
        {
            for (var i = 0; i < sites.Count; i++)
                sites[i] = sites[i] with { AllRequired = true, Reason = $"任务要求逐一对话，共 {sites.Count} 人" };
        }
        else sites[0] = first with { Kind = sequence == byte.MaxValue ? GoalKind.TurnIn : GoalKind.Talk,
            Confidence = 88, Reason = "本阶段任务原文、对话角色和地点一致" };
    }

    internal static bool TalkInstruction(string? text, string? npc, bool group)
    {
        if (text is not { Length: > 0 and <= 128 }) return false;
        text = text.Trim().TrimEnd('。');
        if (text.StartsWith("再次", StringComparison.Ordinal)) text = text[2..];
        if (!group && MentionsAction(text, npc, GoalKind.Talk)) return true;
        if (text.Length <= 3 || text[0] is not ('和' or '与' or '同') ||
            text[^2..] is not ("对话" or "交谈" or "谈话")) return false;
        var subject = text[1..^2];
        if (subject.IndexOfAny(['，', '。', '、', '；', '！', '？', '\n', '\r']) >= 0) return false;
        if (subject.Contains('或') || subject.Contains("然后", StringComparison.Ordinal) ||
            subject.Contains("随后", StringComparison.Ordinal) || subject.Contains("后再", StringComparison.Ordinal) ||
            subject.Contains("任选", StringComparison.Ordinal)) return false;
        return group || !string.IsNullOrWhiteSpace(npc) &&
            (subject == npc || subject.EndsWith("的" + npc, StringComparison.Ordinal));
    }

    // A search circle may be several floors away from its actual item. Bind
    // only unique scene objects matched to the current areas. Alternatives are
    // a search order, not a requirement to interact with every object.
    internal static Site[] WithEventObjects(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<ushort, string?> background, Func<string, Lumina.Data.Files.LgbFile?> load,
        Func<string, ExcelSheet<RawRow>>? script = null)
    {
        if (sequence is 0 or 255 || sites.Length is < 2 or > 8 ||
            sites.Any(s => s.Kind != GoalKind.Unknown || s.BaseId != 0 || s.Territory != sites[0].Territory ||
                levels.GetRowOrDefault(s.LevelId)?.Type != 51)) return sites;
        var slot = -1;
        var alternatives = false;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || todo.ToDoQty != 1 && todo.ToDoQty != sites.Length ||
                !todo.ToDoLocation.Where(l => l.RowId != 0).Select(l => l.RowId).SequenceEqual(sites.Select(s => s.LevelId)))
                return sites;
            slot = i;
            alternatives = todo.ToDoQty == 1;
        }
        if (slot < 0 || alternatives && (script == null || !SearchForEventItem(row, slot, script))) return sites;
        HashSet<uint> ids = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0) continue;
            if (alternatives && (l.ActorDespawnSeq != slot || l.QualifiedBool)) return sites;
            if (l.Listener is < 2000000 or >= 3000000) continue;
            if (l.ActorDespawnSeq == 255 || l.QuestUInt8A != 1 || l.ItemBool || l.BehaviorBool ||
                l.AcceptBool || l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0 ||
                !ids.Add(l.Listener)) return sites;
        }
        if (ids.Count != sites.Length) return sites;
        HashSet<uint> scripted = [];
        foreach (var p in row.QuestParams)
            if (p.ScriptInstruction.ToString().StartsWith("EOBJECT", StringComparison.Ordinal)) scripted.Add(p.ScriptArg);
        if (!ids.IsSubsetOf(scripted)) return sites;
        try
        {
            var bg = background(sites[0].Territory);
            if (bg == null || bg.LastIndexOf('/') < 0) return sites;
            var layout = load("bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planevent.lgb");
            if (layout == null) return sites;
            var name = row.Id.ToString();
            var split = name.LastIndexOf('_');
            if (alternatives && split < 1) return sites;
            Dictionary<uint, Vector3> points = [];
            foreach (var layer in layout.Layers)
            foreach (var obj in layer.InstanceObjects)
            {
                if (obj.Object is not Lumina.Data.Parsing.Layer.LayerCommon.EventInstanceObject e ||
                    !ids.Contains(e.ParentData.BaseId)) continue;
                if (alternatives && !SearchLayer(layer.Name, "QST_" + name[..split])) return sites;
                var p = obj.Transform.Translation;
                Vector3 pos = new(p.X, p.Y, p.Z);
                if (!Valid(pos) || pos == default || !points.TryAdd(e.ParentData.BaseId, pos)) return sites;
            }
            if (points.Count != sites.Length) return sites;
            var result = new Site[sites.Length];
            HashSet<uint> assigned = [];
            for (var i = 0; i < sites.Length; i++)
            {
                var site = sites[i];
                var nearest = points.OrderBy(kv => Vector3.DistanceSquared(kv.Value, site.Position)).ToArray();
                var (id, position) = nearest[0];
                var distance = Vector3.DistanceSquared(position, site.Position);
                if (distance > 64 * 64 || distance >= Vector3.DistanceSquared(nearest[1].Value, site.Position) ||
                    !assigned.Add(id)) return sites;
                result[i] = site with { BaseId = id, Position = position, Kind = GoalKind.Interact,
                    Confidence = 90, AllRequired = !alternatives, Alternatives = alternatives,
                    Reason = alternatives ? "逐处寻找任务道具，找到一件即可" : "任务区域、场景布置与本阶段调查对象一致" };
            }
            return result;
        }
        catch (Exception) { return sites; }
    }

    // A trigger must name the quest and overlap the current objective.
    private static Vector3? Trigger(Quest row, byte seq, ExcelSheet<Level> levels, Level todo, Vector3 center)
    {
        Vector3? matched = null;
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != seq || listener.Listener != 5000000 ||
                listener.QuestUInt8A != 10 || listener.ConditionType != 3 || listener.ActorDespawnSeq == 255 ||
                listener.ConditionValue == 0 || levels.GetRowOrDefault(listener.ConditionValue) is not { } area ||
                area.Type != 49 || area.EventId.RowId != row.RowId || area.Object.RowId != listener.Listener ||
                area.Territory.RowId != todo.Territory.RowId || area.Radius is not (>= 1 and <= 50)) continue;
            var pos = new Vector3(area.X, area.Y, area.Z);
            if (!Valid(pos) || pos == Vector3.Zero || Vector3.Distance(pos, center) > Math.Min(8, area.Radius)) continue;
            if (matched.HasValue && matched.Value != pos) return null;
            matched = pos;
        }
        return matched;
    }

    internal static bool Valid(Vector3 v) => float.IsFinite(v.LengthSquared()) &&
        Math.Abs(v.X) < 10000 && Math.Abs(v.Y) < 10000 && Math.Abs(v.Z) < 10000;

    private static (GoalKind Kind, int Score, string Reason) Classify(Quest row, byte seq, byte type, uint id)
    {
        var npc = type == 8 && id is >= 1000000 and < 2000000;
        var sceneObject = type == 45 && id is >= 2000000 and < 3000000;
        bool combat = false, handIn = false, simple = false, conditional = false;
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != seq || listener.Listener == 0) continue;
            if (listener.QuestUInt8A == 5 && listener.ConditionType is 1 or 3) combat = true;
            if ((!npc && !sceneObject) || listener.Listener != id || listener.ActorDespawnSeq == 255) continue;
            if (listener.ItemBool) handIn = true;
            if (listener.ConditionType != 0 || listener.Behavior != 0 || listener.QuestUInt8A != 1 ||
                listener.BehaviorBool || listener.AcceptBool) conditional = true;
            else simple = true;
        }

        if (handIn) return (GoalKind.Special, 65, "可能需要交付物品，请手动确认");
        if (conditional) return (GoalKind.Special, 60, "附带特殊条件或行为，等待手动确认");
        if (npc || sceneObject)
        {
            if (!simple)
                return (GoalKind.Unknown, 55, "有阶段地点，未核实同一阶段的交互对象");
            if (npc && seq == byte.MaxValue && row.TargetEnd.RowId == id)
                return (GoalKind.TurnIn, 92, "交付阶段、目标和监听对象一致");
            if (seq == byte.MaxValue && row.TargetEnd.RowId != 0 && row.TargetEnd.RowId != id)
                return (GoalKind.Special, 65, "交付阶段含其他目标，需确认先后顺序");
            return npc ? (GoalKind.Talk, 90, "当前步骤与对话对象一致")
                       : (GoalKind.Interact, 90, "当前步骤与场景调查物一致");
        }
        if (combat) return (GoalKind.Fight, 60, "区域关联战斗条件，正在核对讨伐目标");
        return (GoalKind.Unknown, 50, "只有区域线索，不能确定具体操作");
    }
}
