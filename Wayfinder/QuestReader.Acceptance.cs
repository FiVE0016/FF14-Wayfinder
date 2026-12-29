using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// Sample only the small normal-quest ID/sequence list. No Excel reads,
// object enumeration or interaction until a single new quest is committed.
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
    internal uint Quest => Active ? 0x10000u | current.Id : 0;
    internal byte Stage => current.Stage;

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
        now - recent.Time is >= 0 and <= 2000 && recent.Title == QuestInteraction.Normalize(name);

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
        if (Active && (!retained || now - started > 180000)) End();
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
        var entry = new QuestEntry(watch.Quest, row.Name.ToString(), watch.Stage);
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
        return (entry, found ?? new(issuer, 0, "", area, position, GoalKind.Unknown, 0, "接取地点"));
    }
}
