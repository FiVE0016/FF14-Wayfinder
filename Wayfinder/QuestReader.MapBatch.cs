using System.Numerics;

namespace Wayfinder;

// A negative result belongs to this character/profile and this quest. A
// permanent marker is not new evidence. Re-arm on a real marker transition
// or a journal change, never on the retry timer alone.
internal sealed class OfferReviews
{
    private readonly Dictionary<uint, (string Reason, bool Absent)> rejected = [];
    internal void Clear() => rejected.Clear();
    internal void Record(uint id, string reason) => rejected[id] = (reason, false);

    internal CatalogQuest Apply(CatalogQuest item, uint icon, bool fieldVisible = true)
    {
        if (!rejected.TryGetValue(item.Id, out var prior)) return item;
        if (item.Completed || item.Accepted || fieldVisible && prior.Absent && item.CanOffer)
        {
            rejected.Remove(item.Id);
            return item;
        }
        if (fieldVisible && (icon != item.AvailableIcon || icon == 0)) rejected[item.Id] = (prior.Reason, true);
        return item.OfferCandidate ? item with { CanOffer = false, PendingOffer = true, Reason = prior.Reason } : item;
    }
}

// A plan always belongs to the character and issuing territory selected at
// the click. The local catalogue may change when the character travels.
internal sealed class MapSweep(ulong owner, ushort area)
{
    internal ulong Owner { get; } = owner;
    internal ushort Area { get; } = area;
    private readonly HashSet<uint> handled = [];
    private readonly HashSet<uint> attempted = [];
    private readonly HashSet<uint> failed = [];
    private readonly HashSet<uint> shelved = [];
    internal void Shelve(uint quest) => shelved.Add(quest);
    internal bool CanRetry => failed.Any(id => !shelved.Contains(id));
    private readonly HashSet<uint> registered = [];
    private readonly HashSet<uint> confirmed = [];
    internal void Remember(CatalogQuest[] rows)
    {
        confirmed.Clear();
        foreach (var q in rows)
            if (q.Territory == Area && q.CanOffer && !q.Completed && !q.Accepted) confirmed.Add(q.Id);
    }
    // A missing offer is not a failed accepted quest. Let the next snapshot
    // pick it up only if confirmed again, or if it reached the journal.
    internal void Withdraw(uint id)
    {
        if (registered.Contains(id)) return;
        confirmed.Remove(id);
        retries.Remove(id);
        failed.Remove(id);
        handled.Remove(id);
        attempted.Remove(id);
    }
    private readonly Dictionary<uint, (int Count, long Until, byte Stage)> retries = [];
    internal int Completed => handled.Count - failed.Count;
    internal int Deferred => failed.Count;
    internal int Attempts(uint id) => retries.GetValueOrDefault(id).Count;
    internal IReadOnlySet<uint> Handled => handled;
    internal bool SameOwner(ulong current) => Owner != 0 && current == Owner;

    internal QuestEntry[] Accepted(CatalogQuest[] rows, QuestEntry[] journal)
    {
        var ids = rows.Where(q => q.Territory == Area && !q.Completed).Select(q => q.Id).ToHashSet();
        return journal.Where(q => q.Sequence != 0 && (ids.Contains(q.Id) || registered.Contains(q.Id)) && !handled.Contains(q.Id))
            .DistinctBy(q => q.Id).ToArray();
    }

    internal void EndRound(IEnumerable<uint> entries, uint[] deferred, long now = 0, QuestEntry[]? journal = null)
    {
        foreach (var id in entries)
        {
            handled.Add(id);
            if (deferred.Contains(id))
            {
                registered.Add(id);
                Defer(id, now, journal?.FirstOrDefault(q => q.Id == id)?.Sequence ?? 0);
            }
            else retries.Remove(id);
        }
    }

