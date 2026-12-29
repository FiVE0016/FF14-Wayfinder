using Lumina.Excel.Sheets;

namespace Wayfinder;

internal readonly record struct DutyOption(uint Group, uint Finder, uint Instance, string Label, string Duty);

// OpenContent maps the displayed candidate (often not the duty name) to a
// finder row. The unlock service takes the underlying instance, not that row.
internal sealed class DutyUnlockCatalog
{
    private readonly List<DutyOption> choices = [];
    private readonly Dictionary<uint, DutyOption[]> events = [];

    internal DutyUnlockCatalog(IEnumerable<OpenContent> rows, Func<uint, InstanceContent?> instance)
    {
        foreach (var row in rows)
        foreach (var choice in row.OpenContentData)
        {
            if (choice.Content.RowId == 0 || choice.CandidateName.RowId == 0 ||
                choice.Content.ValueNullable is not { } finder || choice.CandidateName.ValueNullable is not { } title ||
                finder.Content.RowType != typeof(InstanceContent) || finder.Content.RowId == 0 ||
                instance(finder.Content.RowId) is not { } check || check.ContentFinderCondition.RowId != finder.RowId)
                continue;
            var label = QuestInteraction.Normalize(title.Name.ToString());
            var duty = QuestInteraction.Normalize(finder.Name.ToString());
            if (label.Length > 0 && duty.Length > 0)
                choices.Add(new(row.RowId, finder.RowId, check.RowId, label, duty));
        }
    }

    // Numeric arguments are shared by effects, sounds, actors and content.
    // Match only typed operands. Older events reference instance IDs directly.
    internal DutyOption[] For(CustomTalk script)
    {
        if (events.TryGetValue(script.RowId, out var cached)) return cached;
        HashSet<uint> finders = [], instances = [];
        foreach (var instruction in script.Script)
        {
            var name = instruction.ScriptInstruction.ToString();
            var id = instruction.ScriptArg;
            if (id == 0) continue;
            if (name.StartsWith("INSTANCECONTENT", StringComparison.Ordinal) &&
                uint.TryParse(name.AsSpan("INSTANCECONTENT".Length), out _)) instances.Add(id);
            else if (name.StartsWith("CFC_", StringComparison.Ordinal) ||
                name.StartsWith("CFC", StringComparison.Ordinal) && uint.TryParse(name.AsSpan(3), out _) ||
                name.StartsWith("ID_RAID_", StringComparison.Ordinal) ||
                name.StartsWith("ID_BATTLE_", StringComparison.Ordinal) ||
                name.StartsWith("ID_WEAPON_", StringComparison.Ordinal) ||
                name.StartsWith("ID_VVD", StringComparison.Ordinal)) finders.Add(id);
        }
        var result = choices.Where(c => finders.Contains(c.Finder) || instances.Contains(c.Instance)).ToArray();
        if (result.Any(c => c.Group != result[0].Group)) result = [];
        return events[script.RowId] = result;
    }

    internal static int Pick(DutyOption[] options, string[] labels, uint disabled,
        Func<uint, bool?> unlocked, out DutyOption chosen)
    {
        chosen = default;
        if (labels.Length is < 1 or > 32) return -1;
        for (var i = 0; i < labels.Length; i++)
        {
            if ((disabled & (1u << i)) != 0 || string.IsNullOrWhiteSpace(labels[i])) continue;
            var index = Array.FindIndex(options, item => item.Label == labels[i]);
            if (index < 0 || Array.FindLastIndex(options, item => item.Label == labels[i]) != index ||
                Array.IndexOf(labels, labels[i]) != Array.LastIndexOf(labels, labels[i])) continue;
            var item = options[index];
            if (item.Instance == 0 || unlocked(item.Instance) != false) continue;
            chosen = item;
            return i;
        }
        return -1;
    }
}

// This state survives the end of Talk. It never owns a pointer or a route.
// Another interaction is allowed only after the client acknowledges this
// exact instance and another unclaimed option was visible in our menu.
internal sealed class DutyUnlockRun
{
    internal readonly record struct Key(ulong Player, uint Area, ulong Actor, uint Base, uint Event);
    internal Key Owner { get; private set; }
    internal DutyOption Pending { get; private set; }
    internal bool Active => Owner != default;
    internal bool Confirmed { get; set; }
    internal bool More { get; private set; }
    private readonly HashSet<uint> attempted = [];
    private (Key Owner, uint Instance, int Hash)? candidate;
    private long since, submitted, acknowledged, left;

    internal void Reset()
    {
        Owner = default;
        Pending = default;
        candidate = null;
        More = Confirmed = false;
        since = submitted = acknowledged = left = 0;
        attempted.Clear();
    }

    internal void Pause() => candidate = null;
    internal bool Sent(uint instance) => attempted.Contains(instance);
    internal bool Stable(Key key, uint instance, int hash, long now)
    {
        if (candidate != (key, instance, hash))
        {
            candidate = (key, instance, hash);
            since = now;
            return false;
        }
        return now - since >= 850 && (submitted == 0 || now - submitted >= 1000);
    }

    internal bool Begin(Key key, DutyOption duty, bool more, long now)
    {
        if (key == default || duty.Instance == 0 || Pending != default || Active && key != Owner ||
            !attempted.Add(duty.Instance)) return false;
        Owner = key;
        Pending = duty;
        More = more;
        Confirmed = false;
        submitted = now;
        acknowledged = left = 0;
        Pause();
        return true;
    }

    internal bool Observe(uint instance, bool? unlocked, long now)
    {
        if (instance == 0 || Pending.Instance != instance || unlocked != true) return false;
        Pending = default;
        acknowledged = now;
        Pause();
        return true;
    }

    internal bool Expired(long now) => Active &&
        (Pending != default ? now - submitted > 180000 : now - acknowledged > 20000);

    internal bool Reopen(bool inEvent, long now)
    {
        if (inEvent || !More || Pending != default || acknowledged == 0)
        { left = 0; return false; }
        if (left == 0) left = now;
        if (now - left < 950 || Expired(now)) return false;
        More = false;
        return true;
    }
}
