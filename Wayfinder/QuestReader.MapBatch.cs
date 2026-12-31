using System.Numerics;

namespace Wayfinder;

// A plan always belongs to the character and issuing territory selected at
// the click. The local catalogue may change when the character travels.
internal sealed class MapSweep(ulong owner, ushort area)
{
    internal ulong Owner { get; } = owner;
    internal ushort Area { get; } = area;
    private readonly HashSet<uint> handled = [];
    private readonly HashSet<uint> attempted = [];
    private readonly HashSet<uint> failed = [];
    private readonly HashSet<uint> registered = [];
    internal int Completed => handled.Count - failed.Count;
    internal int Deferred => failed.Count;
    internal IReadOnlySet<uint> Handled => handled;
    internal bool SameOwner(ulong current) => Owner != 0 && current == Owner;

    internal QuestEntry[] Accepted(CatalogQuest[] rows, QuestEntry[] journal)
    {
        var ids = rows.Where(q => q.Territory == Area && !q.Completed).Select(q => q.Id).ToHashSet();
        return journal.Where(q => q.Sequence != 0 && (ids.Contains(q.Id) || registered.Contains(q.Id)) && !handled.Contains(q.Id))
            .DistinctBy(q => q.Id).ToArray();
    }

    internal void EndRound(IEnumerable<uint> entries, uint[] deferred)
    {
        foreach (var id in entries)
        {
            handled.Add(id);
            if (deferred.Contains(id))
            {
                registered.Add(id);
                failed.Add(id);
            }
        }
    }

    internal void Defer(uint id) { handled.Add(id); failed.Add(id); }
    // Re-open only this sweep's unfinished work. An absent catalogue entry
    // never counts as completion, and a completed repeatable stays handled.
    internal bool Revisit(CatalogQuest[] rows, QuestEntry[] journal, Func<uint, bool> completed)
    {
        var retry = false;
        foreach (var id in failed.ToArray())
        {
            if (completed(id))
            {
                failed.Remove(id);
                continue;
            }
            if (!journal.Any(item => item.Id == id && item.Sequence != 0) &&
                (registered.Contains(id) || !rows.Any(r => r.Id == id && r.Territory == Area &&
                    !r.Completed && r.CanOffer && !r.Accepted && r.Issuer != 0 &&
                    r.Position != default && Expedition.Valid(r.Position)))) continue;
            failed.Remove(id);
            handled.Remove(id);
            attempted.Remove(id);
            retry = true;
        }
        return retry;
    }
    internal bool TryOffer(uint id) => !handled.Contains(id) && attempted.Add(id);

    internal CatalogQuest? Next(CatalogQuest[] rows, QuestEntry[] journal, Vector3 player, ushort current)
    {
        // Re-evaluate prerequisites after every round, including newly
        // unlocked follow-ups. Never pick up a completed repeatable again.
        return rows.Where(q => q.Territory == Area && Area != 0 && q.CanOffer && !q.Accepted &&
                !q.Completed && !handled.Contains(q.Id) && !registered.Contains(q.Id) && !attempted.Contains(q.Id) &&
                !journal.Any(j => j.Id == q.Id) && q.Issuer != 0 && q.Position != default && Expedition.Valid(q.Position))
            .OrderBy(q => current == Area ? Vector3.DistanceSquared(player, q.Position) : 0)
            .ThenBy(q => q.Level).ThenBy(q => q.Id).FirstOrDefault();
    }
}

internal enum OfferAction { Waiting, Advanced, Selected, Accepted, Conflict }

// No callback may be submitted twice while the offer or menu is being
// retired. A name match never overrules a conflicting native event.
internal sealed class OfferSession(CatalogQuest entry, Objective issuer, long now)
{
    internal CatalogQuest Quest { get; } = entry;
    internal Objective Issuer { get; } = issuer;
    internal long LastAction { get; private set; } = now;
    internal bool Submitted { get; private set; }
    internal bool Selected { get; private set; }
    internal bool Yielded { get; private set; }

    // Preserve the request receipt if a different menu appears. From this
    // point on, only the quest journal can authorize starting this quest.
    internal void Yield()
    {
        Yielded = true;
        candidate = default;
    }

    private int lastPage;
    private (string Name, int Hash) candidate;
    private long since;
    internal bool Matches(string title, uint native) =>
        (native == 0 || native == Quest.Id) && QuestInteraction.SameTitle(title, Quest.Name);
    internal bool Ready(string kind, int hash, long tick)
    {
        if (Yielded || Submitted || kind == "menu" && Selected || kind == "talk" && hash == lastPage) return false;
        if (candidate != (kind, hash)) { since = tick; candidate = (kind, hash); return false; }
        return tick - since >= 450 && tick - LastAction >= 600;
    }
    internal OfferAction Sent(OfferAction action, int hash, long tick)
    {
        LastAction = tick;
        candidate = default;
        if (action == OfferAction.Accepted) Submitted = true;
        if (action == OfferAction.Selected) Selected = true;
        if (action == OfferAction.Advanced) lastPage = hash;
        return action;
    }
}
