using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Some CN rows encode the item argument as a full-width-space-prefixed
    // literal. Accept plain decimal literals only; never reduce nested macros.
    internal static bool ReadSheetId(ReadOnlySeExpressionSpan arg, out uint id)
    {
        if (arg.TryGetUInt(out id)) return true;
        if (!arg.TryGetString(out var value)) return false;
        foreach (var token in value)
            if (token.Type != ReadOnlySePayloadType.Text) return false;
        var text = value.ToString().Trim(' ', '\u3000');
        return text.Length is > 0 and <= 7 && text.All(char.IsAsciiDigit) &&
            uint.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out id);
    }

    // Resolves the recipient only. Never infer a stack, quality or inventory slot
    // from ToDoQty, RITEM or ItemBool: a hand-over prompt supplies that evidence.
    internal static Site[] WithDelivery(Quest quest, byte seq, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName)
    {
        if (sites is not [{ Kind: GoalKind.Special } site] ||
            !Recipient(quest, seq, sites, levels, script, npcName)) return sites;
        return [site with { Kind = seq == 255 ? GoalKind.TurnIn : GoalKind.Talk, Confidence = 88,
            Reason = "当前任务原文、交付对象和地点一致" }];
    }

    private static bool Recipient(Quest quest, byte seq, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName)
    {
        if (seq == 0 || sites.Length != 1) return false;
        var s = sites[0];
        if (s.BaseId is < 1000000 or >= 2000000 || s.Position == default || !Valid(s.Position) ||
            levels.GetRowOrDefault(s.LevelId) is not { Type: 8 } level || level.Object.RowId != s.BaseId ||
            level.Territory.RowId != s.Territory || seq == 255 && quest.TargetEnd.RowId != s.BaseId) return false;
        int slot = -1;
        for (int i = 0; i < quest.TodoParams.Count; i++)
        {
            var task = quest.TodoParams[i];
            if (task.ToDoCompleteSeq != seq) continue;
            if (slot >= 0 || !task.ToDoLocation.Where(l => l.RowId != 0).Select(l => l.RowId).SequenceEqual([s.LevelId]))
                return false;
            slot = i;
        }
        if (slot < 0) return false;
        bool itemFlag = false;
        int match = 0;
        foreach (var listener in quest.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != seq || listener.ActorDespawnSeq == 255 || listener.Listener != s.BaseId) continue;
            if (++match > 1 || listener.QuestUInt8A != 1 || listener.AcceptBool ||
                listener.ConditionType != 0 || listener.ConditionValue != 0 || listener.Behavior != 0 ||
                listener.BehaviorBool && !listener.ItemBool) return false;
            itemFlag = listener.ItemBool;
        }
        if (match != 1 || npcName(s.BaseId) is not { Length: > 0 } recipient) return false;
        var label = $"TEXT_{quest.Id}_TODO_{slot:00}";
        ReadOnlySeString? found = null;
        try
        {
            var rows = script($"quest/{(ushort)quest.RowId / 100:000}/{quest.Id}");
            if (rows.Count is 0 or > 2000) return false;
            foreach (var row in rows)
                if (string.Equals(row.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase))
                {
                    if (found.HasValue) return false;
                    found = row.ReadStringColumn(1);
                }
        }
        catch (Exception) { return false; }
        if (!found.HasValue) return false;
        var sentence = "";
        foreach (var p in found.Value.AsSpan())
        {
            if (p.Type == ReadOnlySePayloadType.Text) { sentence += p.ToString(); continue; }
            if (p.Type != ReadOnlySePayloadType.Macro || p.MacroCode != Lumina.Text.Payloads.MacroCode.Sheet ||
                p.ExpressionCount != 3 || !p.TryGetExpression(out var a, out var b, out var c) ||
                !a.TryGetString(out var sheet) || !ReadSheetId(b, out var id) || id == 0 ||
                !c.TryGetUInt(out var column) || column != 0 || sheet.ToString() is not ("Item" or "ItemHQ" or "EventItem"))
                return false;
            sentence += "\uFFFC";
        }
        int give = sentence.IndexOf("交给", StringComparison.Ordinal);
        if (!sentence.StartsWith('将') || give < 2 || give != sentence.LastIndexOf("交给", StringComparison.Ordinal) ||
            sentence.IndexOfAny(['，', '。', '；', '！', '？', '\n', '\r']) >= 0) return false;
        var receiver = sentence[(give + 2)..];
        if (receiver.Contains('\uFFFC') || receiver != recipient && !receiver.EndsWith("的" + recipient, StringComparison.Ordinal)) return false;
        return itemFlag;
    }
}
