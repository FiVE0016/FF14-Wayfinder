using System.Numerics;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestCatalog
{
    // The caller waits for a new catalog version after hand-in. Only use the
    // published snapshot, never the next scan's partially refreshed done set.
    internal CatalogQuest? Successor(uint completedId, QuestEntry[] journal, Vector3 player, ushort current,
        IReadOnlySet<uint>? skip = null) =>
        Ready ? FindSuccessor(entries, Rows, completedId, journal, player, current, skip) : null;

    internal static CatalogQuest? FindSuccessor(Dictionary<uint, Entry> source, CatalogQuest[] snapshot,
        uint completedId, QuestEntry[] journal, Vector3 player, ushort current, IReadOnlySet<uint>? skip = null)
    {
        if (current == 0 || !Expedition.Valid(player) || !source.TryGetValue(completedId, out var prior) ||
            journal.Any(q => q.Id == completedId)) return null;
        var rows = snapshot.ToDictionary(q => q.Id);
        if (rows.GetValueOrDefault(completedId) is not { Completed: true, Accepted: false }) return null;
        var finished = snapshot.Where(q => q.Completed).Select(q => q.Id).ToHashSet();
        var active = new Dictionary<uint, byte>();
        foreach (var quest in journal)
            if (quest.Sequence != 0) active[quest.Id] = quest.Sequence;

        var choices = new List<(CatalogQuest Quest, int Rank)>();
        var pending = new Queue<Quest>();
        bool Eligible(CatalogQuest item, Quest row) =>
            !item.Completed && !item.Repeatable && skip?.Contains(item.Id) != true &&
            item.Accepted == active.ContainsKey(item.Id) && (item.Accepted || item.CanOffer) &&
            item.Issuer != 0 && item.Territory != 0 && item.Position != default && Expedition.Valid(item.Position) &&
            Prerequisites(row, finished, active);
        foreach (var item in snapshot)
        {
            if (item.Completed || item.Repeatable || skip?.Contains(item.Id) == true ||
                !source.TryGetValue(item.Id, out var candidate)) continue;
            var row = candidate.Row;
            if (!CompletionEdge(row, completedId, finished, active)) continue;
            var rank = Series(prior.Row, row);
            if (rank == 0) continue;
            if (Eligible(item, row)) choices.Add((item, rank));
            else if (row.PreviousQuestJoin != 2 && !Prerequisites(row, finished, active)) pending.Enqueue(row);
        }

        // A split storyline can require B + C before D. After finishing B,
        // trace just the other required path back to its first playable step.
        // Never chase an unrelated level gate, job chain or alternative lock.
        var visited = new HashSet<uint>();
        while (pending.TryDequeue(out var merge))
        {
            foreach (var link in merge.PreviousQuest)
            {
                var id = link.RowId;
                if (id == 0 || finished.Contains(id) || !visited.Add(id) || skip?.Contains(id) == true ||
                    !rows.TryGetValue(id, out var item) || item.Repeatable || !source.TryGetValue(id, out var step))
                    continue;
                var row = step.Row;
                if (row.JournalGenre.RowId == 0 || row.JournalGenre.RowId != prior.Row.JournalGenre.RowId ||
                    row.JournalGenre.RowId != merge.JournalGenre.RowId ||
                    row.ClassJobCategory0.RowId != prior.Row.ClassJobCategory0.RowId ||
                    row.QuestLock.Any(l => l.RowId != 0)) continue;
                if (Eligible(item, row)) choices.Add((item, 1));
                else if (row.PreviousQuestJoin != 2 && !Prerequisites(row, finished, active)) pending.Enqueue(row);
            }
        }

        var best = choices.OrderByDescending(c => c.Rank).ThenByDescending(c => c.Quest.Accepted)
            .ThenByDescending(c => c.Quest.Issuer == prior.Row.TargetEnd.RowId)
            .ThenBy(c => c.Quest.Territory == current ? Vector3.DistanceSquared(player, c.Quest.Position) : float.MaxValue)
            .ThenBy(c => c.Quest.Id).FirstOrDefault().Quest;
        if (best is not { Accepted: false }) return best;
        foreach (var (other, _) in choices)
            if (best.Id != other.Id && (source[best.Id].Row.QuestLock.Any(l => l.RowId == other.Id) ||
                source[other.Id].Row.QuestLock.Any(l => l.RowId == best.Id))) return null;
        return best;
    }

    private static bool CompletionEdge(Quest next, uint completedId, HashSet<uint> finished,
        Dictionary<uint, byte> active)
    {
        var linked = false;
        for (int i = 0; i < next.PreviousQuest.Count; i++)
        {
            var id = next.PreviousQuest[i].RowId;
            if (id == 0) continue;
            var partial = i == 0 && next.Unknown7 != 0;
            if (id == completedId) linked = !partial;
            else if (next.PreviousQuestJoin == 2 &&
                (finished.Contains(id) || partial && active.GetValueOrDefault(id) >= next.Unknown7))
                return false;
        }
        return linked;
    }

    // CN journal sections 0 and 1 are the two main-scenario books. A main
    // quest can unlock dozens of side quests which are not its next chapter.
    private static int Series(Quest prior, Quest next)
    {
        var a = prior.JournalGenre.ValueNullable?.JournalCategory.ValueNullable;
        var b = next.JournalGenre.ValueNullable?.JournalCategory.ValueNullable;
        var first = a?.JournalSection.RowId;
        var second = b?.JournalSection.RowId;
        if (first is 0 or 1) return second is 0 or 1 ? 4 : 0;
        if (second is 0 or 1) return 4;
        if (prior.JournalGenre.RowId != 0 && prior.JournalGenre.RowId == next.JournalGenre.RowId) return 4;
        if (a is { RowId: > 0 } category && category.RowId == b?.RowId) return 3;
        if (first == 6 && second == 6 && next.PreviousQuest[0].RowId == prior.RowId) return 2;
        static string Family(Quest quest) => quest.Id.ToString().TrimEnd("0123456789_".ToCharArray());
        var family = Family(prior);
        return family.Length != 0 && family == Family(next) ? 2 : 0;
    }
}
