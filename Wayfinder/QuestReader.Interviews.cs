using System.Numerics;
using System.Text.RegularExpressions;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    internal static bool InterviewInstruction(string text)
    {
        if (text.Length is < 4 or > 96 || text.IndexOfAny(['，', '。', '、', '；', '！', '？', '：', ' ', '\n', '\r']) >= 0)
            return false;
        // A reference to equipment users names people, not a use/equip action.
        var actions = text.Replace("装备使用者", "使用者", StringComparison.Ordinal)
            .Replace("使用者", "人员", StringComparison.Ordinal);
        foreach (var verb in new[] { "出示", "展示", "使用", "装备", "交给", "交付", "讨伐", "战斗", "击败",
            "施展", "偷听", "交还", "救助", "然后", "再向", "随后", "带着", "护送", "发言", "情感动作" })
            if (actions.Contains(verb, StringComparison.Ordinal)) return false;
        return Regex.IsMatch(text,
            @"\A(?:听(?:取|听).+的(?:要求|感想|意见)|和.+交谈|" +
            @"(?:(?:在|向|从|针对).+)?(?:收集|打听|打探)(?:.+的|.+相关|.+目击)?情报|" +
            @"(?:(?:向|从).+)?打听(?:消息|情况|.+的意见)|向.+询问.+)\z",
            RegexOptions.NonBacktracking);
    }

    // Information gathering often lists a whole group without naming each resident.
    // Require a one-to-one match across the task, its NPC listeners and the actual
    // placements. A quest item in a later hand-in is not evidence of a visit.
    internal static Site[] WithInterviews(Quest row, byte sequence, Site[] sites, ExcelSheet<Level> levels,
        ExcelSheet<TerritoryType> zones, Func<string, LgbFile?> load, Func<string, ExcelSheet<RawRow>> script)
    {
        if (sequence is 0 or 255 || sites.Length is < 2 or > 8 ||
            sites.Any(s => s.Kind != GoalKind.Talk || s.AllRequired || s.Territory != sites[0].Territory ||
                s.BaseId is < 1000000 or >= 2000000 || s.Position == default || !Valid(s.Position)) ||
            sites.Select(s => s.Position).Distinct().Count() != sites.Length ||
            zones.GetRowOrDefault(sites[0].Territory) is not { ContentFinderCondition.RowId: 0, IsPvpZone: false } zone)
            return sites;
        var slot = -1;
        Dictionary<uint, int> locations = [];
        for (var i = 0; i < row.TodoParams.Count; i++)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            if (slot >= 0 || todo.ToDoQty != sites.Length) return sites;
            slot = i;
            foreach (var link in todo.ToDoLocation)
                if (link.RowId != 0 && !locations.TryAdd(link.RowId, i)) return sites;
        }
        if (locations.Count != sites.Length || !MatchTalkers(row, sequence, sites, locations)) return sites;
        foreach (var s in sites)
        {
            if (levels.GetRowOrDefault(s.LevelId) is not { Type: 8 } level || level.Object.RowId != s.BaseId ||
                level.Territory.RowId != s.Territory || level.EventId.RowId != 0 && level.EventId.RowId != row.RowId)
                return sites;
        }
        try
        {
            var label = $"TEXT_{row.Id}_TODO_{slot:00}";
            var lines = script($"quest/{(ushort)row.RowId / 100:000}/{row.Id}");
            if (lines.Count is 0 or > 2000) return sites;
            var confirmed = false;
            foreach (var line in lines)
            {
                if (!line.ReadStringColumn(0).ToString().Equals(label, StringComparison.OrdinalIgnoreCase)) continue;
                var body = line.ReadStringColumn(1);
                if (confirmed || body.IsEmpty) return sites;
                foreach (var token in body.AsSpan())
                    if (token.Type != ReadOnlySePayloadType.Text) return sites;
                if (!InterviewInstruction(body.ToString())) return sites;
                confirmed = true;
            }
            if (!confirmed) return sites;

            var bg = zone.Bg.ToString();
            var split = bg.LastIndexOf('/');
            if (split < 0) return sites;
            var expected = sites.ToDictionary(s => s.LevelId);
            HashSet<uint> matched = [];
            foreach (var file in new[] { "planevent.lgb", "planner.lgb" })
            {
                var layout = load("bg/" + bg[..(split + 1)] + file);
                if (layout == null) continue;
                foreach (var layer in layout.Layers)
                foreach (var obj in layer.InstanceObjects)
                {
                    if (!expected.TryGetValue(obj.InstanceId, out var site)) continue;
                    if (obj.Object is not LayerCommon.ENPCInstanceObject npc ||
                        npc.ParentData.ParentData.BaseId != site.BaseId || !matched.Add(obj.InstanceId)) return sites;
                    var p = obj.Transform.Translation;
                    Vector3 point = new(p.X, p.Y, p.Z);
                    if (!Valid(point) || Vector3.DistanceSquared(site.Position, point) > 1f) return sites;
                }
                if (matched.Count == sites.Length)
                    return sites.Select(s => s with { AllRequired = true,
                        Reason = $"任务要求分别询问，共 {sites.Length} 人" }).ToArray();
            }
        }
        catch (Exception) { return sites; }
        return sites;
    }
}
