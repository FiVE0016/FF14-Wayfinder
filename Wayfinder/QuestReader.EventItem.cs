using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Literal CN instructions and sheet macros share the same grammar.
    // Keep typed references distinct from literal names and from each other.
    private static (uint Use, uint Collect) TaskItem(Quest row, int slot, uint target,
        Func<string, ExcelSheet<RawRow>> script, HashSet<uint>? targets = null, string? name = null,
        ExcelSheet<EventItem>? items = null)
    {
        var label = $"TEXT_{row.Id}_TODO_{slot:00}";
        try
        {
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return default;
            ReadOnlySeString? text = null;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                if (text.HasValue) return default;
                text = line.ReadStringColumn(1);
            }
            if (!text.HasValue || text.Value.PayloadCount is 0 or > 16) return default;
            const string marker = "\uFFFC";
            static string Token(uint id) => $"\uFFFC{id}\uFFFC";
            HashSet<uint> typed = [];
            var body = "";
            foreach (var p in text.Value.AsSpan())
            {
                if (p.Type == ReadOnlySePayloadType.Text)
                {
                    var part = p.ToString();
                    if (part.Contains(marker, StringComparison.Ordinal)) return default;
                    body += part;
                    continue;
                }
                if (p.Type != ReadOnlySePayloadType.Macro) return default;
                if (p.MacroCode == MacroCode.NewLine) { body += " "; continue; }
                if (p.MacroCode != MacroCode.Sheet || p.ExpressionCount != 3 ||
                    !p.TryGetExpression(out var a, out var b, out var c) || !a.TryGetString(out var sheet) ||
                    !ReadSheetId(b, out var id) || !c.TryGetUInt(out var column) || column != 0) return default;
                if (sheet.ToString() == "EventItem")
                {
                    if (id is < 2000000 or >= 3000000 || !typed.Add(id)) return default;
                    body += Token(id);
                    continue;
                }
                if (target == 0 || id != target && targets?.Contains(id) != true ||
                    (target < 2000000 ? sheet.ToString() != "ENpcResident" : sheet.ToString() is not ("EObj" or "EObjName")))
                    return default;
                name = marker;
                body += marker;
            }
            List<(uint Id, string Text)> candidates = [];
            foreach (var p in row.QuestParams)
            {
                if (!ItemKey(p.ScriptInstruction.ToString()) || p.ScriptArg is < 2000000 or >= 3000000) continue;
                if (target == 0)
                {
                    if (body == $"寻找{Token(p.ScriptArg)}") candidates.Add((p.ScriptArg, ""));
                    continue;
                }
                if (items?.GetRowOrDefault(p.ScriptArg) is not { } key || key.Quest.RowId != row.RowId ||
                    key.Singular.IsEmpty || key.StackSize == 0) continue;
                candidates.Add((p.ScriptArg, typed.Contains(p.ScriptArg) ? Token(p.ScriptArg) : key.Singular.ToString()));
            }
            if (target == 0) return candidates.Count == 1 ? (candidates[0].Id, 0u) : default;
            if (string.IsNullOrWhiteSpace(name)) return default;

            // A CN text macro can borrow another quest's item for its display
            // name. Only a single explicit target and a single use instruction
            // allow this. The usable ID must come from this quest's own ITEMs.
            if (name == marker && targets?.Count == 1 && typed.Count == 1 && items != null)
            {
                var cited = typed.Single();
                if (items.GetRowOrDefault(cited) is { } other && other.Quest.RowId != 0 &&
                    other.Quest.RowId != row.RowId && !other.Singular.IsEmpty &&
                    ItemInstruction(body, name, Token(cited)))
                {
                    var display = other.Singular.ToString();
                    var matches = candidates.Where(c => c.Text == display).ToArray();
                    return matches.Length == 1 ? (matches[0].Id, 0u) : default;
                }
            }

            (uint Use, uint Collect) found = default;
            foreach (var use in candidates)
            {
                if (ItemInstruction(body, name, use.Text))
                {
                    if (found.Use != 0) return default;
                    found = (use.Id, 0);
                }
                foreach (var drop in candidates)
                {
                    if (use.Id == drop.Id || !ItemInstruction(body, name, use.Text, drop.Text)) continue;
                    if (found.Use != 0) return default;
                    found = (use.Id, drop.Id);
                }
            }
            return found;
        }
        catch (Exception) { return default; }
    }

    // Require the whole current TODO. The item to acquire after a fight is
    // distinct from the consumable. A delivery never authorizes item use.
    internal static bool ItemInstruction(string body, string target, string use, string? collect = null)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(use)) return false;
        body = body.Trim().TrimEnd('。');
        if (collect != null)
        {
            if (string.IsNullOrWhiteSpace(collect) || use == collect ||
                !body.EndsWith(collect, StringComparison.Ordinal) || body.Length <= collect.Length + 2) return false;
            var end = body.Length - collect.Length;
            if (body[(end - 2)..end] is not ("获取" or "获得" or "收集" or "取得")) return false;
            body = body[..(end - 2)].TrimEnd(' ', '\u3000', '\n', '\r', '，', '。', '、');
            foreach (var connection in new[] { "接着", "随后", "然后", "再", "并" })
                if (body.EndsWith(connection, StringComparison.Ordinal))
                {
                    body = body[..^connection.Length].TrimEnd(' ', '，', '。', '、');
                    break;
                }
            if (body.StartsWith('先')) body = body[1..];
            if (body.EndsWith(use + "后", StringComparison.Ordinal)) body = body[..^1];
        }
        if (body == $"在{target}使用{use}" || body == $"对{target}使用{use}" || body == $"向{target}使用{use}" ||
            body == $"对着{target}使用{use}" || body == $"在{target}处使用{use}" ||
            body == $"在{target}附近使用{use}")
            return true;
        // A capture can name a tool and a target without naming the item
        // awarded on success. Never treat a later delivery as the tool.
        if (collect == null && (body.StartsWith('用') || body.StartsWith("使用", StringComparison.Ordinal)))
        {
            var start = body.StartsWith('用') ? 1 : 2;
            var rest = body[start..];
            if (!rest.StartsWith(use, StringComparison.Ordinal)) return false;
            rest = rest[use.Length..];
            if (rest == $"破坏{target}" || rest == $"爆破{target}" ||
                rest == $"将{target}破坏" || rest == $"将{target}爆破") return true;
            foreach (var verb in new[] { "捕获", "捕捉", "抓住", "套住", "网住" })
            {
                if (rest == verb + target || rest == $"将{target}{verb}") return true;
                if (rest.StartsWith(verb + target, StringComparison.Ordinal) &&
                    rest[(verb.Length + target.Length)..] is "后将其捕获" or "后将其捕捉" or "并将其捕获")
                    return true;
            }
            return false;
        }
        if (body.Length < 2 || body[0] is not ('把' or '将')) return false;
        var action = body[1..];
        return action == $"{use}供奉给{target}" ||
            action == $"{use}撒在{target}上" || action == $"{use}洒在{target}上" ||
            action == $"{use}涂在{target}上" || action == $"{use}放在{target}上";
    }

    private static bool ItemKey(string name) => name.StartsWith("ITEM", StringComparison.Ordinal) &&
        name.Length > 4 && name.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool SearchForEventItem(Quest row, int slot, Func<string, ExcelSheet<RawRow>> script) =>
        TaskItem(row, slot, 0, script).Use != 0;

    // A type-9 drop listener links a BNpcBase to a specific spawn Level. Do not
    // use the listener or a quest-wide ENEMY key without verifying that link.
    internal readonly record struct ItemSpawn(uint BaseId, System.Numerics.Vector3 Center, float Radius)
    {
        internal bool Matches(uint id, System.Numerics.Vector3 position) =>
            id == BaseId && System.Numerics.Vector3.DistanceSquared(position, Center) <= Radius * Radius;
    }

    internal static ItemSpawn[] ItemSpawns(Quest row, byte sequence, int slot, ushort territory, ExcelSheet<Level> levels)
    {
        if (sequence is 0 or 255 || territory == 0 || slot < 0 || slot >= row.TodoParams.Count ||
            row.TodoParams[slot].ToDoCompleteSeq != sequence) return [];
        List<ItemSpawn> spawns = [];
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != sequence || listener.ActorDespawnSeq != slot || listener.QuestUInt8A != 9)
                continue;
            if (listener.Listener is 0 or >= 1000000 || listener.ConditionType != 3 || listener.ConditionValue == 0 ||
                levels.GetRowOrDefault(listener.ConditionValue) is not { Type: 9 } enemy ||
                enemy.Territory.RowId != territory || enemy.Object.RowId != listener.Listener) return [];
            var center = new System.Numerics.Vector3(enemy.X, enemy.Y, enemy.Z);
            if (enemy.EventId.RowId != 0 && enemy.EventId.RowId != row.RowId ||
                center == default || !Valid(center) || !float.IsFinite(enemy.Radius)) return [];
            spawns.Add(new(listener.Listener, center, Math.Clamp(enemy.Radius + 3, 5, 24)));
        }
        return spawns.ToArray();
    }

    internal static Site[] WithEventItem(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, ExcelSheet<EventItem> items, Func<uint, string?>? objectName = null)
    {
        if (sequence is 0 or 255 || sites.Length is 0 or > 8) return sites;
        var group = sites.Length > 1;
        var npc = sites[0].BaseId is >= 1000000 and < 2000000;
        HashSet<uint> targets = [];
        string? name = null;
        foreach (var s in sites)
        {
            if (s.Kind != GoalKind.Special || s.BaseId is < 1000000 or >= 3000000 || (s.BaseId < 2000000) != npc ||
                s.Territory == 0 || s.Territory != sites[0].Territory || !targets.Add(s.BaseId) ||
                s.Position == default || !Valid(s.Position) || s.EventItemId != 0 ||
                levels.GetRowOrDefault(s.LevelId) is not { } level || level.Type != (npc ? 8 : 45) ||
                level.Object.RowId != s.BaseId || level.Territory.RowId != s.Territory ||
                level.EventId.RowId != 0 && level.EventId.RowId != row.RowId ||
                s.Position != new System.Numerics.Vector3(level.X, level.Y, level.Z)) return sites;
            var label = objectName?.Invoke(s.BaseId);
            if (group && (string.IsNullOrWhiteSpace(label) || name != null && name != label)) return sites;
            name = label;
        }
        var slot = SingleTodoSlot(row, sequence);
        if (slot < 0 || !row.TodoParams[slot].ToDoLocation.Where(l => l.RowId != 0)
            .Select(l => l.RowId).SequenceEqual(sites.Select(s => s.LevelId))) return sites;
        HashSet<uint> matched = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ActorDespawnSeq == 255) continue;
            if (!targets.Contains(l.Listener))
            {
                if (l.ActorDespawnSeq == slot && l.QuestUInt8A == 8) return sites;
                continue;
            }
            if (!matched.Add(l.Listener) || l.ActorDespawnSeq != slot || l.QuestUInt8A != 8 ||
                l.ItemBool || l.BehaviorBool || l.AcceptBool || l.QualifiedBool ||
                l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0) return sites;
        }
        if (!matched.SetEquals(targets)) return sites;
        if (group || npc)
        {
            HashSet<string> keys = new(StringComparer.Ordinal);
            HashSet<uint> actors = [];
            foreach (var p in row.QuestParams)
            {
                var keyName = p.ScriptInstruction.ToString();
                if (!keyName.StartsWith(npc ? "ACTOR" : "EOBJECT", StringComparison.Ordinal)) continue;
                if (!keys.Add(keyName) || !actors.Add(p.ScriptArg)) return sites;
            }
            if (!targets.IsSubsetOf(actors)) return sites;
        }
        var (item, reward) = TaskItem(row, slot, sites[0].BaseId, script, targets, name, items);
        if (item == 0 || items.GetRowOrDefault(item) is not { } key) return sites;
        // An uncounted action is unambiguous only at a single verified site.
        var quantity = row.TodoParams[slot].ToDoQty;
        if (reward == 0 && quantity != sites.Length && (group || quantity != 0)) return sites;
        var reason = $"在任务指定对象上使用「{key.Singular}」";
        if (reward != 0)
        {
            if (group || ItemSpawns(row, sequence, slot, sites[0].Territory, levels).Length == 0 ||
                items.GetRowOrDefault(reward) is not { } drop) return sites;
            reason += $"，随后击败任务目标收集「{drop.Singular}」";
        }
        return sites.Select(s => s with { EventItemId = item, RewardItemId = reward, Kind = GoalKind.Interact,
            Confidence = 90, AllRequired = group, Reason = reason }).ToArray();
    }
}
