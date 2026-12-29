using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Accompaniment steps list the companions alongside the people to talk
    // to. AcceptBool marks the former and ItemBool the latter in this layout
    // only. Outside it, these bits can mean an offer or an item hand-in.
    private static Site[]? CompanionTalk(Quest row, byte sequence, int index, int required, List<Site> sites,
        ExcelSheet<Level> levels, Func<string, ExcelSheet<RawRow>> script)
    {
        if (sites.Any(s => s.Kind != GoalKind.Special || s.Territory != sites[0].Territory ||
            s.BaseId is < 1000000 or >= 2000000 || s.Position == default)) return null;
        var accompanied = false;
        foreach (var p in row.QuestParams)
            if (p.ScriptArg != 0 && p.ScriptInstruction.ToString() == "ET_DOUKOU") { accompanied = true; break; }
        if (!accompanied) return null;

        HashSet<uint> ids = [];
        List<Site> companions = [], targets = [];
        foreach (var site in sites)
        {
            if (!ids.Add(site.BaseId) || levels.GetRowOrDefault(site.LevelId) is not { Type: 8 } level ||
                level.EventId.RowId != 0 && level.EventId.RowId != row.RowId) return null;
            var matched = false;
            foreach (var l in row.QuestListenerParams)
            {
                if (l.ActorSpawnSeq != sequence || l.Listener != site.BaseId || l.ActorDespawnSeq == 255) continue;
                if (matched || l.QuestUInt8A != 1 || l.ItemBool == l.AcceptBool || l.BehaviorBool ||
                    l.Behavior != 0 || l.ConditionType != 0 || l.ConditionValue != 0) return null;
                (l.AcceptBool ? companions : targets).Add(site);
                matched = true;
            }
            if (!matched) return null;
        }
        if (companions.Count == 0) return null;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{index:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return null;
            string? text = null;
            foreach (var line in lines)
            {
                if (!label.Equals(line.ReadStringColumn(0).ToString(), StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.ReadStringColumn(1);
                if (text != null || value.IsEmpty) return null;
                foreach (var token in value.AsSpan())
                    if (token.Type != ReadOnlySePayloadType.Text) return null;
                text = value.ToString();
            }
            if (text == null || text.Length > 96 || text.IndexOfAny(['，', '。', '；', '！', '？', '\n', '\r']) >= 0)
                return null;
            if (sequence != 255 && sites.Count == 1 && required == 1 &&
                text.StartsWith('和') && text.EndsWith("对话进入同行状态", StringComparison.Ordinal))
                return [companions[0] with { Kind = GoalKind.Talk, Confidence = 90, Reason = "与指定角色对话进入同行状态" }];

            if (targets.Count != required || sequence == 255 && (required != 1 || targets[0].BaseId != row.TargetEnd.RowId))
                return null;
            if (text.StartsWith("继续带着", StringComparison.Ordinal) || text.StartsWith("再次带着", StringComparison.Ordinal))
                text = text[2..];
            if (!text.StartsWith("带着", StringComparison.Ordinal)) return null;
            var talk = text.Contains('和') && text.EndsWith("对话", StringComparison.Ordinal);
            var interview = sequence != 255 && text.EndsWith("收集情报", StringComparison.Ordinal);
            if (!talk && !interview) return null;
            return targets.Select(s => s with
            {
                Kind = sequence == 255 ? GoalKind.TurnIn : GoalKind.Talk,
                AllRequired = required > 1, Confidence = 90,
                Reason = required > 1 ? $"同行期间逐一对话，共 {required} 人" : "同行期间的指定对话对象"
            }).ToArray();
        }
        catch (Exception) { return null; }
    }
}
