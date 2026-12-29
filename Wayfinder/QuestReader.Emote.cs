using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using System.Text.RegularExpressions;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    internal RequiredEmote? RequestedEmote(QuestEntry entry) =>
        cached == (entry.Id, entry.Sequence) && cachedRow is { } row
            ? FindEmote(row, entry.Sequence, cachedSites, data.GetExcelSheet<Level>(),
                name => data.GetExcelSheet<RawRow>(null, name),
                id => data.GetExcelSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString(),
                data.GetExcelSheet<Emote>())
            : null;

    internal readonly record struct RequiredEmote(Site Target, uint EmoteId, string Name, uint UnlockLink);

    // Only the current TODO supplies an action. A SYSTEM hint can link an
    // alias to an independently resolved target, never supply a new action.
    internal static string? EmoteInstruction(string? text, string? actor, Func<string, bool>? confirmAlias = null)
    {
        if (text is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(actor)) return null;
        var m = Regex.Match(text,
            @"\A(?:再次)?[对向](?<npc>[^“”\s]+?)(?:做|使用)(?:“(?<e>[^“”\s]+)”的情感动作|情感动作“(?<e>[^“”\s]+)”|(?<e>[^“”\s]+)的情感动作)\z",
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
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName, ExcelSheet<Emote> emotes)
    {
        if (sequence == 0 || sites.Length != 1) return null;
        var s = sites[0];
        if (s.BaseId is < 1000000 or >= 2000000 || s.Territory == 0 ||
            levels.GetRowOrDefault(s.LevelId) is not { Type: 8 } level ||
            level.Object.RowId != s.BaseId || level.Territory.RowId != s.Territory ||
            !Valid(s.Position) || s.Position == default || s.Position != new System.Numerics.Vector3(level.X, level.Y, level.Z))
            return null;

        int slot = -1, matched = 0, links = 0;
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var t = row.TodoParams[i];
            if (t.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || t.ToDoQty != 1) return null;
            slot = i;
            foreach (var loc in t.ToDoLocation)
                if (loc.RowId != 0 && (++links > 1 || loc.RowId != s.LevelId)) return null;
        }
        if (slot < 0 || links != 1) return null;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq == 255 || l.Listener != s.BaseId) continue;
            if (++matched > 1 || l.QuestUInt8A != 2 || l.ItemBool || l.BehaviorBool || l.AcceptBool ||
                l.ConditionType != 0 || l.ConditionValue != 0) return null;
        }
        if (matched != 1) return null;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{slot:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return null;
            string? text = null;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.ReadStringColumn(1);
                if (text != null || value.IsEmpty) return null;
                foreach (var token in value.AsSpan())
                    if (token.Type != ReadOnlySePayloadType.Text) return null;
                text = value.ToString();
            }
            var actor = npcName(s.BaseId);
            if (string.IsNullOrWhiteSpace(actor)) return null;
            bool ConfirmAlias(string action)
            {
                var prefix = $"TEXT_{row.Id}_SYSTEM_";
                foreach (var line in lines)
                {
                    if (!line.ReadStringColumn(0).ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (SystemEmote(line.ReadStringColumn(1).ToString(), actor, action)) return true;
                }
                return false;
            }
            if (EmoteInstruction(text, actor, ConfirmAlias) is not { } name) return null;
            RequiredEmote? result = null;
            foreach (var e in emotes)
            {
                if (e.RowId == 0 || e.Name.IsEmpty || e.Name.ToString() != name) continue;
                if (result != null || e.TextCommand.RowId == 0) return null;
                result = new(s, e.RowId, name, e.UnlockLink);
            }
            return result;
        }
        catch (Exception) { return null; }
    }
}
