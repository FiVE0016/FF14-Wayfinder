using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // ToString() alone would turn the actionable instruction into "在使用".
    // Match the typed EObj and EventItem references in their original order.
    private static uint TaskItem(Quest row, int slot, uint target, Func<string, ExcelSheet<RawRow>> script)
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
                var index = 0;
                foreach (var p in line.ReadStringColumn(1).AsSpan())
                {
                    if (item != 0) return 0;
                    if (p.Type == ReadOnlySePayloadType.Text)
                    {
                        var expected = (target, index) switch
                        {
                            (0, 0) => "寻找",
                            (_, 0) => "在",
                            (_, 2) => "使用",
                            _ => null
                        };
                        if (p.ToString() != expected) return 0;
                    }
                    else
                    {
                        if (p.Type != ReadOnlySePayloadType.Macro || p.MacroCode != MacroCode.Sheet ||
                            p.ExpressionCount != 3 || !p.TryGetExpression(out var a, out var b, out var c) ||
                            !a.TryGetString(out var sheet) || !ReadSheetId(b, out var id) ||
                            !c.TryGetUInt(out var column) || column != 0) return 0;
                        if (index == 1 && target != 0)
                        {
                            if (sheet.ToString() != "EObj" || id != target) return 0;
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
        foreach (var param in row.QuestParams)
            if (param.ScriptArg == item && param.ScriptInstruction.ToString().StartsWith("ITEM", StringComparison.Ordinal))
                return item;
        return 0;
    }

    private static bool SearchForEventItem(Quest row, int slot, Func<string, ExcelSheet<RawRow>> script) =>
        TaskItem(row, slot, 0, script) != 0;

    internal static Site[] WithEventItem(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, ExcelSheet<EventItem> items)
    {
        if (sequence is 0 or 255 || sites is not [{ Kind: GoalKind.Special } site] ||
            site.BaseId is < 2000000 or >= 3000000 || site.Position == default || !Valid(site.Position) ||
            levels.GetRowOrDefault(site.LevelId) is not { Type: 45 } level ||
            level.Object.RowId != site.BaseId || level.Territory.RowId != site.Territory) return sites;
        var slot = -1;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || todo.ToDoQty != 1 ||
                !todo.ToDoLocation.Where(l => l.RowId != 0).Select(l => l.RowId).SequenceEqual([site.LevelId]))
                return sites;
            slot = i;
        }
        if (slot < 0) return sites;
        var matched = false;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq == 255 || l.Listener != site.BaseId) continue;
            if (matched || l.ActorDespawnSeq != slot || l.QuestUInt8A != 8 ||
                l.ItemBool || l.BehaviorBool || l.AcceptBool || l.QualifiedBool ||
                l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0) return sites;
            matched = true;
        }
        if (!matched) return sites;
        var item = TaskItem(row, slot, site.BaseId, script);
        if (item == 0 || items.GetRowOrDefault(item) is not { } key || key.Singular.IsEmpty ||
            key.Quest.RowId != row.RowId || key.StackSize == 0) return sites;
        return [site with { EventItemId = item, Kind = GoalKind.Interact, Confidence = 90,
            Reason = $"在任务指定对象上使用「{key.Singular}」" }];
    }
}
