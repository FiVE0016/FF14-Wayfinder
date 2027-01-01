using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using Lumina.Text.Payloads;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    internal string? EmoteIssue { get; private set; }

    private void ResolveEmote(Quest row, byte sequence)
    {
        // Most stages have no emote listener. Don't open any scripts for them.
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != sequence || listener.ActorDespawnSeq == 255 ||
                listener.QuestUInt8A != 2) continue;
            var found = FindEmote(row, sequence, cachedSites, data.GetExcelSheet<Level>(),
                name => data.GetExcelSheet<RawRow>(null, name),
                id => id < 2000000 ? data.GetExcelSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString()
                    : data.GetExcelSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString(),
                data.GetExcelSheet<Emote>(), out var problem);
            EmoteIssue = problem;
            if (found is { } action) cachedSites = [action.Target];
            break;
        }
    }

    internal readonly record struct RequiredEmote(Site Target, uint EmoteId, string Name, uint UnlockLink);

    // Only the current TODO supplies an action. A SYSTEM hint can link an
    // alias to an independently resolved target, never supply a new action.
    internal static string? EmoteInstruction(string? text, string? actor, Func<string, bool>? confirmAlias = null)
    {
        if (text is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(actor)) return null;
        text = text.Trim().TrimEnd('。');
        // Natural descriptions are still tied to one emote listener and the
        // exact actor. A sentiment like 表达敬意 alone has no unique action.
        foreach (var prefix in new[] { "向" + actor, "对" + actor, "在" + actor + "面前", "在" + actor + "前" })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var body = Regex.Replace(text[prefix.Length..],
                @"，?(?:表达|致以|献上)(?:你的|自己的)?(?:敬意|谢意)\z", "", RegexOptions.CultureInvariant);
            var gesture = body switch
            {
                "下跪" or "跪下" or "双膝跪地" => "下跪",
                "鞠躬" or "鞠躬致意" => "鞠躬",
                "敬礼" => "敬礼",
                "挥手" or "挥手致意" => "挥手",
                _ => null
            };
            if (gesture != null) return gesture;
        }
        var m = Regex.Match(text,
            @"\A(?:再次)?[对向](?<npc>[^“”\s，。；]+?)(?:做出?|使用)(?:“(?<e>[^“”\s]+)”的情感动作|情感动作“(?<e>[^“”\s]+)”|(?<e>[^“”\s]+)的情感动作)\z",
            RegexOptions.CultureInvariant);
        if (!m.Success) return null;
        var npc = m.Groups["npc"].Value;
        var name = m.Groups["e"].Value;
        return npc == actor || npc.EndsWith("的" + actor, StringComparison.Ordinal) ||
            confirmAlias?.Invoke(name) == true ? name : null;
    }

    internal static bool SystemEmote(string text, string actor, string action)
    {
        if (text.Length is 0 or > 1024 || string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(action))
            return false;
        foreach (var sentence in text.Split(['。', '！', '？', '\r', '\n'], StringSplitOptions.TrimEntries))
        {
            if (sentence.Length < 2 || sentence[0] is not ('对' or '向')) continue;
            var body = sentence.AsSpan(1);
            if (!body.StartsWith(actor, StringComparison.Ordinal)) continue;
            body = body[actor.Length..];
            if (body.StartsWith($"使用情感动作“{action}”", StringComparison.Ordinal) ||
                body.StartsWith($"做“{action}”的情感动作", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal static RequiredEmote? FindEmote(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> actorName, ExcelSheet<Emote> emotes) =>
        FindEmote(row, sequence, sites, levels, script, actorName, emotes, out _);

    internal static RequiredEmote? FindEmote(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> actorName, ExcelSheet<Emote> emotes,
        out string? issue)
    {
        issue = $"当前阶段地点数量 {sites.Length}，无法唯一确定动作位置";
        if (sequence == 0 || sites.Length != 1) return null;
        var s = sites[0];
        issue = $"标记 {s.LevelId} 与目标 {s.BaseId}、区域或位置不符";
        if (s.Territory == 0 || s.EventItemId != 0 || s.RewardItemId != 0 || s.Drop != null ||
            levels.GetRowOrDefault(s.LevelId) is not { } level ||
            level.Object.RowId != s.BaseId || level.Territory.RowId != s.Territory ||
            !Valid(s.Position) || s.Position == default || s.Position != new Vector3(level.X, level.Y, level.Z))
            return null;

        var aim = level.Type switch
        {
            8 when s.BaseId is >= 1000000 and < 2000000 => EmoteAim.Npc,
            45 when s.BaseId is >= 2000000 and < 3000000 => EmoteAim.Scenery,
            51 when s.BaseId == 0 && (level.EventId.RowId == 0 || level.EventId.RowId == row.RowId) => EmoteAim.Point,
            49 when s.BaseId == 5000000 && level.EventId.RowId == row.RowId => EmoteAim.Point,
            _ => (EmoteAim?)null
        };
        if (aim == null) return null;
        int slot = -1, matched = 0, links = 0;
        issue = $"标记 {s.LevelId} 对应多个要求或不属于当前阶段";
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var t = row.TodoParams[i];
            if (t.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || t.ToDoQty > 1) return null;
            slot = i;
            foreach (var loc in t.ToDoLocation)
                if (loc.RowId != 0 && (++links > 1 || loc.RowId != s.LevelId)) return null;
        }
        if (slot < 0 || links != 1) return null;
        var trigger = s.LevelId;
        float radius = 0;
        issue = $"条目 {slot} 的动作监听与目标不符、存在附加条件或不唯一";
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq != slot) continue;
            if (l.QuestUInt8A != 2)
            {
                if (l.Listener == s.BaseId && s.BaseId != 0) return null;
                continue;
            }
            if (++matched > 1 || l.ItemBool || l.BehaviorBool || l.AcceptBool || l.Behavior != 0) return null;
            if (aim != EmoteAim.Point)
            {
                if (l.Listener != s.BaseId || l.ConditionType != 0 || l.ConditionValue != 0) return null;
                continue;
            }
            // The map circle is frequently on another floor. Only use the
            // real trigger referenced by the emote listener of this TODO.
            issue = $"条目 {slot} 无法核实动作触发区 {l.ConditionValue}";
            if (l.Listener != 5010000 || l.ConditionType != 4 ||
                levels.GetRowOrDefault(l.ConditionValue) is not { Type: 49, Object.RowId: 5000000 } area ||
                area.EventId.RowId != row.RowId || area.Territory.RowId != s.Territory ||
                area.Radius is not (>= 1 and <= 100) || level.Type == 49 && area.RowId != level.RowId) return null;
            var point = new Vector3(area.X, area.Y, area.Z);
            if (!Valid(point) || point == default) return null;
            trigger = area.RowId;
            radius = area.Radius;
            s = s with { Position = point, BaseId = 0, SearchRadius = 0 };
        }
        if (matched != 1) return null;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{slot:00}";
            issue = $"未取得唯一的当前任务说明 {slot}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return null;
            ReadOnlySeString? text = null;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                if (text != null || line.ReadStringColumn(1).IsEmpty) return null;
                text = line.ReadStringColumn(1);
            }
            if (text == null) return null;
            var actor = aim == EmoteAim.Point ? null : actorName(s.BaseId);
            if (aim != EmoteAim.Point && string.IsNullOrWhiteSpace(actor))
            {
                issue = $"目标 {s.BaseId} 名称不可用";
                return null;
            }
            bool ConfirmAlias(string action)
            {
                if (aim != EmoteAim.Npc || actor == null) return false;
                var prefix = $"TEXT_{row.Id}_SYSTEM_";
                foreach (var line in lines)
                {
                    if (line.ReadStringColumn(0).ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        SystemEmote(line.ReadStringColumn(1).ToString(), actor, action)) return true;
                }
                return false;
            }
            issue = $"条目 {slot} 含额外操作或引用对象与目标 {s.BaseId} 不一致";
            if (ReadEmoteName(text.Value, s.BaseId, aim.Value, actor, ConfirmAlias) is not { } name) return null;
            issue = $"“{name}”没有唯一可用的情感动作编号";
            RequiredEmote? result = null;
            foreach (var e in emotes)
            {
                if (e.RowId == 0 || e.Name.IsEmpty || e.Name.ToString() != name) continue;
                if (result != null || e.RowId > ushort.MaxValue || e.TextCommand.RowId == 0) return null;
                var order = new EmoteOrder((ushort)e.RowId, name, aim.Value, trigger, radius);
                var target = s with { Kind = GoalKind.Emote, Confidence = 92, Emote = order,
                    Reason = $"{order.Label}与任务要求一致，执行「{name}」" };
                result = new(target, e.RowId, name, e.UnlockLink);
            }
            if (result != null) issue = null;
            return result;
        }
        catch (Exception e) { issue = $"动作说明读取失败 {e.GetType().Name}"; return null; }
    }

    internal static string? ReadEmoteName(ReadOnlySeString value, uint target, EmoteAim aim, string? actor,
        Func<string, bool>? alias = null)
    {
        // Preserve the ID before expanding a typed subject. Two event objects
        // can display the same name and still be different quest targets.
        string text = "";
        bool typed = false;
        if (value.PayloadCount is 0 or > 16) return null;
        foreach (var p in value.AsSpan())
        {
            if (p.Type == ReadOnlySePayloadType.Text) { text += p.ToString(); continue; }
            if (p.Type != ReadOnlySePayloadType.Macro || p.MacroCode != MacroCode.Sheet ||
                p.ExpressionCount != 3 || !p.TryGetExpression(out var a, out var b, out var c) ||
                !a.TryGetString(out var sheet) || !ReadSheetId(b, out var id) ||
                !c.TryGetUInt(out var column) || column != 0 || typed || id != target || target == 0 ||
                (aim == EmoteAim.Npc ? sheet.ToString() != "ENpcResident" :
                 aim != EmoteAim.Scenery || sheet.ToString() is not ("EObj" or "EObjName"))) return null;
            typed = true;
            text += actor;
        }
        text = text.Trim().TrimEnd('。');
        if (aim != EmoteAim.Point) return EmoteInstruction(text, actor, typed ? null : alias);
        if (target != 0 || text.Length is 0 or > 128) return null;
        var match = Regex.Match(text,
            @"\A(?:再次)?在[^“”\s，。；]+?(?:做出?|使用)(?:“(?<e>[^“”\s]+)”的情感动作|情感动作“(?<e>[^“”\s]+)”|(?<e>[^“”\s]+)的情感动作)\z",
            RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["e"].Value : null;
    }
}
