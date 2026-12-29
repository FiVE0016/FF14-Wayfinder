using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // A story entrance is a conversation with a guide, not a general permission
    // to accept Yes/No windows. Bind the current NPC to the following room.
    internal readonly record struct StoryEntrance(ushort Destination, string Question);

    internal static StoryEntrance? FindEntrance(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        ExcelSheet<TerritoryType> zones, Func<string, ExcelSheet<RawRow>> script)
    {
        if (sequence is 0 or >= 254 || sites is not [{ Kind: GoalKind.Talk, Confidence: >= 80 } guide] ||
            guide.BaseId is < 1000000 or >= 2000000 || guide.Territory == 0 ||
            levels.GetRowOrDefault(guide.LevelId) is not { Type: 8 } source ||
            source.Object.RowId != guide.BaseId || source.Territory.RowId != guide.Territory)
            return null;

        var current = false;
        uint room = 0;
        foreach (var todo in row.TodoParams)
        {
            if (todo.ToDoCompleteSeq != sequence && todo.ToDoCompleteSeq != sequence + 1) continue;
            if (todo.ToDoQty != 1) return null;
            uint id = 0;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0) continue;
                if (id != 0) return null;
                id = link.RowId;
            }
            if (id == 0) return null;
            if (todo.ToDoCompleteSeq == sequence)
            {
                if (current || id != guide.LevelId) return null;
                current = true;
            }
            else if (room == 0) room = id;
            else return null;
        }
        if (!current || room == 0 || levels.GetRowOrDefault(room) is not { Type: 51, Object.RowId: 0 } area ||
            area.Territory.RowId is 0 or > ushort.MaxValue || area.Territory.RowId == guide.Territory ||
            zones.GetRowOrDefault(area.Territory.RowId) is not
                { TerritoryIntendedUse.RowId: 15, ContentFinderCondition.RowId: 0 } destination)
            return null;
        var listeners = 0;
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.Listener != guide.BaseId || listener.ActorDespawnSeq == 255 ||
                listener.ActorSpawnSeq != sequence && listener.ActorSpawnSeq != sequence + 1) continue;
            var bit = listener.ActorSpawnSeq == sequence ? 1 : 2;
            if ((listeners & bit) != 0 || listener.QuestUInt8A != 1 || listener.ItemBool ||
                listener.BehaviorBool || listener.AcceptBool || listener.Behavior != 0) return null;
            listeners |= bit;
        }
        if (listeners != 3) return null;
        var linked = false;
        foreach (var p in row.QuestParams)
            if (p.ScriptArg == destination.RowId && p.ScriptInstruction.ToString().StartsWith("TERRITORYTYPE", StringComparison.Ordinal))
                linked = true;
        if (!linked) return null;
        try
        {
            var place = destination.PlaceName.Value.Name.ToString();
            var prefix = $"TEXT_{row.Id}_SYSTEM_";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return null;
            string? question = null;
            foreach (var line in lines)
            {
                if (!line.ReadStringColumn(0).ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var body = line.ReadStringColumn(1);
                var text = body.ToString();
                if (!EntranceQuestion(text, place)) continue;
                foreach (var part in body.AsSpan())
                    if (part.Type != ReadOnlySePayloadType.Text) return null;
                if (question != null && question != text) return null;
                question = text;
            }
            return question == null ? null : new((ushort)destination.RowId, question);
        }
        catch (Exception) { return null; }
    }

    internal static bool EntranceQuestion(string text, string place)
    {
        if (string.IsNullOrWhiteSpace(place) || text.Length is < 6 or > 64 ||
            !text.StartsWith("要前往", StringComparison.Ordinal) || !text.EndsWith("吗？", StringComparison.Ordinal))
            return false;
        var title = text[3..^2];
        if (title == place) return true;
        // The prompt can spell out the building before the short room name.
        if (!title.EndsWith("的" + place, StringComparison.Ordinal)) return false;
        var building = title[..^(place.Length + 1)];
        if (building.Length == 0 || building.Contains("支付") || building.Contains("消耗") ||
            building.Contains("花费") || building.Contains("金币")) return false;
        foreach (var c in building) if (c is < '一' or > '鿿') return false;
        return true;
    }
}
