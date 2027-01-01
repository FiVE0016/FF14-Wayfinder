using System.Numerics;
using Lumina.Excel;
using Lumina.Excel.Sheets;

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
        return EnemyBaseIds(row, quest.Sequence, territory, data.GetExcelSheet<Level>());
    }

    // Type 1 conditions carry a BNpcName, type 3 conditions reference a
    // spawn Level. Only the listener itself is the corresponding BNpcBase.
    internal static uint[] EnemyBaseIds(Quest row, byte sequence, ushort territory, ExcelSheet<Level> levels)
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
        return ids.ToArray();
    }

    internal static Site[] WithFieldCombat(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels)
    {
        if (sequence is 0 or 255 || sites.Length is 0 or > 8 ||
            sites.Any(s => s.Kind is not (GoalKind.Fight or GoalKind.Unknown))) return sites;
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
