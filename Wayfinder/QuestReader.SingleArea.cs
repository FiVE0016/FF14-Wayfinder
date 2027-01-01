using System.Numerics;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using Lumina.Text.Payloads;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Search circles are not interactable objects. Require the exact
    // task layer, plain listeners, and a unique script key and placement per actor.
    internal static Site[] WithSearchAreas(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        ExcelSheet<TerritoryType> zones, Func<string, LgbFile?> load,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName, Func<uint, string?> objectName,
        ExcelSheet<EventItem>? items = null)
    {
        if (sequence == 0 || sites.Length is 0 or > 8 ||
            zones.GetRowOrDefault(sites[0].Territory) is not { ContentFinderCondition.RowId: 0, IsPvpZone: false } area)
            return sites;
        Dictionary<uint, int> counts = [];
        foreach (var site in sites)
        {
            if (site is not { Kind: GoalKind.Unknown, BaseId: 0 } || site.Territory != sites[0].Territory ||
                !counts.TryAdd(site.LevelId, 0) || levels.GetRowOrDefault(site.LevelId) is not { Type: 51 } level ||
                level.Object.RowId != 0 || level.Territory.RowId != site.Territory ||
                level.EventId.RowId != 0 && level.EventId.RowId != row.RowId ||
                !Valid(site.Position) || site.Position == default || site.Position != new Vector3(level.X, level.Y, level.Z))
                return sites;
        }
        var index = -1;
        int quantity = 0, locations = 0;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (index != -1 || todo.ToDoQty > 8) return sites;
            quantity = todo.ToDoQty;
            index = i;
            foreach (var l in todo.ToDoLocation)
            {
                if (l.RowId == 0) continue;
                if (!counts.ContainsKey(l.RowId)) return sites;
                counts[l.RowId]++;
                locations++;
            }
            if (locations == 0) return sites;
        }
        if (index < 0 || counts.Values.Contains(0)) return sites;
        // An unnumbered TODO normally describes one named actor. Some item
        // groups repeat the very same circle once per object instead. Its
        // actual total and individual flags still have to agree before use.
        var unnumbered = quantity == 0;
        if (unnumbered && sequence == 255) return sites;
        HashSet<uint> actors = [];
        bool? usesItem = null;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0 || l.ActorDespawnSeq == 255) continue;
            var itemListener = l.QuestUInt8A == 8;
            if (unnumbered && l.ActorDespawnSeq != index) return sites;
            if (usesItem.HasValue && usesItem.Value != itemListener) return sites;
            usesItem = itemListener;
            if (itemListener && (sequence == 255 || l.ActorDespawnSeq != index)) return sites;
            if (l.Listener is < 1000000 or >= 3000000 || l.QuestUInt8A is not (1 or 8) || l.ItemBool ||
                l.AcceptBool || l.BehaviorBool || l.QualifiedBool || l.ConditionType != 0 || l.ConditionValue != 0 ||
                l.Behavior != 0) return sites;
            if (!actors.Add(l.Listener)) return sites;
        }
        var sceneItems = usesItem == true && sites.Length == 1 && actors.Count is >= 2 and <= 8 &&
            locations == actors.Count && actors.All(id => id >= 2000000);
        if (sceneItems)
        {
            if (quantity != 0 && quantity != actors.Count) return sites;
            quantity = actors.Count;
        }
        else if (unnumbered)
        {
            if (usesItem == true || actors.Count != 1 || locations != 1) return sites;
            quantity = 1;
        }
        if (usesItem == true && !sceneItems && actors.Any(id => id >= 2000000)) return sites;
        if (actors.Count is 0 or > 8 || locations != actors.Count && (locations != 1 || quantity != 1) ||
            quantity != 1 && quantity != actors.Count) return sites;
        var final = sequence == 255;
        if (final && (actors.Count != 1 || !actors.Contains(row.TargetEnd.RowId) ||
            row.TargetEnd.RowId is < 1000000 or >= 2000000)) return sites;
        var talk = actors.Any(id => id < 2000000);
        var group = talk && actors.Count > 1;
        if (sites.Length > 1 && (!group || locations != actors.Count)) return sites;
        if (group || sceneItems)
        {
            if (group && actors.Any(id => id >= 2000000)) return sites;
            foreach (var l in row.QuestListenerParams)
                if (l.ActorSpawnSeq == sequence && actors.Contains(l.Listener) && l.ActorDespawnSeq != index &&
                    !(usesItem == true && l.ActorDespawnSeq == 255 && l.QuestUInt8A == 1))
                    return sites;
        }
        var prefix = talk ? "ACTOR" : "EOBJECT";
        HashSet<uint> aliases = [];
        foreach (var p in row.QuestParams)
        {
            if (!actors.Contains(p.ScriptArg)) continue;
            var key = p.ScriptInstruction.ToString();
            if (key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length &&
                key.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0 && !aliases.Add(p.ScriptArg))
                return sites;
        }
        if (aliases.Count != actors.Count) return sites;
        try
        {
            var name = row.Id.ToString();
            var end = name.LastIndexOf('_');
            if (end < 1) return sites;
            var expected = "QST_" + name[..end];
            if (usesItem == true)
            {
                // A spawn listener (slot 255) may accompany each item listener.
                // Use only the active TODO's targets and resolve their real quest-layer positions.
                if (items == null || quantity != actors.Count || locations != actors.Count) return sites;
                var first = actors.First();
                var labelFor = sceneItems ? objectName : npcName;
                var title = labelFor(first);
                if (string.IsNullOrWhiteSpace(title) || actors.Any(id => labelFor(id) != title)) return sites;
                var (tool, reward) = TaskItem(row, index, first, script, actors, title, items);
                if (tool == 0 || reward != 0) return sites;
                return PlaceActors(expected, false, tool);
            }
            var label = $"TEXT_{name}_TODO_{index:00}";
            var sheet = script($"quest/{(ushort)row.RowId / 100:000}/{name}");
            if (sheet.Count is 0 or > 2000) return sites;
            var match = false;
            var alternatives = false;
            Site[]? plan = null;
            foreach (var line in sheet)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.ReadStringColumn(1);
                if (match || value.IsEmpty) return sites;
                // Permit only an item placeholder at the very end of an
                // explicit object action. Never strip an embedded instruction.
                var suffix = false;
                uint collected = 0;
                foreach (var payload in value.AsSpan())
                {
                    if (suffix) return sites;
                    if (payload.Type == ReadOnlySePayloadType.Text) continue;
                    if (talk || payload.Type != ReadOnlySePayloadType.Macro || payload.MacroCode != MacroCode.Sheet) return sites;
                    if (unnumbered && !SheetCell(payload, "EventItem", out collected)) return sites;
                    suffix = true;
                }
                var instruction = value.ToString();
                if (unnumbered)
                {
                    var id = actors.Single();
                    var title = talk ? npcName(id) : objectName(id);
                    if (string.IsNullOrWhiteSpace(title) || !SearchInstruction(instruction, talk, title, suffix)) return sites;
                    if (suffix)
                    {
                        if (items == null || !QuestItemAlias(row, collected, items, out var item) ||
                            item.StackSize != 1 || item.Singular.ToString() != title) return sites;
                    }
                    else if (!talk && !instruction.EndsWith(title, StringComparison.Ordinal)) return sites;
                    match = true;
                    continue;
                }
                if (!suffix && actors.Count > 1)
                {
                    var targets = actors.Select(id => sites[0] with { BaseId = id,
                        Kind = talk ? GoalKind.Talk : GoalKind.Interact }).ToArray();
                    plan = BindInstructions(instruction, targets, quantity,
                        target => talk ? npcName(target.BaseId) : objectName(target.BaseId));
                    if (plan != null)
                    {
                        foreach (var l in row.QuestListenerParams)
                            if (l.ActorSpawnSeq == sequence && actors.Contains(l.Listener) &&
                                l.ActorDespawnSeq != index) return sites;
                        match = true;
                        alternatives = plan[0].Alternatives;
                        continue;
                    }
                }
                var clue = !suffix && ClueSearch(instruction);
                if (final && !clue || locations != actors.Count && !clue) return sites;
                if (clue && !group && quantity == 1 && (!talk || final))
                {
                    // Looking for a clue authorizes inspecting each verified
                    // object, never choosing an answer or spending an item.
                    foreach (var listener in row.QuestListenerParams)
                        if (listener.ActorSpawnSeq == sequence && actors.Contains(listener.Listener) &&
                            listener.ActorDespawnSeq != index) return sites;
                    alternatives = actors.Count > 1;
                }
                else if (group)
                {
                    if (quantity != actors.Count || !(TalkInstruction(instruction, null, true) || InterviewInstruction(instruction)) ||
                        instruction.IndexOfAny(['或', '任', '选', '先', '再', ' ']) >= 0) return sites;
                }
                else if (!SearchInstruction(instruction, talk, talk ? npcName(actors.Single()) : null, suffix)) return sites;
                // If only one of several objects is needed, a search circle may contain decoys.
                if (quantity == 1 && actors.Count > 1 && !alternatives)
                {
                    if (suffix || !instruction.StartsWith("寻找", StringComparison.Ordinal)) return sites;
                    var noun = instruction[Math.Max(2, instruction.LastIndexOf('的') + 1)..];
                    if (noun.Length < 4) return sites;
                    uint chosen = 0;
                    foreach (var id in actors)
                    {
                        var title = objectName(id);
                        if (string.IsNullOrWhiteSpace(title)) return sites;
                        if (!title.TrimEnd('？', '?').EndsWith(noun, StringComparison.Ordinal)) continue;
                        if (chosen != 0) return sites;
                        chosen = id;
                    }
                    if (chosen == 0) return sites;
                    actors = [chosen];
                }
                match = true;
            }
            return match ? PlaceActors(expected, alternatives, 0, plan) : sites;
        }
        catch (Exception) { return sites; }

        Site[] PlaceActors(string expected, bool alternatives, uint tool, Site[]? plan = null)
        {
            var bg = area.Bg.ToString();
            if (bg.LastIndexOf('/') < 0) return sites;
            var path = "bg/" + bg[..(bg.LastIndexOf('/') + 1)];
            Dictionary<uint, Vector3> points = [];
            foreach (var file in new[] { "planevent.lgb", "planner.lgb" })
            {
                if (load(path + file) is not { } layout) continue;
                foreach (var layer in layout.Layers)
                foreach (var obj in layer.InstanceObjects)
                {
                    var id = obj.Object switch
                    {
                        LayerCommon.ENPCInstanceObject e when talk => e.ParentData.ParentData.BaseId,
                        LayerCommon.EventInstanceObject e when !talk => e.ParentData.BaseId,
                        _ => 0u
                    };
                    if (!actors.Contains(id)) continue;
                    if (!SearchLayer(layer.Name, expected)) return sites;
                    var p = obj.Transform.Translation;
                    Vector3 pos = new(p.X, p.Y, p.Z);
                    if (!Valid(pos) || pos == default || !points.TryAdd(id, pos)) return sites;
                }
            }
            if (points.Count != actors.Count || points.Values.Distinct().Count() != actors.Count) return sites;
            // A shared circle can occur twice in a single objective. Keep its
            // multiplicity and never infer actor order from the list of hints.
            List<Site> resolved = [];
            foreach (var (id, point) in points)
            {
                var nearby = sites.OrderBy(s => Vector3.DistanceSquared(point, s.Position)).ToArray();
                var nearest = nearby[0];
                var distance = Vector3.Distance(point, nearest.Position);
                if (distance > 64 || sceneItems && nearest.SearchRadius > 0 &&
                    !InCircle(nearest.Position, nearest.SearchRadius, point) || nearby.Length > 1 &&
                    (Vector3.Distance(point, nearby[1].Position) - distance < 1 || --counts[nearest.LevelId] < 0))
                    return sites;
                var task = plan?.Single(s => s.BaseId == id);
                resolved.Add(nearest with { BaseId = id, Position = point, Confidence = 88,
                    AllRequired = quantity > 1, Alternatives = alternatives,
                    EventItemId = tool, InstructionOrder = task?.InstructionOrder ?? 0,
                    SearchRadius = sceneItems ? 0 : nearest.SearchRadius,
                    Kind = final ? GoalKind.TurnIn : talk && tool == 0 ? GoalKind.Talk : GoalKind.Interact,
                    Reason = tool != 0 ? $"按任务场景中的实际位置使用道具，共 {quantity} 个目标" :
                        task != null ? task.Value.Reason :
                        alternatives ? "依次调查本区域内的线索，任务更新后停止" :
                        group ? $"按任务地点逐一交谈，共 {quantity} 人" : quantity > 1 ? $"同一搜索区内需逐件调查，共 {quantity} 件" : "搜索区域、当前任务原文和场景对象一致" });
            }
            return resolved.ToArray();
        }
    }

    private static bool ClueSearch(string instruction)
    {
        foreach (var prefix in new[] { "再次", "继续", "进一步" })
            if (instruction.StartsWith(prefix, StringComparison.Ordinal))
            {
                instruction = instruction[prefix.Length..];
                break;
            }
        return instruction.StartsWith("寻找", StringComparison.Ordinal) &&
            instruction.EndsWith("线索", StringComparison.Ordinal) &&
            SearchInstruction(instruction, false, null, false);
    }

    internal static bool SearchLayer(string actual, string expected) =>
        actual.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
        actual.StartsWith(expected + "_", StringComparison.OrdinalIgnoreCase);

    internal static bool SearchInstruction(string text, bool talk, string? name, bool suffix)
    {
        if (string.IsNullOrWhiteSpace(text) || text.IndexOfAny(['，', '。', '、', '；', '！', '？', '\n', '\r', ' ']) >= 0)
            return false;
        foreach (var token in new[] { "使用", "装备", "交给", "交付", "上交", "发言", "张望", "情感动作",
            "击败", "讨伐", "打倒", "消灭", "战斗", "击退", "救助", "捕获", "等待", "放弃", "突破", "挑战",
            "过场", "剧情", "动画", "交还", "还给", "提交", "交予", "缴纳", "击杀", "击破", "解开" })
            if (text.Contains(token, StringComparison.Ordinal)) return false;
        // A puzzle can be the subject of a clue search. Solving one is a
        // different action and never licenses an arbitrary inspection.
        if (text.Contains("解谜", StringComparison.Ordinal) &&
            (talk || suffix || !text.StartsWith("寻找", StringComparison.Ordinal) ||
             !text.EndsWith("的线索", StringComparison.Ordinal))) return false;
        if (talk)
        {
            if (suffix || string.IsNullOrWhiteSpace(name)) return false;
            if (MentionsAction(text, name, GoalKind.Talk)) return true;
            if (text.StartsWith("找出", StringComparison.Ordinal))
            {
                if (text[2..] == name) return true;
                // A hiding place can replace the actor's descriptive prefix.
                // Match the entire noun, not a substring of an unrelated name.
                var split = text.LastIndexOf('的');
                return split > 4 && text.Length - split >= 3 &&
                    (text.StartsWith("找出藏身于", StringComparison.Ordinal) ||
                     text.StartsWith("找出躲在", StringComparison.Ordinal) ||
                     text.StartsWith("找出藏在", StringComparison.Ordinal)) &&
                    text[(split + 1)..] == name[(name.LastIndexOf('的') + 1)..];
            }
            if (text.EndsWith(name + "对话", StringComparison.Ordinal) &&
                (text.StartsWith('和') || text.StartsWith('与') || text.StartsWith("再次和", StringComparison.Ordinal))) return true;
            return text.EndsWith("寻找" + name, StringComparison.Ordinal) || text.EndsWith("搜索" + name, StringComparison.Ordinal) ||
                text == "找到" + name || text == "向" + name + "报告" || text == "和" + name + "汇合";
        }
        if (!suffix && MentionsAction(text, name, GoalKind.Interact)) return true;
        foreach (var verb in new[] { "调查", "寻找", "搜寻", "回收", "拾取", "检查", "查看", "获取", "获得", "收集", "取得", "捡起" })
        {
            if (suffix ? text.EndsWith(verb, StringComparison.Ordinal) :
                text.StartsWith(verb, StringComparison.Ordinal) && text.Length > verb.Length) return true;
        }
        return false;
    }
}
