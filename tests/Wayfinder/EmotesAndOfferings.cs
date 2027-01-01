using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void EmotesAndOfferings(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var zones = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        var emotes = game.Excel.GetSheet<Emote>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? Npc(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        string? Obj(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        QuestReader.Site[] Read(Quest quest, byte seq) => QuestReader.ReadSites(quest, seq, levels, zones, items,
            Script, Npc, Obj, _ => null, _ => null, out _);

        var knight = quests.GetRow(66547);
        var target = Read(knight, 1);
        Check(QuestReader.FindEmote(knight, 1, target, levels, Script, Npc, emotes) is
            { Target.BaseId: 1006587, EmoteId: 19, Name: "下跪" },
            "无计数的单人动作按阶段原文、动作监听和唯一目标解析");
        Check(QuestReader.FindEmote(knight, 255, target, levels, Script, Npc, emotes) == null &&
            QuestReader.FindEmote(knight, 1, [target[0], target[0]], levels, Script, Npc, emotes) == null &&
            QuestReader.FindEmote(knight, 1, target, levels, Script, _ => "其他骑士", emotes) == null,
            "同一角色交付阶段、多个地点和错误对象均不发动作");

        Check(QuestReader.ItemInstruction("将鲜花供奉给石像", "石像", "鲜花") &&
            QuestReader.ItemInstruction("把鲜花供奉给石像。", "石像", "鲜花") &&
            !QuestReader.ItemInstruction("将鲜花供奉给石像", "神像", "鲜花") &&
            !QuestReader.ItemInstruction("将鲜花供奉给石像", "石像", "花") &&
            !QuestReader.ItemInstruction("将鲜花交给石像", "石像", "鲜花"),
            "供奉要求完整的道具和目标，普通交付不触发道具动作");
        var harvest = quests.GetRow(66305);
        var altar = Read(harvest, 1);
        Check(altar is [{ Kind: GoalKind.Interact, BaseId: 2002278, EventItemId: 2000857,
                RewardItemId: 0, AllRequired: false, Confidence: >= 80 }] &&
            items.GetRow(altar[0].EventItemId).Quest.RowId == harvest.RowId,
            "供奉文本引用前一任务的同名黑衣苹果时只使用本任务物品");
        var done = new QuestReader.Hints();
        done.Done.Add(altar[0].LevelId);
        Check(QuestReader.Select(altar, done).Length == 0 &&
            Read(harvest, 255) is [{ Kind: GoalKind.TurnIn, BaseId: 1001186, EventItemId: 0 }],
            "供奉完成或进入交付阶段不再使用苹果");
    }
}
