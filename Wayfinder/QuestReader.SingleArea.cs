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
    // A single search circle is not an interactable object. Require the exact
    // task layer, one plain listener, its script key and one matching placement.
    internal static Site[] WithSingleArea(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        ExcelSheet<TerritoryType> zones, Func<string, LgbFile?> load,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName)
    {
        if (sequence is 0 or 255 || sites is not [{ Kind: GoalKind.Unknown, BaseId: 0 } site] ||
            levels.GetRowOrDefault(site.LevelId) is not { Type: 51 } level || level.Object.RowId != 0 ||
            zones.GetRowOrDefault(site.Territory) is not { ContentFinderCondition.RowId: 0 } area ||
            level.Territory.RowId != site.Territory || level.EventId.RowId != 0 && level.EventId.RowId != row.RowId)
            return sites;
        var index = -1;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (index != -1 || todo.ToDoQty != 1) return sites;
            index = i;
            var seen = false;
            foreach (var l in todo.ToDoLocation)
            {
                if (l.RowId == 0) continue;
                if (seen || l.RowId != site.LevelId) return sites;
                seen = true;
            }
            if (!seen) return sites;
        }
        if (index < 0) return sites;
        uint actor = 0;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0 || l.ActorDespawnSeq == 255) continue;
            if (actor != 0 || l.Listener is < 1000000 or >= 3000000 || l.QuestUInt8A != 1 || l.ItemBool ||
                l.AcceptBool || l.BehaviorBool || l.QualifiedBool || l.ConditionType != 0 || l.ConditionValue != 0 ||
                l.Behavior != 0) return sites;
            actor = l.Listener;
        }
        if (actor == 0) return sites;
        var talk = actor < 2000000;
        var prefix = talk ? "ACTOR" : "EOBJECT";
        var aliases = 0;
        foreach (var p in row.QuestParams)
        {
            if (p.ScriptArg != actor) continue;
            var key = p.ScriptInstruction.ToString();
            if (key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length &&
                key.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0) aliases++;
        }
        if (aliases != 1) return sites;
        try
        {
            var name = row.Id.ToString();
            var end = name.LastIndexOf('_');
            if (end < 1) return sites;
            var expected = "QST_" + name[..end];
            var label = $"TEXT_{name}_TODO_{index:00}";
            var sheet = script($"quest/{(ushort)row.RowId / 100:000}/{name}");
            if (sheet.Count is 0 or > 2000) return sites;
            var match = false;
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
                if (!SearchInstruction(value.ToString(), talk, talk ? npcName(actor) : null, suffix)) return sites;
                match = true;
            }
            if (!match) return sites;
            var bg = area.Bg.ToString();
            if (bg.LastIndexOf('/') < 0) return sites;
            var layout = load("bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planevent.lgb");
            if (layout == null) return sites;
            Vector3? target = null;
            foreach (var layer in layout.Layers)
            foreach (var obj in layer.InstanceObjects)
            {
                var id = obj.Object switch
                {
                    LayerCommon.ENPCInstanceObject e when talk => e.ParentData.ParentData.BaseId,
                    LayerCommon.EventInstanceObject e when !talk => e.ParentData.BaseId,
                    _ => 0u
                };
                if (id != actor) continue;
                if (target != null || !SearchLayer(layer.Name, expected)) return sites;
                var p = obj.Transform.Translation;
                Vector3 pos = new(p.X, p.Y, p.Z);
                if (!Valid(pos) || pos == default || Vector3.DistanceSquared(pos, site.Position) > 64 * 64)
                    return sites;
                target = pos;
            }
            if (target == null) return sites;
            return [site with { BaseId = actor, Position = target.Value, Confidence = 88,
                Kind = talk ? GoalKind.Talk : GoalKind.Interact, Reason = "搜索区域、当前任务原文和场景对象一致" }];
        }
        catch (Exception) { return sites; }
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
            "过场", "剧情", "动画", "交还", "还给", "提交", "交予", "缴纳", "击杀", "击破", "解谜", "解开" })
            if (text.Contains(token, StringComparison.Ordinal)) return false;
        if (talk)
        {
            if (suffix || string.IsNullOrWhiteSpace(name)) return false;
            if (text.EndsWith(name + "对话", StringComparison.Ordinal) &&
                (text.StartsWith('和') || text.StartsWith('与') || text.StartsWith("再次和", StringComparison.Ordinal))) return true;
            return text.EndsWith("寻找" + name, StringComparison.Ordinal) || text.EndsWith("搜索" + name, StringComparison.Ordinal) ||
                text == "找到" + name || text == "向" + name + "报告" || text == "和" + name + "汇合";
        }
        foreach (var verb in new[] { "调查", "寻找", "搜寻", "回收", "拾取", "检查", "查看", "获取", "收集", "取得", "捡起" })
        {
            if (suffix ? text.EndsWith(verb, StringComparison.Ordinal) :
                text.StartsWith(verb, StringComparison.Ordinal) && text.Length > verb.Length) return true;
        }
        return false;
    }
}
