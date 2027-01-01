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
            if (index != -1 || todo.ToDoQty is 0 or > 8) return sites;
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
        HashSet<uint> actors = [];
        bool? usesItem = null;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0 || l.ActorDespawnSeq == 255) continue;
            var itemListener = l.QuestUInt8A == 8;
            if (usesItem.HasValue && usesItem.Value != itemListener) return sites;
            usesItem = itemListener;
            if (itemListener && (sequence == 255 || l.ActorDespawnSeq != index || l.Listener >= 2000000)) return sites;
            if (l.Listener is < 1000000 or >= 3000000 || l.QuestUInt8A is not (1 or 8) || l.ItemBool ||
                l.AcceptBool || l.BehaviorBool || l.QualifiedBool || l.ConditionType != 0 || l.ConditionValue != 0 ||
                l.Behavior != 0) return sites;
            if (!actors.Add(l.Listener)) return sites;
        }
        if (actors.Count is 0 or > 8 || locations != actors.Count && (locations != 1 || quantity != 1) ||
            quantity != 1 && quantity != actors.Count) return sites;
        var final = sequence == 255;
        if (final && (actors.Count != 1 || !actors.Contains(row.TargetEnd.RowId) ||
            row.TargetEnd.RowId is < 1000000 or >= 2000000)) return sites;
        var talk = actors.Any(id => id < 2000000);
        var group = talk && actors.Count > 1;
        if (sites.Length > 1 && (!group || locations != actors.Count)) return sites;
        if (group)
        {
            if (quantity != actors.Count || actors.Any(id => id >= 2000000)) return sites;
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
                var title = npcName(first);
                if (string.IsNullOrWhiteSpace(title) || actors.Any(id => npcName(id) != title)) return sites;
                var (tool, reward) = TaskItem(row, index, first, script, actors, title, items);
                if (tool == 0 || reward != 0) return sites;
                return PlaceActors(expected, false, tool);
            }
            var label = $"TEXT_{name}_TODO_{index:00}";
            var sheet = script($"quest/{(ushort)row.RowId / 100:000}/{name}");
            if (sheet.Count is 0 or > 2000) return sites;
            var match = false;
            var alternatives = false;
            foreach (var line in sheet)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.ReadStringColumn(1);
                if (match || value.IsEmpty) return sites;
                // Permit only an item placeholder at the very end of an
                // explicit object action. Never strip an embedded instruction.
                var suffix = false;
                foreach (var payload in value.AsSpan())
                {
                    if (suffix) return sites;
                    if (payload.Type == ReadOnlySePayloadType.Text) continue;
                    if (talk || payload.Type != ReadOnlySePayloadType.Macro || payload.MacroCode != MacroCode.Sheet) return sites;
                    suffix = true;
                }
                var instruction = value.ToString();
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
                    if (!(TalkInstruction(instruction, null, true) || InterviewInstruction(instruction)) ||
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
            return match ? PlaceActors(expected, alternatives, 0) : sites;
        }
        catch (Exception) { return sites; }

        Site[] PlaceActors(string expected, bool alternatives, uint tool)
        {
            var bg = area.Bg.ToString();
            if (bg.LastIndexOf('/') < 0) return sites;
            var layout = load("bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planevent.lgb");
            if (layout == null) return sites;
            Dictionary<uint, Vector3> points = [];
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
                if (!Valid(pos) || pos == default) return sites;
                if (!points.TryAdd(id, pos)) return sites;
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
                if (distance > 64 || nearby.Length > 1 &&
                    (Vector3.Distance(point, nearby[1].Position) - distance < 1 || --counts[nearest.LevelId] < 0))
                    return sites;
                resolved.Add(nearest with { BaseId = id, Position = point, Confidence = 88,
                    AllRequired = quantity > 1, Alternatives = alternatives,
                    EventItemId = tool,
                    Kind = final ? GoalKind.TurnIn : talk && tool == 0 ? GoalKind.Talk : GoalKind.Interact,
                    Reason = tool != 0 ? $"按任务场景中的实际位置使用道具，共 {quantity} 个目标" :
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
            if (text.EndsWith(name + "对话", StringComparison.Ordinal) &&
                (text.StartsWith('和') || text.StartsWith('与') || text.StartsWith("再次和", StringComparison.Ordinal))) return true;
            return text.EndsWith("寻找" + name, StringComparison.Ordinal) || text.EndsWith("搜索" + name, StringComparison.Ordinal) ||
                text == "找到" + name || text == "向" + name + "报告" || text == "和" + name + "汇合";
        }
        foreach (var verb in new[] { "调查", "寻找", "搜寻", "回收", "拾取", "检查", "查看", "获取", "获得", "收集", "取得", "捡起" })
        {
            if (suffix ? text.EndsWith(verb, StringComparison.Ordinal) :
                text.StartsWith(verb, StringComparison.Ordinal) && text.Length > verb.Length) return true;
        }
        return false;
    }
}
