using System.Numerics;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder;

// Resolve only the current step. Listener rows may also belong to scenery, enemies,
// cutscenes or item hand-ins. Their presence on the quest as a whole proves nothing.
internal sealed unsafe partial class QuestReader
{
    internal readonly record struct Site(uint LevelId, uint BaseId, ushort Territory,
        Vector3 Position, GoalKind Kind, int Confidence, string Reason);

    internal static Site[] Resolve(Quest row, byte sequence, ExcelSheet<Level> levels)
    {
        if (sequence == 0) return [];
        List<Site> sites = [];
        foreach (var todo in row.TodoParams)
        {
            if (todo.ToDoCompleteSeq != sequence) continue;
            foreach (var link in todo.ToDoLocation)
            {
                if (link.RowId == 0 || levels.GetRowOrDefault(link.RowId) is not { } level ||
                    level.Territory.RowId is 0 or > ushort.MaxValue) continue;
                var point = new Vector3(level.X, level.Y, level.Z);
                if (!Valid(point) || sites.Exists(x => x.LevelId == level.RowId)) continue;
                var id = level.Object.RowId;
                var (kind, confidence, reason) = Classify(row, sequence, level.Type, id);
                if (kind == GoalKind.Unknown && level.Type is 49 or 51 &&
                    Trigger(row, sequence, levels, level, point) is { } zone)
                {
                    point = zone;
                    id = 0;
                    (kind, confidence, reason) = (GoalKind.Visit, 65, "位置触发区，等待当前任务标记确认");
                }
                sites.Add(new(level.RowId, id, (ushort)level.Territory.RowId, point, kind, confidence, reason));
            }
        }
        return sites.ToArray();
    }

    // Region entries (51) describe a map search area, not a movement target.
    // Only use a concrete event trigger if its Level row directly names this
    // quest, the stage listener references it and it overlaps the ToDo location.
    private static Vector3? Trigger(Quest row, byte seq, ExcelSheet<Level> levels, Level todo, Vector3 center)
    {
        Vector3? matched = null;
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != seq || listener.Listener != 5000000 ||
                listener.QuestUInt8A != 10 || listener.ConditionType != 3 || listener.ActorDespawnSeq == 255 ||
                listener.ConditionValue == 0 || levels.GetRowOrDefault(listener.ConditionValue) is not { } area ||
                area.Type != 49 || area.EventId.RowId != row.RowId || area.Object.RowId != listener.Listener ||
                area.Territory.RowId != todo.Territory.RowId || area.Radius is not (>= 1 and <= 50)) continue;
            var pos = new Vector3(area.X, area.Y, area.Z);
            if (!Valid(pos) || pos == Vector3.Zero || Vector3.Distance(pos, center) > Math.Min(8, area.Radius)) continue;
            if (matched.HasValue && matched.Value != pos) return null;
            matched = pos;
        }
        return matched;
    }

    internal static bool Valid(Vector3 v) => float.IsFinite(v.LengthSquared()) &&
        Math.Abs(v.X) < 10000 && Math.Abs(v.Y) < 10000 && Math.Abs(v.Z) < 10000;

    private static (GoalKind Kind, int Score, string Reason) Classify(Quest row, byte seq, byte type, uint id)
    {
        var npc = type == 8 && id is >= 1000000 and < 2000000;
        var sceneObject = type == 45 && id is >= 2000000 and < 3000000;
        bool combat = false, handIn = false, simple = false, conditional = false;
        foreach (var listener in row.QuestListenerParams)
        {
            if (listener.ActorSpawnSeq != seq || listener.Listener == 0) continue;
            if (listener.QuestUInt8A == 5 && listener.ConditionType is 1 or 3) combat = true;
            if ((!npc && !sceneObject) || listener.Listener != id || listener.ActorDespawnSeq == 255) continue;
            if (listener.ItemBool) handIn = true;
            if (listener.ConditionType != 0 || listener.Behavior != 0 || listener.QuestUInt8A != 1 ||
                listener.BehaviorBool || listener.AcceptBool) conditional = true;
            else simple = true;
        }

        if (handIn) return (GoalKind.Special, 65, "可能需要交付物品，请手动确认");
        if (conditional) return (GoalKind.Special, 60, "附带特殊条件或行为，等待手动确认");
        if (npc || sceneObject)
        {
            if (!simple)
                return (GoalKind.Unknown, 55, "有阶段地点，未核实同一阶段的交互对象");
            if (npc && seq == byte.MaxValue && row.TargetEnd.RowId == id)
                return (GoalKind.TurnIn, 92, "交付阶段、目标和监听对象一致");
            if (seq == byte.MaxValue && row.TargetEnd.RowId != 0 && row.TargetEnd.RowId != id)
                return (GoalKind.Special, 65, "交付阶段含其他目标，需确认先后顺序");
            return npc ? (GoalKind.Talk, 90, "当前步骤与对话对象一致")
                       : (GoalKind.Interact, 90, "当前步骤与场景调查物一致");
        }
        if (combat) return (GoalKind.Fight, 60, "区域关联战斗条件，请手动处理");
        return (GoalKind.Unknown, 50, "只有区域线索，不能确定具体操作");
    }
}
