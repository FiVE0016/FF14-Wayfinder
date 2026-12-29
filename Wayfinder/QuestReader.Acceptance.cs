using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// QuestOffer and QuestAccepted can be separated by an entire conversation.
// Stage zero is local to the offer and never inserted into the journal.
internal sealed class AcceptanceWatch
{
    internal readonly record struct Slot(ushort Id, byte Stage);
    private readonly Dictionary<ushort, long> lastSeen = [];
    private (ulong Owner, ushort Area) scope;
    private long sampled, started, idle;
    private (string Title, long Time)? offer;
    private Slot current;
    internal bool Watching => scope.Owner != 0;
    internal bool Active => current.Id != 0;
    internal bool Introducing => Active && current.Stage == 0;
    internal void ClearOffer() => offer = null;
    internal string RecentTitle(long now) => offer is { } o && now - o.Time is >= 0 and <= 10000 ? o.Title : "";
    internal bool Introduce(uint quest, long now)
    {
        if (!Watching || Active || quest is <= 0x10000 or > 0x1FFFF ||
            lastSeen.TryGetValue((ushort)quest, out var seen) && now - seen <= 2000) return false;
        current = new((ushort)quest, 0);
        started = now;
        idle = 0;
        return true;
    }
    internal uint Quest => Active ? 0x10000u | current.Id : 0;
    internal byte Stage => current.Stage;

    internal static uint EventQuest(uint a, uint b)
    {
        static bool QuestId(uint id) => id is > 0x10000 and <= 0x1FFFF;
        if (QuestId(a) && QuestId(b) && a != b) return uint.MaxValue;
        return QuestId(a) ? a : QuestId(b) ? b : 0;
    }

    internal void Reset()
    {
        lastSeen.Clear();
        scope = default;
        sampled = 0;
        End();
    }

    internal void End()
    {
        current = default;
        offer = null;
        started = idle = 0;
    }

    internal void Offer(string title, long now)
    {
        if (Watching && title.Length > 0) offer = (title, now);
    }

    internal bool Matched(string name, long now) => offer is { } recent &&
        now - recent.Time is >= 0 and <= 2000 && QuestInteraction.SameTitle(recent.Title, name);

    internal bool Observe(ulong owner, ushort area, ReadOnlySpan<Slot> slots, long now)
    {
        if (owner == 0 || area == 0) { Reset(); return false; }
        var baseline = scope != (owner, area) || now - sampled is < 0 or > 2000;
        scope = (owner, area);
        sampled = now;
        if (baseline) lastSeen.Clear();
        var count = 0;
        var fresh = default(Slot);
        var retained = false;
        foreach (var slot in slots)
        {
            if (slot.Id == 0 || slot.Stage == 0) continue;
            if (slot == current) retained = true;
            // A brief empty slot or zero sequence during journal refresh
            // must not turn a previously tracked quest into an acceptance.
            if (!lastSeen.TryGetValue(slot.Id, out var seen) || now - seen > 2000)
            { fresh = slot; count++; }
            lastSeen[slot.Id] = now;
        }
        if (baseline || count > 1)
        {
            End();
            return false;
        }
        if (count == 1)
        {
            current = fresh;
            started = now;
            idle = 0;
            return true;
        }
        if (Active && (!Introducing && !retained || now - started > 180000)) End();
        return false;
    }

    // Allow short gaps during a UI handoff but never perform input in a gap.
    internal bool Occupied(bool inEvent, long now)
    {
        if (!Active) return false;
        if (idle != 0 && now - idle > 1200) { End(); return false; }
        if (inEvent) { idle = 0; return true; }
        if (idle == 0) idle = now;
        return false;
    }

    internal bool ClosingOffer(long now) => Active && now - started is >= 0 and <= 1500;
}

internal sealed unsafe partial class QuestReader
{
    internal static bool ObserveAcceptance(AcceptanceWatch watch, ulong owner, ushort area, long now)
    {
        var manager = QuestManager.Instance();
        if (manager == null) { watch.Reset(); return false; }
        var journal = manager->NormalQuests;
        Span<AcceptanceWatch.Slot> slots = stackalloc AcceptanceWatch.Slot[journal.Length];
        var i = 0;
        foreach (ref readonly var entry in journal) slots[i++] = new(entry.QuestId, entry.Sequence);
        return watch.Observe(owner, area, slots, now);
    }

