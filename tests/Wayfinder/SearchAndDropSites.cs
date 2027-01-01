using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void SearchAndDropSites(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var areas = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? Npc(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        string? ObjectName(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        LgbFile? Layout(string name) => QuestReader.ValidQuestLayout(game.GetFile(name)?.Data)
            ? game.GetFile<LgbFile>(name) : null;
        QuestReader.Site[] Sites(uint id, byte sequence) => QuestReader.ReadSites(quests.GetRow(id), sequence,
            levels, areas, items, Script, Npc, ObjectName, Layout, name => game.GetFile(name)?.Data, out _);

        var hidden = Sites(66303, 1);
        Check(hidden is [{ Kind: GoalKind.Talk, BaseId: 1006235, LevelId: 4309941, Confidence: >= 80 }] &&
            Vector3.Distance(hidden[0].Position, new(168.478f, 5.295f, -18.971f)) < .05f,
            "藏身人物使用任务图层中的真实位置");
        var axe = Sites(66307, 1);
        Check(axe is [{ Kind: GoalKind.Interact, BaseId: 2001974, EventItemId: 0, LevelId: 4309974, Confidence: >= 80 }] &&
            Vector3.Distance(axe[0].Position, new(73.273f, 7.603f, -109.806f)) < .05f,
            "拾取物与物品宏同名，使用场景对象而不使用任务物品");
        foreach (var id in new uint[] { 66303, 66307 })
        {
            var row = quests.GetRow(id);
            var raw = QuestReader.Resolve(row, 1, levels, Script, Npc);
            Check(QuestReader.WithSearchAreas(row, 1, raw, levels, areas,
                path => path.EndsWith("/planner.lgb", StringComparison.Ordinal) ? null : Layout(path),
                Script, Npc, ObjectName, items) is [{ Kind: GoalKind.Unknown, BaseId: 0 }],
                "缺少实际任务图层，保留搜索圈 " + id);
            Check(QuestReader.WithSearchAreas(row, 1, raw, levels, areas, Layout,
                Script, _ => "其他人", _ => "其他物品", items) is [{ Kind: GoalKind.Unknown, BaseId: 0 }],
                "姓名或物品名不符，零计数不提升 " + id);
        }
        uint[] Enemies(uint id, byte step, ushort territory) =>
            QuestReader.EnemyBaseIds(quests.GetRow(id), step, territory, levels, Script, items);
        Check(Sites(66546, 1) is [{ Kind: GoalKind.Fight, RoamingHunt: true, RewardItemId: 0, LevelId: 4306359 }] &&
            Enemies(66546, 1, 153) is [16], "无数量文字的普通掉落按敌人实体编号选怪，不误用名称编号");
        Check(Sites(66547, 2) is [{ Kind: GoalKind.Fight, RoamingHunt: true, RewardItemId: 0, LevelId: 4306360 }] &&
            Enemies(66547, 2, 153) is [8], "有数量文字的掉落在正确阶段选怪");
        Check(Enemies(66547, 1, 153).Length == 0 && Enemies(66547, 255, 153).Length == 0 &&
            Enemies(66546, 1, 148).Length == 0, "情感动作、交付阶段和跨区不能沿用掉落目标");
        var drop = quests.GetRow(66546);
        Check(QuestReader.EnemyBaseIds(drop, 1, 153, levels, _ => Script("quest/010/GaiUsc611_01011"), items).Length == 0 &&
            QuestReader.EnemyBaseIds(drop, 1, 153, levels).Length == 0, "缺失或不匹配的当前任务原文不可授权击杀");
        var completed = new QuestReader.Hints();
        completed.Done.Add(4306359);
        Check(QuestReader.Select(Sites(66546, 1), completed).Length == 0, "任务栏显示完成后不继续选怪");
    }
}
