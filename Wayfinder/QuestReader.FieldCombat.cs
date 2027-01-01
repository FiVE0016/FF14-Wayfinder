using System.Numerics;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    private static int SingleTodoSlot(Quest row, byte sequence)
    {
        var slot = -1;
        for (var i = 0; i < row.TodoParams.Count; ++i)
        {
            if (row.TodoParams[i].ToDoCompleteSeq != sequence) continue;
            if (slot >= 0) return -1;
            slot = i;
        }
        return slot;
    }

    internal ItemSpawn[] ItemSpawns(QuestEntry quest, ushort territory)
    {
        if (data.GetExcelSheet<Quest>().GetRowOrDefault(quest.Id) is not { } row) return [];
        return ItemSpawns(row, quest.Sequence, SingleTodoSlot(row, quest.Sequence), territory, data.GetExcelSheet<Level>());
    }

    internal uint[] EnemyBaseIds(QuestEntry quest, ushort territory)
    {
        if (quest.Id is <= 0x10000 or > 0x1FFFF || quest.Sequence == 0 || territory == 0 ||
            data.GetExcelSheet<Quest>().GetRowOrDefault(quest.Id) is not { } row) return [];
        return EnemyBaseIds(row, quest.Sequence, territory, data.GetExcelSheet<Level>(),
            name => data.GetExcelSheet<RawRow>(null, name), data.GetExcelSheet<EventItem>());
    }

    private static bool SheetCell(ReadOnlySePayloadSpan payload, string expected, out uint id)
    {
        id = 0;
        return payload.Type == ReadOnlySePayloadType.Macro && payload.MacroCode == MacroCode.Sheet &&
            payload.ExpressionCount == 3 && payload.TryGetExpression(out var a, out var b, out var c) &&
            a.TryGetString(out var sheet) && sheet.ToString() == expected &&
            ReadSheetId(b, out id) && id != 0 && c.TryGetUInt(out var column) && column == 0;
    }

    private static bool QuestItemAlias(Quest row, uint id, ExcelSheet<EventItem> items, out EventItem item)
    {
        item = default;
        if (id is < 2000000 or >= 3000000 || items.GetRowOrDefault(id) is not { } found ||
            found.Quest.RowId != row.RowId || found.Singular.IsEmpty || found.StackSize == 0) return false;
        var count = 0;
        foreach (var p in row.QuestParams)
            if (p.ScriptArg == id && ItemKey(p.ScriptInstruction.ToString())) count++;
        item = found;
        return count == 1;
    }

    // An ordinary drop has no use-item step or spawn Level. The TODO names
    // the enemy via BNpcName, but the combat selector needs the listener's
    // BNpcBase. Neither ToDoQty nor a quest-wide ENEMY key proves a kill.
    private static HuntDrop[] RoamingDrops(Quest row, byte sequence, ExcelSheet<Level> levels,
        ExcelSheet<EventItem> items, Func<string, ExcelSheet<RawRow>> script)
    {
        if (sequence is 0 or 255) return [];
        List<HuntDrop> drops = [];
        HashSet<uint> markers = [], loot = [];
        for (var slot = 0; slot < row.TodoParams.Count; slot++)
        {
            var todo = row.TodoParams[slot];
            if (todo.ToDoCompleteSeq != sequence) continue;
            var enemy = RoamingDrop(row, sequence, slot, items, script, out var item);
            if (enemy == 0 || !loot.Add(item)) return [];
            var first = drops.Count;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0) continue;
                if (drops.Count >= 8 || !markers.Add(link.RowId) ||
                    levels.GetRowOrDefault(link.RowId) is not { Type: 51, Object.RowId: 0 } marker ||
                    marker.EventId.RowId != 0 && marker.EventId.RowId != row.RowId ||
                    marker.Territory.RowId is 0 or > ushort.MaxValue) return [];
                drops.Add(new(link.RowId, slot, enemy, item));
            }
            if (drops.Count == first) return [];
        }
        return drops.ToArray();
    }

    private static uint RoamingDrop(Quest row, byte sequence, int slot, ExcelSheet<EventItem> items,
        Func<string, ExcelSheet<RawRow>> script, out uint item)
    {
        item = 0;
        uint enemy = 0, name = 0;
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener == 0 || l.ActorDespawnSeq == 255) continue;
            if (l.ActorDespawnSeq >= row.TodoParams.Count ||
                row.TodoParams[l.ActorDespawnSeq].ToDoCompleteSeq != sequence || l.QuestUInt8A != 9) return 0;
            if (l.ActorDespawnSeq != slot) continue;
            if (enemy != 0 || l.Listener >= 1000000 ||
                l.ConditionType != 1 || l.ConditionValue == 0 || l.ItemBool || l.AcceptBool || l.BehaviorBool ||
                l.QualifiedBool || l.Behavior != 0) return 0;
            enemy = l.Listener;
            name = l.ConditionValue;
        }
        if (enemy == 0) return 0;
        int aliases = 0;
        foreach (var p in row.QuestParams)
        {
            if (p.ScriptArg != enemy) continue;
            var key = p.ScriptInstruction.ToString();
            if (key.StartsWith("ENEMY", StringComparison.Ordinal) && key.Length > 5 &&
                key.AsSpan(5).IndexOfAnyExceptInRange('0', '9') < 0) aliases++;
        }
        if (aliases != 1) return 0;
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{slot:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return 0;
            bool matched = false;
            foreach (var line in lines)
            {
                if (!string.Equals(line.ReadStringColumn(0).ToString(), label, StringComparison.OrdinalIgnoreCase)) continue;
                var text = line.ReadStringColumn(1);
                if (matched || text.PayloadCount != 4) return 0;
                int part = 0;
                foreach (var token in text.AsSpan())
                {
                    bool valid = part++ switch
                    {
                        0 => token.Type == ReadOnlySePayloadType.Text && token.ToString() == "从",
                        1 => SheetCell(token, "BNpcName", out var id) && id == name,
                        2 => token.Type == ReadOnlySePayloadType.Text && DropVerb(token.ToString()),
                        3 => SheetCell(token, "EventItem", out item) && QuestItemAlias(row, item, items, out _),
                        _ => false
                    };
                    if (!valid) return 0;
                }
                matched = true;
            }
            return matched ? enemy : 0;
        }
        catch (Exception) { return 0; }
    }

    private static bool DropVerb(string text)
    {
        if (text.Length < 4 || text[..4] is not ("身上得到" or "身上获取" or "身上获得" or "身上收集")) return false;
        if (text.Length == 4) return true;
        return text.Length is >= 6 and <= 8 && text[^1] is '份' or '个' or '张' or '枚' or '块' or '根' or '片' &&
            text[4] != '0' && text.AsSpan(4, text.Length - 5).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    // Type 1 conditions carry a BNpcName, type 3 conditions reference a
    // spawn Level. Only the listener itself is the corresponding BNpcBase.
    internal static uint[] EnemyBaseIds(Quest row, byte sequence, ushort territory, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>>? script = null, ExcelSheet<EventItem>? items = null)
    {
        if (sequence == 0 || territory == 0) return [];
        var here = false;
        HashSet<int> areas = [];
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            foreach (var location in todo.ToDoLocation)
            {
                if (location.RowId == 0 || levels.GetRowOrDefault(location.RowId) is not { } level ||
                    level.Territory.RowId != territory) continue;
                if (level.Type is 9 or 49 or 51) areas.Add(i);
                if (level.Type is 8 or 9 or 45 or 49 or 51) here = true;
            }
        }
        if (!here) return [];
        HashSet<uint> ids = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.QuestUInt8A != 5 || l.Listener is 0 or >= 1000000) continue;
            // Plain early-game hunts may have no condition. In that case the
            // listener must identify the exact active objective slot in this area.
            if (l.ConditionType == 0 && l.ConditionValue == 0 && areas.Contains(l.ActorDespawnSeq) ||
                l.ConditionType == 1 && l.ConditionValue != 0 && areas.Count > 0 &&
                (l.ActorDespawnSeq == 255 || areas.Contains(l.ActorDespawnSeq)) ||
                l.ConditionType == 3 && l.ConditionValue != 0 &&
                levels.GetRowOrDefault(l.ConditionValue) is { Type: 9 } enemy &&
                enemy.Object.RowId == l.Listener && enemy.Territory.RowId == territory)
                ids.Add(l.Listener);
        }
        if (ids.Count != 0 || script == null || items == null || areas.Count == 0) return ids.ToArray();
        // This is a territory-level summary. Live pulls use the marker-bound
        // enemy on Objective.Drop, never a union of unrelated drop groups.
        return RoamingDrops(row, sequence, levels, items, script)
            .Where(d => levels.GetRow(d.Marker).Territory.RowId == territory)
            .Select(d => d.Enemy).Distinct().ToArray();
    }

    // The translated instruction and listener have already selected a single
    // named NPC. Bind its area to the trigger actually chosen by WithFieldCombat.
    private static BattleArea? BattleForTalk(Quest row, byte sequence, Site site, ExcelSheet<Level> levels)
    {
        if (site is not { Kind: GoalKind.Fight, Confidence: >= 80, Alternatives: false }) return null;
        uint trigger = 0;
        float radius = 0;
        List<(uint Enemy, Vector3 Position)> spawns = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ConditionType != 3 || l.ConditionValue == 0 ||
                levels.GetRowOrDefault(l.ConditionValue) is not { } level ||
                level.Territory.RowId != site.Territory || level.Object.RowId != l.Listener) continue;
            var point = new Vector3(level.X, level.Y, level.Z);
            if (!Valid(point) || point == default) continue;
            if (l.QuestUInt8A == 10 && l.Listener == 5000000 && level.Type == 49 &&
                level.EventId.RowId == row.RowId && level.Radius is >= 1 and <= 50 && point == site.Position)
            {
                if (trigger != 0 && trigger != level.RowId) return null;
                trigger = level.RowId;
                radius = level.Radius;
            }
            if (l.QuestUInt8A == 5 && l.Listener is > 0 and < 1000000 && level.Type == 9 &&
                Vector3.DistanceSquared(point, site.Position) <= 32 * 32)
                spawns.Add((l.Listener, point));
        }
        return trigger != 0 && spawns.Count > 0 ? new(trigger, site.Position, radius, spawns.ToArray()) : null;
    }

    internal static Site[] WithFieldCombat(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>>? script = null, ExcelSheet<EventItem>? items = null)
    {
        if (sequence is 0 or 255 || sites.Length is 0 or > 8 ||
            sites.Any(s => s.Kind is not (GoalKind.Fight or GoalKind.Unknown))) return sites;
        if (script != null && items != null && sites.All(s => s is { Kind: GoalKind.Unknown, BaseId: 0 }) &&
            RoamingDrops(row, sequence, levels, items, script) is { Length: > 0 } drops)
        {
            var byMarker = drops.ToDictionary(d => d.Marker);
            if (drops.Length != sites.Length || sites.Any(s => !byMarker.ContainsKey(s.LevelId) ||
                !Valid(s.Position) || s.Position == default ||
                levels.GetRow(s.LevelId).Territory.RowId != s.Territory)) return sites;
            var multiple = drops.Any(d => d.Slot != drops[0].Slot);
            return sites.Select(s => s with { Kind = GoalKind.Fight, RoamingHunt = true,
                Confidence = 88, Drop = byMarker[s.LevelId], AllRequired = multiple,
                Alternatives = !multiple && sites.Length > 1,
                Reason = "已按任务栏条目核实搜索区、掉落物和讨伐目标" }).ToArray();
        }
        var territory = sites[0].Territory;
        var ids = EnemyBaseIds(row, sequence, territory, levels);
        if (ids.Length == 0) return sites;
        foreach (var site in sites)
            if (site.Territory != territory || !Valid(site.Position) || site.Position == default ||
                levels.GetRowOrDefault(site.LevelId) is not { Type: 9 or 49 or 51 } area ||
                area.Territory.RowId != territory || area.EventId.RowId != 0 && area.EventId.RowId != row.RowId)
                return sites;

        List<Vector3> spawns = [], triggers = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.ConditionType != 3 || l.ConditionValue == 0 ||
                levels.GetRowOrDefault(l.ConditionValue) is not { } level || level.Territory.RowId != territory)
                continue;
            var point = new Vector3(level.X, level.Y, level.Z);
            if (!Valid(point) || point == default) continue;
            if (l.QuestUInt8A == 5 && ids.Contains(l.Listener) && level.Type == 9 &&
                level.Object.RowId == l.Listener) spawns.Add(point);
            if (l.QuestUInt8A == 10 && l.Listener == 5000000 && level.Type == 49 &&
                level.Object.RowId == l.Listener && level.EventId.RowId == row.RowId &&
                level.Radius is >= 1 and <= 50 && !triggers.Contains(point)) triggers.Add(point);
        }

        // A quest can have one wide marker for several actual trigger volumes.
        // Retain the marker's LevelId so a completed objective still disappears.
        if (triggers.Count > 0)
        {
            if (triggers.Count > 8) return sites;
            List<Site> result = [];
            foreach (var point in triggers)
            {
                if (!spawns.Any(p => Vector3.DistanceSquared(point, p) <= 32 * 32)) return sites;
                var nearest = sites.OrderBy(s => Vector3.DistanceSquared(s.Position, point)).ToArray();
                var marker = nearest[0];
                var distance = Vector3.Distance(point, marker.Position);
                if (distance > Math.Clamp(levels.GetRow(marker.LevelId).Radius, 8, 240) ||
                    nearest.Length > 1 && distance >= Vector3.Distance(point, nearest[1].Position)) return sites;
                result.Add(marker with { Position = point, BaseId = 0, Kind = GoalKind.Fight,
                    Confidence = 88, Alternatives = triggers.Count > 1,
                    Reason = "已核对任务触发区与附近的讨伐目标" });
            }
            // Never silently discard a marker that still needs another kind of action.
            return result.Select(s => s.LevelId).Distinct().Count() == sites.Length ? result.ToArray() : sites;
        }

        // Several locations with no trigger and separate scripted spawns can
        // require an item, emote or investigation before anything is attackable.
        if (spawns.Count > 0 && sites.Length > 1) return sites;
        return sites.Select(site =>
        {
            var center = site.Position;
            if (spawns.Count > 0)
            {
                var nearest = spawns.MinBy(p => Vector3.DistanceSquared(center, p));
                if (Vector3.Distance(center, nearest) <= Math.Clamp(levels.GetRow(site.LevelId).Radius, 8, 240))
                    center = nearest;
            }
            return site with { Position = center, BaseId = 0, Kind = GoalKind.Fight, Confidence = 88,
                RoamingHunt = spawns.Count == 0 && levels.GetRow(site.LevelId).Type == 51,
                Alternatives = sites.Length > 1, Reason = "已核对当前阶段和本区讨伐目标" };
        }).ToArray();
    }
}