    internal (QuestEntry Quest, Objective Issuer)? Accepted(AcceptanceWatch watch, ushort area, Vector3 position)
    {
        if (!watch.Active || !Valid(position) ||
            data.GetExcelSheet<Quest>().GetRowOrDefault(watch.Quest) is not { } row) return null;
        return (new QuestEntry(watch.Quest, row.Name.ToString(), watch.Stage), Issuer(row, area, position));
    }

    private Dictionary<string, List<uint>>? byTitle;
    private readonly Dictionary<uint, List<uint>> byIssuer = [];
    internal (QuestEntry Quest, Objective Issuer)? Introduction(uint native, string title, ushort area, Vector3 position, string speaker)
    {
        if (!Valid(position) || native == uint.MaxValue) return null;
        var quests = data.GetExcelSheet<Quest>();
        var key = QuestInteraction.DisplayTitle(title);
        if (native == 0 && key.Length == 0 && speaker.Length == 0) return null;
        if (native == 0 && byTitle == null)
        {
            var index = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
            foreach (var q in quests)
            {
                if (q.RowId is <= 0x10000 or > 0x1FFFF || q.Name.IsEmpty) continue;
                var label = QuestInteraction.DisplayTitle(q.Name.ToString());
                if (!index.TryGetValue(label, out var list)) index[label] = list = [];
                list.Add(q.RowId);
                var id = q.IssuerStart.RowId;
                if (id == 0) continue;
                if (!byIssuer.TryGetValue(id, out var sources)) byIssuer[id] = sources = [];
                sources.Add(q.RowId);
            }
            byTitle = index;
        }
        List<uint>? candidates = native != 0 ? [native] : byTitle!.GetValueOrDefault(key);
        // An instant accept can hide the window before its title node is filled.
        // Only use this path for a captured JournalAccept and a single live
        // issuer matching the current speaker, never for an ordinary Talk.
        if (native == 0 && key.Length == 0)
        {
            foreach (var obj in objects)
            {
                if (obj.ObjectKind != ObjectKind.EventNpc || obj.Name.TextValue != speaker ||
                    Vector3.DistanceSquared(position, obj.Position) > 3.5f * 3.5f ||
                    !byIssuer.TryGetValue(obj.BaseId, out var nearby)) continue;
                if (candidates != null) return null;
                candidates = nearby;
            }
        }
        if (candidates == null) return null;
        (QuestEntry, Objective)? result = null;
        foreach (var id in candidates)
        {
            if (quests.GetRowOrDefault(id) is not { } row || row.Name.IsEmpty ||
                key.Length != 0 && !QuestInteraction.SameTitle(row.Name.ToString(), key) ||
                !row.IsRepeatable && Completed(id)) continue;
            var issuer = Issuer(row, area, position);
            if (native == 0 && key.Length == 0 && (issuer.ObjectId == 0 || issuer.Name != speaker)) continue;
            if (issuer.ObjectId == 0)
            {
                var level = data.GetExcelSheet<Level>().GetRowOrDefault(row.IssuerLocation.RowId);
                if (level is not {} point || point.Territory.RowId != area ||
                    Vector3.DistanceSquared(position, new(point.X, point.Y, point.Z)) > 100)
                {
                    if (native == 0) continue;
                }
                var name = data.GetExcelSheet<ENpcResident>().GetRowOrDefault(row.IssuerStart.RowId)?.Singular.ToString();
                if (!string.IsNullOrWhiteSpace(name)) issuer = issuer with { Name = name };
            }
            if (result != null) return null;
            result = (new(id, row.Name.ToString(), 0), issuer);
        }
        return result;
    }

    private Objective Issuer(Quest row, ushort area, Vector3 position)
    {
        var issuer = row.IssuerStart.RowId;
        Objective? found = null;
        if (issuer != 0)
        {
            foreach (var actor in objects)
            {
                if (actor.BaseId != issuer || actor.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                    actor.Address == 0 || actor.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj) ||
                    !Valid(actor.Position) || Vector3.DistanceSquared(actor.Position, position) > 3.5f * 3.5f) continue;
                if (found != null) { found = null; break; }
                var kind = actor.ObjectKind == ObjectKind.EventNpc ? GoalKind.Talk : GoalKind.Interact;
                found = new(issuer, actor.GameObjectId, actor.Name.TextValue, area, actor.Position, kind, 100, "接取人");
            }
        }
        // The issuer may disappear as the cutscene begins. This position is
        // only a distance bound; it has no target, handler or navigation role.
        return found ?? new(issuer, 0, "", area, position, GoalKind.Unknown, 0, "接取地点");
    }
}
