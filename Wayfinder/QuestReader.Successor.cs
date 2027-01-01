using System.Numerics;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestCatalog
{
    // The caller waits for a new catalog version after hand-in. Only use the
    // published snapshot, never the next scan's partially refreshed done set.
    internal CatalogQuest? Successor(uint completedId, QuestEntry[] journal, Vector3 player, ushort current,
        IReadOnlySet<uint>? skip = null, bool skipWeapons = false) =>
        Ready ? FindSuccessor(entries, ForAutomation(skipWeapons), completedId, journal, player, current, skip, series, publishedDone) : null;

    internal static CatalogQuest? FindSuccessor(Dictionary<uint, Entry> source, CatalogQuest[] snapshot,
        uint completedId, QuestEntry[] journal, Vector3 player, ushort current, IReadOnlySet<uint>? skip = null,
        QuestSeries? series = null, HashSet<uint>? completed = null)
    {
        if (current == 0 || !Expedition.Valid(player) || !source.TryGetValue(completedId, out var prior) ||
            journal.Any(q => q.Id == completedId)) return null;
        var rows = snapshot.ToDictionary(q => q.Id);
        if (rows.GetValueOrDefault(completedId) is not { Completed: true, Accepted: false }) return null;
        var finished = completed ?? snapshot.Where(q => q.Completed).Select(q => q.Id).ToHashSet();
        var active = new Dictionary<uint, byte>();
        foreach (var quest in journal)
            if (quest.Sequence != 0) active[quest.Id] = quest.Sequence;

        var choices = new List<(CatalogQuest Quest, int Rank)>();
        var pending = new Queue<Quest>();
        bool hasChapter = false;
        bool Eligible(CatalogQuest item, Quest row) =>
            !item.Completed && !item.Repeatable && skip?.Contains(item.Id) != true &&
            item.Accepted == active.ContainsKey(item.Id) && (item.Accepted || item.OfferCandidate) &&
            item.Issuer != 0 && item.Territory != 0 && item.Position != default && Expedition.Valid(item.Position) &&
            Prerequisites(row, finished, active);
        foreach (var item in snapshot)
        {
            if (item.Completed || item.Repeatable || skip?.Contains(item.Id) == true ||
                !source.TryGetValue(item.Id, out var candidate)) continue;
            var row = candidate.Row;
            if (series != null && !series.Ready(item.Id, finished)) continue;
            if (!CompletionEdge(row, completedId, finished, active) &&
                series?.Requires(item.Id, completedId) != true) continue;
            var rank = Series(prior.Row, row, series);
            if (rank == 0) continue;
            // A newly unlocked side activity must not replace a locked main
            // story step in the same journal category.
            if (rank >= 100) hasChapter = true;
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

        if (hasChapter) choices.RemoveAll(c => c.Rank is > 1 and < 100);
        // A chosen branch takes precedence over its mutually exclusive sibling.
        var acceptedIds = choices.Where(c => c.Quest.Accepted).Select(c => c.Quest.Id).ToHashSet();
        choices.RemoveAll(c => !c.Quest.Accepted && acceptedIds.Any(id =>
            source[id].Row.QuestLock.Any(l => l.RowId == c.Quest.Id) ||
            source[c.Quest.Id].Row.QuestLock.Any(l => l.RowId == id)));
        var best = choices.OrderByDescending(c => c.Rank).ThenByDescending(c => c.Quest.Accepted)
            .ThenByDescending(c => c.Quest.CanOffer)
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
    private static int Series(Quest prior, Quest next, QuestSeries? series)
    {
        var a = prior.JournalGenre.ValueNullable?.JournalCategory.ValueNullable;
        var b = next.JournalGenre.ValueNullable?.JournalCategory.ValueNullable;
        var first = a?.JournalSection.RowId;
        var second = b?.JournalSection.RowId;
        var main = first is 0 or 1;
        var nextMain = second is 0 or 1;
        if (main && !nextMain) return 0;
        var chapter = series?.Order(prior.RowId, next.RowId) ?? 0;
        if (chapter != 0) return 100 + chapter;
        if (main && nextMain) return 90;

        // The script family is useful across chapter boundaries. Its numeric
        // suffix is not a quest ID and must never manufacture a link.
        static string Family(Quest q) => q.Id.ToString().TrimEnd("0123456789_".ToCharArray());
        var family = Family(prior);
        var sameFamily = family.Length > 0 && family == Family(next);
        var sameGenre = prior.JournalGenre.RowId != 0 && prior.JournalGenre.RowId == next.JournalGenre.RowId;
        var sameBook = a is { RowId: > 0 } category && category.RowId == b?.RowId;
        var handoff = prior.TargetEnd.RowId != 0 && prior.TargetEnd.RowId == next.IssuerStart.RowId;
        // An unlock can name both an unrelated gate and the actual previous
        // episode. Prefer the parent belonging to the new episode's family.
        if (!sameFamily && !main && next.PreviousQuest.Any(link => link.RowId != 0 &&
            link.RowId != prior.RowId && link.ValueNullable is { } other &&
            Family(other) == Family(next))) return 0;
        if (sameFamily)
        {
            // A shared hub may unlock several activities at once. An adjacent
            // script in the same family is stronger than unrelated unlocks.
            static int Episode(Quest q, string prefix)
            {
                var code = q.Id.ToString().AsSpan(prefix.Length);
                var end = code.IndexOf('_');
                return end > 0 && int.TryParse(code[..end], out var n) ? n : -1;
            }
            var episode = Episode(prior, family);
            if (sameGenre && episode >= 0 && Episode(next, family) == episode + 1) return 85;
            return sameGenre ? 80 : 70;
        }
        if (first is 4 or 5 && first == second && next.PreviousQuestJoin != 2 &&
            next.PreviousQuest.Count(link => link.RowId != 0) == 3 &&
            next.PreviousQuest.All(link => link.ValueNullable?.JournalGenre.ValueNullable?
                .JournalCategory.ValueNullable?.JournalSection.RowId == first)) return 45;
        if (nextMain) return 60;
        if (sameGenre) return 50;
        if (sameBook && (handoff || next.PreviousQuest.Count(link => link.RowId != 0) > 1)) return 40;
        if (first == 6 && second == 6 && next.PreviousQuest[0].RowId == prior.RowId) return 30;
        return 0;
    }
}
