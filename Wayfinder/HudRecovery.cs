namespace Wayfinder;

// Instance and Root are identity tokens only. No pointer from an earlier
// sample is dereferenced. A new addon with the same name is a different unit.
internal readonly record struct HudOwner(ulong Character, uint Territory, uint Job, nint Manager);
internal readonly record struct HudKey(string Name, ushort Id, nint Instance, nint Root, ushort Parent, ushort Host);
internal readonly record struct HudSample(HudKey Key, byte Blocks, bool Ignored, bool Permitted);
internal enum HudPhase { Clear, Occupied, Pause, Reset }
internal enum HudDecision { None, Armed, Candidate, Restore }

// Only a group of previously usable HUD units that acquired one common
// layer during a witnessed event may qualify. A timer never creates proof.
internal sealed class HudRecovery
{
    internal static readonly string[] Names =
    [
        "_ActionBar", "_ActionBar01", "_ActionBar02", "_ActionBar03", "_ActionBar04",
        "_ActionBar05", "_ActionBar06", "_ActionBar07", "_ActionBar08", "_ActionBar09",
        "_ActionCross", "_ActionDoubleCrossL", "_ActionDoubleCrossR", "_ActionContents",
        "_NaviMap", "_MainCommand", "_ParameterWidget", "_ToDoList", "_BagWidget", "_Money",
        "_StatusCustom0", "_StatusCustom1", "_StatusCustom2", "_StatusCustom3", "_Exp",
        "_Notification", "_AllianceList1", "_AllianceList2", "_ContentGauge", "_LimitBreak", "ScenarioTree"
    ];
    private readonly HudKey[] group = new HudKey[Names.Length];
    private int count, stableSamples;
    private HudOwner owner;
    private long last, baseline, armedAt, lastClear, episode, settling, lastOccupied;
    private bool locked, witnessed;
    internal ReadOnlySpan<HudKey> Targets => group.AsSpan(0, count);
    internal bool Armed => armedAt != 0;
    internal bool Tracking => episode != 0;
    internal void Reset()
    {
        count = stableSamples = 0;
        owner = default;
        last = baseline = armedAt = lastClear = episode = settling = lastOccupied = 0;
        locked = witnessed = false;
    }

    private static bool Enough(ReadOnlySpan<HudSample> units)
    {
        var bars = 0;
        var anchors = 0;
        foreach (var item in units)
        {
            var key = item.Key;
            if (key.Id == 0 || key.Instance == 0 || key.Root == 0 || !Names.Contains(key.Name)) return false;
            if (key.Name.StartsWith("_ActionBar", StringComparison.Ordinal) || key.Name == "_ActionCross") bars++;
            if (key.Name is "_NaviMap" or "_MainCommand" or "_ParameterWidget" or "_ToDoList" or "_BagWidget")
                anchors++;
        }
        return bars > 0 && anchors >= 2 && units.Length >= 4;
    }

    private bool Matches(ReadOnlySpan<HudSample> units)
    {
        if (count == 0 || units.Length < count) return false;
        foreach (var key in Targets)
        {
            var found = false;
            foreach (var sample in units)
                if (sample.Key == key) { found = true; break; }
            if (!found) return false;
        }
        return true;
    }

    private HudDecision Forget()
    {
        Reset();
        return HudDecision.None;
    }

    internal HudDecision Observe(long now, HudOwner current, HudPhase phase, ReadOnlySpan<HudSample> units)
    {
        if (phase == HudPhase.Reset || current.Character == 0 || current.Territory == 0 ||
            current.Job == 0 || current.Manager == 0 || units.Length > group.Length) return Forget();
        if (current != owner || last != 0 && (now <= last || now - last > 1250)) Reset();
        last = now;
        owner = current;
        if (Tracking && (now - episode > 600_000 || now - lastOccupied > 60_000)) return Forget();
        bool healthy = true, single = true, anyBlocked = false;
        for (var i = 0; i < units.Length; ++i)
        {
            ref readonly var s = ref units[i];
            if (s.Blocks > 1) return Forget();
            for (int j = 0; j < i; j++)
                if (units[j].Key.Id == s.Key.Id || units[j].Key.Name == s.Key.Name ||
                    units[j].Key.Instance == s.Key.Instance) return Forget();
            healthy &= s.Blocks == 0 && !s.Ignored && s.Permitted;
            anyBlocked |= s.Blocks != 0;
            single &= s.Blocks == 1 && s.Ignored && (phase != HudPhase.Clear || s.Permitted);
        }

        if (phase == HudPhase.Pause)
        {
            settling = stableSamples = 0;
            if (!Armed || !Tracking && now - lastClear > 1250 || !Matches(units)) return Forget();
            // If the old layer vanished under a different window, a later
            // lock must not inherit its proof, even for an identical group.
            if (witnessed ? !single : anyBlocked || locked) return Forget();
            return HudDecision.None;
        }

        if (phase == HudPhase.Occupied)
        {
            if (!Armed || !Tracking && now - lastClear > 1250) return Forget();
            if (!Tracking) episode = now;
            lastOccupied = now;
            settling = stableSamples = 0;
            if (!Matches(units)) return Forget();
            if (single)
            {
                witnessed |= locked;
                locked = true;
            }
            else if (locked || anyBlocked) return Forget();
            return HudDecision.None;
        }
        if (healthy)
        {
            if (!Enough(units)) return Forget();
            if (Tracking || baseline == 0 || count != units.Length || !Matches(units))
            {
                Reset();
                owner = current;
                last = baseline = now;
                count = units.Length;
                for (var i = 0; i < count; ++i) group[i] = units[i].Key;
            }
            lastClear = now;
            if (!Armed && now - baseline >= 1500)
            {
                armedAt = now;
                return HudDecision.Armed;
            }
            return HudDecision.None;
        }
        if (!witnessed || !single || !Matches(units)) return Forget();
        if (settling == 0)
        {
            settling = now;
            stableSamples = 1;
            return HudDecision.Candidate;
        }
        if (++stableSamples < 20 || now - settling < 8000) return HudDecision.None;
        // Consume the episode before attempting any mutation, including an
        // aborted preflight or a rollback. Only a new healthy cycle re-arms.
        locked = witnessed = false;
        baseline = armedAt = lastClear = episode = settling = lastOccupied = 0;
        return HudDecision.Restore;
    }

    internal bool Confirm(HudOwner current, HudPhase phase, ReadOnlySpan<HudSample> fresh)
    {
        if (phase != HudPhase.Clear || owner != current || !Matches(fresh)) return false;
        foreach (var item in fresh)
            if (item.Blocks != 1 || !item.Ignored || !item.Permitted) return false;
        return true;
    }
}

internal interface IHudAccess
{
    bool Ready(HudKey key);
    bool Release(HudKey key);
    bool Usable(HudKey key);
    void Undo(HudKey key);
}

internal static class HudRepair
{
    // All operations run synchronously in one framework update. Never invoke
    // game actions or window callbacks between validation and readback.
    internal static bool Apply<T>(ReadOnlySpan<HudKey> targets, T access) where T : IHudAccess
    {
        if (targets.IsEmpty) return false;
        foreach (var key in targets)
            if (!access.Ready(key)) return false;
        int changed = 0;
        bool success = false;
        try
        {
            foreach (var key in targets)
            {
                if (!access.Release(key)) return false;
                changed++;
            }
            foreach (var key in targets)
                if (!access.Usable(key)) return false;
            success = true;
            return true;
        }
        finally
        {
            if (!success)
                while (changed > 0) access.Undo(targets[--changed]);
        }
    }
}
