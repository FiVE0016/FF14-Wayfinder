using System.Numerics;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void StageInstructionChecks()
    {
        var npc = new QuestReader.Site(11, 1000740, 9, Vector3.One, GoalKind.Talk, 90, "后勤官");
        var box = new QuestReader.Site(22, 2000091, 9, Vector3.UnitX, GoalKind.Interact, 90, "旧木箱");
        var map = new QuestReader.Site(33, 2000083, 9, Vector3.UnitZ, GoalKind.Interact, 90, "地图");
        static QuestReader.Site[]? Parse(string text, int quantity, params QuestReader.Site[] sites) =>
            QuestReader.BindInstructions(text, sites, quantity, s => s.Reason);

        Check(QuestReader.MentionsAction("与后勤官谈一谈。", npc.Reason, npc.Kind) &&
            QuestReader.MentionsAction("仔细检查旧木箱", box.Reason, box.Kind) &&
            !QuestReader.MentionsAction("先装备制服再与后勤官交谈", npc.Reason, npc.Kind) &&
            !QuestReader.MentionsAction("与见习后勤官交谈", npc.Reason, npc.Kind),
            "名称和动作整句匹配，不跳过装备条件或混淆相似目标");

        var steps = Parse("先检查旧木箱，然后向后勤官报告。", 2, npc, box);
        Check(steps is [{ InstructionOrder: 2, AllRequired: true }, { InstructionOrder: 1, AllRequired: true }],
            "不同操作依指令顺序执行，地点顺序和名称中的后字不会重排步骤");
        Check(Parse("调查地图后，再与后勤官交谈", 2, map, npc) is
            [{ InstructionOrder: 1 }, { InstructionOrder: 2 }], "前置条件与后续对话分开");
        Check(Parse("分别检查地图、旧木箱", 2, map, box) is
            [{ AllRequired: true, InstructionOrder: 0 }, { AllRequired: true, InstructionOrder: 0 }],
            "并列目标均可先做");
        Check(Parse("先调查旧木箱和地图，随后与后勤官交谈", 3, map, npc, box) is
            [{ InstructionOrder: 1 }, { InstructionOrder: 2 }, { InstructionOrder: 1 }], "一组前置调查全部早于后续对话");
        Check(Parse("调查旧木箱或地图", 1, box, map) is
            [{ Alternatives: true, AllRequired: false }, { Alternatives: true, AllRequired: false }] &&
            Parse("调查旧木箱或地图", 2, box, map) == null, "任选目标与客户端数量要求一致");
        Check(Parse("调查旧木箱并与后勤官对话", 2, box, npc) is
            [{ AllRequired: true, InstructionOrder: 0 }, { AllRequired: true, InstructionOrder: 0 }] &&
            Parse("先调查旧木箱，再把钱交给后勤官", 2, box, npc) == null &&
            Parse("调查旧木箱后与后勤官交谈", 2, npc, npc) == null,
            "整句能绑定才组合，拒绝未解释的付款和重名候选");

        var hints = new QuestReader.Hints();
        var sequence = steps!;
        Check(QuestReader.OrderedSites(sequence, [sequence[0]], hints, []).Length == 0,
            "前置地点暂时消失不能解锁后续目标");
        hints.Done.Add(box.LevelId);
        Check(QuestReader.OrderedSites(sequence, QuestReader.Select(sequence, hints), hints, [])
            is [{ InstructionOrder: 2 }], "已勾选的调查不再重复");
        hints = new();
        hints.Counts.Add((1, 2));
        Check(QuestReader.OrderedSites(sequence, sequence, hints, []) is [{ InstructionOrder: 2 }] &&
            QuestReader.OrderedSites(sequence, [sequence[1] with { ProgressVerified = true }], hints, [])
                is [{ InstructionOrder: 1 }], "有序组按计数推进，逐个目标的实际反馈优先");
        Check(QuestReader.ItemInstruction("先在废墟使用烟雾弹，然后收集硬壳。", "废墟", "烟雾弹", "硬壳") &&
            !QuestReader.ItemInstruction("先在废墟使用烟雾弹，然后收集硬壳。", "废墟", "硬壳", "烟雾弹"),
            "区分使用的道具和战斗后收集的物品");
        Check(QuestReader.EmoteInstruction("在纪念碑前双膝跪地，献上你的敬意。", "纪念碑") == "下跪" &&
            QuestReader.EmoteInstruction("向后勤官表达敬意", "后勤官") == null &&
            QuestReader.EmoteInstruction("向后勤官敬礼后交谈", "后勤官") == null,
            "明确的动作可识别，含蓄指令和未解析的后续操作不猜答案");
    }
}
