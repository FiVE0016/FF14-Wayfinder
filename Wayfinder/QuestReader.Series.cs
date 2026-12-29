using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// QuestRedo groups quests into story chapters. Its ordering alone cannot
// authorize a pickup: alternate starts and mutually exclusive paths coexist.
internal sealed class QuestSeries
{
    private readonly Dictionary<uint, (uint Chapter, string Name)> chapters = [];
    private readonly HashSet<(uint, uint)> adjacent = [];

    private readonly Dictionary<uint, uint[]> junctions = [];

    internal QuestSeries(IEnumerable<QuestRedo> data, ExcelSheet<QuestRedoChapterUI> names,
        IEnumerable<QuestAcceptAdditionCondition> conditions, ExcelSheet<Quest> quests)
    {
        // Some role and crafting finales have five required storylines, but
        // the regular prerequisite array only has room for three. Restrict
        // this to verified all-of junctions, not unlock flags or city variants.
        foreach (var extra in conditions)
        {
            if (!extra.Unknown1 || extra.Unknown2 || quests.GetRowOrDefault(extra.RowId) is not { } quest ||
                quest.PreviousQuestJoin == 2 || quest.PreviousQuest.Count(link => link.RowId != 0) != 3) continue;
            uint[] ids = [extra.Requirement0.RowId, extra.Requirement1.RowId, extra.Unknown0];
            if (ids.All(id => id == 0 || id > 0x10000 && quests.GetRowOrDefault(id) != null))
                junctions[extra.RowId] = ids.Where(id => id != 0).ToArray();
        }
        foreach (var row in data)
        {
            var chapter = row.Chapter.RowId;
            if (chapter == 0) continue;
            var name = names.GetRowOrDefault(chapter)?.ChapterName.ToString().Trim() ?? "";
            uint previous = 0;
            foreach (var step in row.QuestRedoParam)
            {
                var id = step.Quest.RowId;
                if (id == 0) continue;
                chapters.TryAdd(id, (chapter, name));
                if (previous != 0) adjacent.Add((previous, id));
                previous = id;
            }
        }
    }

    internal bool Requires(uint quest, uint source) =>
        junctions.TryGetValue(quest, out var extra) && extra.Contains(source);
    internal bool Ready(uint quest, HashSet<uint> done) =>
        !junctions.TryGetValue(quest, out var extra) || extra.All(done.Contains);
    internal string Name(uint quest) => chapters.GetValueOrDefault(quest).Name ?? "";
    internal int Order(uint prior, uint next)
    {
        if (adjacent.Contains((prior, next))) return 2;
        return chapters.TryGetValue(prior, out var a) && chapters.TryGetValue(next, out var b) &&
            a.Chapter == b.Chapter ? 1 : 0;
    }
}

// Only a new completion transition on this character can start an idle chain.
// Neither a login snapshot nor abandoning a quest is a hand-in.
internal sealed class HandInWatch
{
    private ulong owner;
    private readonly Dictionary<uint, long> tracked = [];
    private readonly HashSet<uint> ignored = [];
    private readonly HashSet<uint> current = [];
    private readonly List<uint> check = [];

    internal void Reset(ulong actor = 0)
    {
        owner = actor;
        tracked.Clear();
        ignored.Clear();
    }

    internal void Ignore(ulong actor, uint quest)
    {
        if (actor == 0 || quest == 0) return;
        if (owner != actor) Reset(actor);
        tracked.Remove(quest);
        ignored.Add(quest);
    }

    internal uint Observe(ulong actor, ReadOnlySpan<uint> journal, long now, Func<uint, bool> completed)
    {
        if (owner != actor) Reset(actor);
        if (actor == 0) return 0;
        current.Clear();
        foreach (var id in journal) current.Add(id);
        ignored.RemoveWhere(id => !current.Contains(id));
        check.Clear();
        check.AddRange(tracked.Keys);
        uint result = 0;
        foreach (var id in check)
        {
            if (current.Contains(id)) { tracked[id] = 0; continue; }
            var since = tracked[id];
            if (since == 0) tracked[id] = now;
            if (since != 0 && now - since > 15000) { tracked.Remove(id); continue; }
            if (!completed(id)) continue;
            tracked.Remove(id);
            result = id;
        }
        foreach (var id in current)
        {
            if (ignored.Contains(id) || tracked.ContainsKey(id)) continue;
            if (completed(id)) ignored.Add(id);
            else tracked.Add(id, 0);
        }
        return result;
    }
}

internal sealed unsafe partial class QuestReader
{
    internal uint ObserveHandIn(HandInWatch watch, ulong actor, long now)
    {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.QuestManager.Instance();
        if (manager == null || manager->CompletedQuests.IsEmpty ||
            FFXIVClientStructs.FFXIV.Client.Game.QuestManager.MemberFunctionPointers.IsQuestComplete == null) return 0;
        Span<uint> ids = stackalloc uint[manager->NormalQuests.Length];
        int count = 0;
        foreach (ref readonly var work in manager->NormalQuests)
            if (work.QuestId != 0) ids[count++] = 0x10000u | work.QuestId;
        return watch.Observe(actor, ids[..count], now, Completed);
    }
}
