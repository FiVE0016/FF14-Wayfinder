using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // One TODO per person requires every named actor. A single TODO
    // listing several locations can instead point to just one of them.
    internal static Site[] WithNamedTalkers(Quest row, byte sequence, Site[] sites,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName)
    {
        if (sequence is 0 or 255 || sites.Length is < 2 or > 8 ||
            sites.Any(s => s.Kind != GoalKind.Talk || s.AllRequired || s.Territory != sites[0].Territory ||
                s.Position == default || s.BaseId is < 1000000 or >= 2000000)) return sites;
        Dictionary<uint, int> slot = [];
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (todo.ToDoQty != 1) return sites;
            var any = false;
            foreach (var loc in todo.ToDoLocation)
            {
                if (loc.RowId == 0) continue;
                if (!slot.TryAdd(loc.RowId, i)) return sites;
                any = true;
            }
            if (!any) return sites;
        }
        var count = slot.Values.Distinct().Count();
        if (slot.Count != sites.Length || count != 1 && count != sites.Length) return sites;
        if (!MatchTalkers(row, sequence, sites, slot)) return sites;
        try
        {
            var name = row.Id.ToString();
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{name}");
            if (lines.Count is 0 or > 2000) return sites;
            var labels = slot.Values.Distinct().ToDictionary(i => $"TEXT_{name}_TODO_{i:00}", StringComparer.OrdinalIgnoreCase);
            var names = sites.ToDictionary(s => s.BaseId, s => npcName(s.BaseId));
            if (names.Values.Any(string.IsNullOrWhiteSpace)) return sites;
            List<Site> result = [];
            foreach (var line in lines)
            {
                if (!labels.TryGetValue(line.ReadStringColumn(0).ToString(), out var i)) continue;
                var text = line.ReadStringColumn(1);
                if (text.IsEmpty) return sites;
                foreach (var token in text.AsSpan())
                    if (token.Type != ReadOnlySePayloadType.Text) return sites;
                var instruction = text.ToString();
                var matched = sites.Where(s => TalkInstruction(instruction, names[s.BaseId], false)).ToArray();
                if (matched.Length != 1 || slot[matched[0].LevelId] != i ||
                    result.Any(s => s.BaseId == matched[0].BaseId)) return sites;
                result.Add(matched[0] with { AllRequired = count > 1, Reason = count > 1 ? $"任务逐条点名，共 {count} 人" : "任务原文唯一点名的交谈对象" });
            }
            return result.Count == count ? result.ToArray() : sites;
        }
        catch (Exception) { return sites; }
    }

    private static bool MatchTalkers(Quest row, byte sequence, Site[] sites, Dictionary<uint, int> slot)
    {
        Dictionary<uint, int> actors = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0 || l.ActorDespawnSeq == 255) continue;
            if (l.QuestUInt8A != 1 || l.ItemBool || l.BehaviorBool || l.AcceptBool || l.QualifiedBool ||
                l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0 ||
                !actors.TryAdd(l.Listener, l.ActorDespawnSeq)) return false;
        }
        if (actors.Count != sites.Length || sites.Select(s => s.BaseId).Distinct().Count() != sites.Length ||
            sites.Any(s => !slot.TryGetValue(s.LevelId, out var i) ||
                !actors.TryGetValue(s.BaseId, out var j) || i != j)) return false;
        HashSet<uint> aliases = [];
        foreach (var p in row.QuestParams)
        {
            if (!actors.ContainsKey(p.ScriptArg)) continue;
            var key = p.ScriptInstruction.ToString();
            if (key.StartsWith("ACTOR", StringComparison.Ordinal) && key.Length > 5 &&
                key.AsSpan(5).IndexOfAnyExceptInRange('0', '9') < 0 && !aliases.Add(p.ScriptArg))
                return false;
        }
        return aliases.Count == actors.Count;
    }
}