    // A late registration or a new stage may resume immediately. Otherwise
    // give other work a turn, even if the same issuer is still the closest.
    internal int Defer(uint id, long now, byte stage = 0, bool receipt = false)
    {
        handled.Add(id);
        failed.Add(id);
        if (receipt) registered.Add(id);
        var previous = retries.GetValueOrDefault(id);
        var count = previous.Stage == stage ? previous.Count + 1 : 1;
        var delay = AcceptedBatch.RetryDelay(count);
        retries[id] = (count, now + delay, stage);
        return delay;
    }
    // Re-open only this sweep's unfinished work. An absent catalogue entry
    // never counts as completion, and a completed repeatable stays handled.
    internal bool Revisit(CatalogQuest[] rows, QuestEntry[] journal, Func<uint, bool> completed, long now = 0,
        ushort current = 0)
    {
        var retry = false;
        foreach (var id in failed.ToArray())
        {
            if (completed(id))
            {
                failed.Remove(id);
                retries.Remove(id);
                continue;
            }
            if (shelved.Contains(id)) continue;
            var stage = journal.FirstOrDefault(item => item.Id == id)?.Sequence ?? 0;
            if (stage == 0 && !registered.Contains(id) && current == Area &&
                rows.Any(q => q.Id == id && !q.CanOffer && !q.Accepted))
            {
                Withdraw(id);
                continue;
            }
            if (retries.TryGetValue(id, out var wait) && stage == wait.Stage && now < wait.Until) continue;
            if (stage == 0 &&
                (registered.Contains(id) || !rows.Any(r => r.Id == id && r.Territory == Area &&
                    !r.Completed && (r.CanOffer || current != Area && r.PendingOffer && confirmed.Contains(id)) &&
                    !r.Accepted && r.Issuer != 0 &&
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
        return rows.Where(q => q.Territory == Area && Area != 0 &&
                (q.CanOffer || current != Area && q.PendingOffer && confirmed.Contains(q.Id)) && !q.Accepted &&
                !q.Completed && !handled.Contains(q.Id) && !registered.Contains(q.Id) && !attempted.Contains(q.Id) &&
                !journal.Any(j => j.Id == q.Id) && q.Issuer != 0 && q.Position != default && Expedition.Valid(q.Position))
            .OrderBy(q => current == Area ? Vector3.DistanceSquared(player, q.Position) : 0)
            .ThenBy(q => q.Level).ThenBy(q => q.Id).FirstOrDefault();
    }
}

internal enum OfferAction { Waiting, Advanced, Selected, Accepted, Conflict }

// No callback may be submitted twice while the offer or menu is being
// retired. A name match never overrules a conflicting native event.
internal sealed class OfferSession(CatalogQuest entry, Objective issuer, long now, CatalogQuest[]? rows = null)
{
    internal QuestInteraction.OfferWindows? ServiceWindows { get; set; }
    internal CatalogQuest Quest { get; } = entry;
    internal Objective Issuer { get; } = issuer;
    internal long LastAction { get; private set; } = now;
    internal bool Submitted { get; private set; }
    internal bool UseRowEvent { get; init; }
    internal bool Selected { get; private set; }
    internal bool Yielded { get; private set; }
    internal string Reason { get; private set; } = "等待发放人响应";
    internal string Window { get; private set; } = "无";
    internal string Menu { get; private set; } = "";
    internal bool Reading { get; private set; }
    private int? negativeMenu;
    private long negativeSince;
    internal bool NegativeList { get; private set; }
    internal void CheckMenu(OfferMenu? menu, string reason, long now)
    {
        // Menus can start empty or grey while the game loads the real rows.
        // Never carry a disabled row forward across a selection or a redraw.
        NegativeList = false;
        if (Selected || Submitted || menu == null ||
            reason is not (OfferMenu.DisabledRow or OfferMenu.MissingTitle) ||
            menu.Labels.Length == 0 || menu.Labels.Any(s => OfferMenu.Title(s).Length == 0))
        {
            negativeMenu = null;
            return;
        }
        if (negativeMenu != menu.Hash)
        {
            negativeMenu = menu.Hash;
            negativeSince = now;
            return;
        }
        NegativeList = now - negativeSince >= 600;
    }
    private int? menuHash;
    private string summary = "";
    internal string MenuSummary(OfferMenu menu)
    {
        if (menuHash == menu.Hash) return summary;
        menuHash = menu.Hash;
        var peers = rows?.Where(q => q.Issuer == Quest.Issuer).ToArray() ?? [Quest];
        return summary = menu.Describe(peers);
    }
    private int? report;
    private long lastSample = now, stalled;
    internal long WaitingMs => stalled;
    internal string Phase => Submitted ? "等待接取登记" : Yielded ? "复核接取对象" :
        Selected ? "等待接取窗口" : "核对发放人菜单";

    internal OfferAction Wait(string reason, string window = "无", string menu = "", bool conflict = false, bool reading = false)
    {
        Reason = reason;
        Window = window;
        Menu = menu;
        if (window is not ("SelectIconString" or "SelectString"))
        {
            NegativeList = false;
            negativeMenu = null;
        }
        Reading = reading;
        return conflict ? OfferAction.Conflict : OfferAction.Waiting;
    }

    internal bool ReportChanged()
    {
        var key = HashCode.Combine(Reason, Window, Menu, Selected, Submitted, Yielded);
        if (report == key) return false;
        report = key;
        return true;
    }

    // An open window is not progress. Exclude playback, reading time, manual
    // input and gaps in framework updates, without giving a stale menu a
    // fresh deadline on every frame.
    internal bool Stalled(long tick, bool suspended)
    {
        var elapsed = tick - lastSample;
        lastSample = tick;
        if (suspended) return false;
        if (elapsed is > 0 and <= 1500) stalled += elapsed;
        return stalled >= (Submitted ? 30000 : 12000);
    }

    // Preserve the request receipt if a different menu appears. From this
    // point on, only the quest journal can authorize starting this quest.
    internal void Yield()
    {
        Yielded = true;
        Reading = false;
        candidate = default;
    }

    private int lastPage;
    private (string Name, int Hash) candidate;
    private long since;
    internal bool Matches(string title, uint native) =>
        (native == 0 || native == Quest.Id) && OfferMenu.Title(title) is { Length: > 0 } display &&
        display == OfferMenu.Title(Quest.Name);
    internal bool Ready(string kind, int hash, long tick)
    {
        if (Yielded || Submitted || kind == "menu" && Selected || kind == "talk" && hash == lastPage) return false;
        if (candidate != (kind, hash)) { since = tick; candidate = (kind, hash); return false; }
        return tick - since >= 450 && tick - LastAction >= 600;
    }
    internal OfferAction Sent(OfferAction action, int hash, long tick)
    {
        NegativeList = false;
        negativeMenu = null;
        LastAction = lastSample = tick;
        stalled = 0;
        candidate = default;
        if (action == OfferAction.Accepted) Submitted = true;
        if (action == OfferAction.Selected) Selected = true;
        if (action == OfferAction.Advanced) lastPage = hash;
        return action;
    }
}
