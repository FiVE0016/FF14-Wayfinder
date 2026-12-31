using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // ToString() alone would turn the actionable instruction into "在使用".
    // Match the typed EObj and EventItem references in their original order.
    private static uint TaskItem(Quest row, int slot, uint target, Func<string, ExcelSheet<RawRow>> script,
        HashSet<uint>? targets = null, string? name = null, ExcelSheet<EventItem>? items = null)
    {
        var label = $"TEXT_{row.Id}_TODO_{slot:00}";
        uint item = 0;
        try
        {
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return 0;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                if (item != 0) return 0;
                var text = line.ReadStringColumn(1);
                // Earlier CN quests sometimes contain one literal rather than two sheet macros.
                // No partial names, additional instructions, or default item from the inventory.
                if (text.PayloadCount == 1 && !string.IsNullOrWhiteSpace(name) && items != null)
                {
                    foreach (var token in text.AsSpan())
                    {
                        if (token.Type != ReadOnlySePayloadType.Text) return 0;
                        foreach (var p in row.QuestParams)
                        {
                            if (!ItemKey(p.ScriptInstruction.ToString()) || p.ScriptArg is < 2000000 or >= 3000000 ||
                                items.GetRowOrDefault(p.ScriptArg) is not { } key ||
                                key.Quest.RowId != row.RowId || key.Singular.IsEmpty) continue;
                            var body = token.ToString();
                            if (body != $"在{name}使用{key.Singular}" && body != $"对{name}使用{key.Singular}") continue;
                            if (item != 0) return 0;
                            item = p.ScriptArg;
                        }
                    }
                    if (item == 0) return 0;
                    continue;
                }
                var index = 0;
                foreach (var p in text.AsSpan())
                {
                    if (item != 0) return 0;
                    if (p.Type == ReadOnlySePayloadType.Text)
                    {
                        var part = p.ToString();
                        var valid = (target, index) switch
                        {
                            (0, 0) => part == "寻找",
                            (_, 0) => part is "在" or "对",
                            (_, 2) => part == "使用",
                            _ => false
                        };
                        if (!valid) return 0;
                    }
                    else
                    {
                        if (p.Type != ReadOnlySePayloadType.Macro || p.MacroCode != MacroCode.Sheet ||
                            p.ExpressionCount != 3 || !p.TryGetExpression(out var a, out var b, out var c) ||
                            !a.TryGetString(out var sheet) || !ReadSheetId(b, out var id) ||
                            !c.TryGetUInt(out var column) || column != 0) return 0;
                        if (index == 1 && target != 0)
                        {
                            if (sheet.ToString() != "EObj" || id != target && targets?.Contains(id) != true) return 0;
                        }
                        else
                        {
                            if (index != (target == 0 ? 1 : 3) || sheet.ToString() != "EventItem" ||
                                id is < 2000000 or >= 3000000) return 0;
                            item = id;
                        }
                    }
                    index++;
                }
                if (item == 0) return 0;
            }
        }
        catch (Exception) { return 0; }
        if (item == 0) return 0;
        return row.QuestParams.Count(p => p.ScriptArg == item && ItemKey(p.ScriptInstruction.ToString())) == 1 ? item : 0;
    }

    private static bool ItemKey(string name) => name.StartsWith("ITEM", StringComparison.Ordinal) &&
        name.Length > 4 && name.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool SearchForEventItem(Quest row, int slot, Func<string, ExcelSheet<RawRow>> script) =>
        TaskItem(row, slot, 0, script) != 0;

    internal static Site[] WithEventItem(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, ExcelSheet<EventItem> items, Func<uint, string?>? objectName = null)
    {
        if (sequence is 0 or 255 || sites.Length is 0 or > 8) return sites;
        var group = sites.Length > 1;
        HashSet<uint> targets = [];
        string? name = null;
        foreach (var s in sites)
        {
            if (s.Kind != GoalKind.Special || s.BaseId is < 2000000 or >= 3000000 ||
                s.Territory == 0 || s.Territory != sites[0].Territory || !targets.Add(s.BaseId) ||
                s.Position == default || !Valid(s.Position) || s.EventItemId != 0 ||
                levels.GetRowOrDefault(s.LevelId) is not { Type: 45 } level ||
                level.Object.RowId != s.BaseId || level.Territory.RowId != s.Territory ||
                level.EventId.RowId != 0 && level.EventId.RowId != row.RowId ||
                s.Position != new System.Numerics.Vector3(level.X, level.Y, level.Z)) return sites;
            var label = objectName?.Invoke(s.BaseId);
            if (group && (string.IsNullOrWhiteSpace(label) || name != null && name != label)) return sites;
            name = label;
        }
        var slot = -1;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || todo.ToDoQty != sites.Length ||
                !todo.ToDoLocation.Where(l => l.RowId != 0).Select(l => l.RowId).SequenceEqual(sites.Select(s => s.LevelId)))
                return sites;
            slot = i;
        }
        if (slot < 0) return sites;
        HashSet<uint> matched = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq == 255) continue;
            if (!targets.Contains(l.Listener))
            {
                if (l.ActorDespawnSeq == slot && l.QuestUInt8A == 8) return sites;
                continue;
            }
            if (!matched.Add(l.Listener) || l.ActorDespawnSeq != slot || l.QuestUInt8A != 8 ||
                l.ItemBool || l.BehaviorBool || l.AcceptBool || l.QualifiedBool ||
                l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0) return sites;
        }
        if (!matched.SetEquals(targets)) return sites;
        if (group)
        {
            HashSet<string> keys = new(StringComparer.Ordinal);
            HashSet<uint> actors = [];
            foreach (var p in row.QuestParams)
            {
                var keyName = p.ScriptInstruction.ToString();
                if (!keyName.StartsWith("EOBJECT", StringComparison.Ordinal)) continue;
                if (!keys.Add(keyName) || !actors.Add(p.ScriptArg)) return sites;
            }
            if (!targets.IsSubsetOf(actors)) return sites;
        }
        var item = TaskItem(row, slot, sites[0].BaseId, script, targets, name, items);
        if (item == 0 || items.GetRowOrDefault(item) is not { } key || key.Singular.IsEmpty ||
            key.Quest.RowId != row.RowId || key.StackSize == 0) return sites;
        return sites.Select(s => s with { EventItemId = item, Kind = GoalKind.Interact, Confidence = 90,
            AllRequired = group, Reason = $"在任务指定对象上使用「{key.Singular}」" }).ToArray();
    }
}
