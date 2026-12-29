using Dalamud.Game.ClientState.Objects.Enums;
using static Wayfinder.QuestInteraction;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Interaction()
    {
        Check(Eligible(GoalKind.Talk, 80, ObjectKind.EventNpc, 3.5f), "对话距离和置信度边界");
        Check(Eligible(GoalKind.TurnIn, 100, ObjectKind.EventNpc, 2), "交付给 NPC");
        Check(Eligible(GoalKind.Interact, 92, ObjectKind.EventObj, 2), "调查场景物");
        Check(!Eligible(GoalKind.Talk, 79, ObjectKind.EventNpc, 1), "拒绝低置信度");
        Check(!Eligible(GoalKind.Talk, 101, ObjectKind.EventNpc, 1), "拒绝异常置信度");
        foreach (var range in new[] { 3.6f, -1f, float.NaN, float.PositiveInfinity })
            Check(!Eligible(GoalKind.Talk, 90, ObjectKind.EventNpc, range), $"拒绝交互距离 {range}");
        Check(!Eligible(GoalKind.TurnIn, 90, ObjectKind.Pc, 1), "不可向玩家交付");
        Check(!Eligible(GoalKind.Interact, 90, ObjectKind.EventNpc, 1), "调查目标类型不符");
        foreach (var kind in new[] { GoalKind.Fight, GoalKind.Special, GoalKind.Unknown, GoalKind.Visit })
            Check(!Eligible(kind, 95, ObjectKind.EventNpc, 1) && !Eligible(kind, 95, ObjectKind.EventObj, 1),
                $"不可交互类型 {kind}");

        Check(OwnsScene(66233, 112, 66233, 112, 0), "匹配任务和演员");
        Check(OwnsScene(66233, 112, 66233, 0, 112), "演员为空时使用场景对象");
        Check(!OwnsScene(66233, 112, 66234, 112, 0), "不推进其他任务对话");
        Check(!OwnsScene(66233, 112, 66233, 113, 112), "不接管其他演员");
        Check(!OwnsScene(66233, 0, 66233, 0, 0), "拒绝空对象");
        Check(!OwnsScene(66233, 0xE0000000, 66233, 0xE0000000, 0), "拒绝占位对象");
        Check(UniqueChoice("任务甲", ["任务甲前置", " 任务甲 ", "选项"]) == 1, "精确匹配标题");
        Check(UniqueChoice("任务甲", ["任务甲", "任务甲 "]) == -1, "不选择重名选项");
        Check(UniqueChoice("任务甲", ["任务甲前置"]) == -1, "拒绝部分匹配");
        Check(UniqueChoice("", [""]) == -1, "拒绝空标题");
        Check(DifferentQuest(68551, 68552), "不同的任务事件必须拒绝");
        Check(!DifferentQuest(68551, 68551) && !DifferentQuest(68551, 0) &&
              !DifferentQuest(68551, 0x90001), "空事件和默认对话事件不当作其他任务");
        Check(Verify(false, true, false, false, true, true, true, false, false) == Proof.Handler,
            "任务处理器绑定到当前互动对象");
        Check(Verify(false, false, true, true, false, true, false, false, false) == Proof.Menu,
            "当前任务对象菜单，仍须另核唯一同名选项");
        Check(Verify(false, false, false, false, true, true, true, true, true) == Proof.Script,
            "缺少事件编号时核对任务原文与说话人");
        Check(Verify(false, false, false, true, true, true, true, false, true) == Proof.Script,
            "当前场景对象和任务原文匹配");
        Check(Verify(false, false, false, false, true, true, true, false, true) == Proof.None,
            "只有任务原文无演员，不推进");
        Check(Verify(false, false, false, false, true, true, true, true, false) == Proof.None,
            "只有演员无任务原文，不推进");
        Check(Verify(false, false, false, true, false, true, true, true, true) == Proof.None,
            "不可用正文代替交付界面事件验证");
        Check(Verify(false, false, false, true, true, true, false, true, true) == Proof.None,
            "没有事件占用，不接管");
        foreach (var menu in new[] { false, true })
        foreach (var handler in new[] { false, true })
        {
            Check(Verify(true, handler, menu, true, true, true, true, true, true) == Proof.None,
                "不同任务或不同对象禁止其他回退");
            Check(Verify(false, handler, menu, true, true, false, true, true, true) == Proof.None,
                "目标离开后禁止其他回退");
        }
        const string key = "TEXT_STMBDY301_03015_KAMAITACHI_000_056";
        const string line = "这是用来测试的合成样例句。";
        Check(ScriptLine(key, line), "四圣兽传说对话行");
        Check(!ScriptLine("TEXT_STMBDY301_03015_SEQ_10", line) &&
            !ScriptLine("TEXT_STMBDY301_03015_TODO_10", line), "不匹配阶段说明和待办提示");
        Check(!ScriptLine(key, "你好。") && !ScriptLine("", line), "拒绝短通用台词和未知键名");
        Check(Normalize(" 这是用来测试的\r\n合成样例句。 ") == line, "规范化仅去换行和前后空白");
        DialogueSettings();
        ReplyMatching();
    }

    private static void DialogueSettings()
    {
        bool[] states = [false, true];
        foreach (var skip in states)
        foreach (var advance in states)
        foreach (var choose in states)
        foreach (var turnIn in states)
        {
            Check(Enabled(true, false, skip, advance, choose, turnIn) == (advance || skip),
                "普通翻页与快速跳过任一开启即处理对白");
            Check(Enabled(true, true, skip, advance, choose, turnIn) == choose,
                "对白设置不能隐式允许或禁止选项");
            Check(Enabled(false, false, skip, advance, choose, turnIn) == turnIn,
                "交付单独授权，不受跳过、翻页或答复设置影响");
        }
        foreach (var (rapid, delay, cooldown) in new[] { (false, 850L, 1000L), (true, 110L, 180L) })
        {
            Check(!Stable(rapid, delay - 1, cooldown), "文本还不稳定，不能重复点击");
            Check(!Stable(rapid, delay, cooldown - 1), "稳定后仍须等待本次交互的冷却时间");
            Check(Stable(rapid, delay, cooldown), "翻页限速边界");
        }
        foreach (var proof in Enum.GetValues<Proof>())
        {
            Check(!CanReply(true, proof), "存在禁用行时不替玩家选择剧情答复");
            Check(CanReply(false, proof) == (proof is Proof.Native or Proof.Handler or Proof.Cinematic),
                $"剧情答复必须有当前事件或已核实过场，证据 {proof}");
        }
    }

    private static void ReplyMatching()
    {
        const string prompt = "如何作答？";
        const string question = "TEXT_EXAMPLE_00100_Q1_000_010";
        const string first = "TEXT_EXAMPLE_00100_A2_000_011";
        const string last = "TEXT_EXAMPLE_00100_A1_000_012";
        var answers = new QuestAnswers();
        answers.Read(first, "没有题头");
        Check(answers.Match(["没有题头"], "", 1) == -1, "不能把孤立台词当作选项");
        answers.Read(question, prompt);
        answers.Read(first, "看海");
        answers.Read(last, "看山");
        string[] display = ["看山", "看海"];
        Check(answers.Match(display, prompt, 0) == -1, "仅允许唯一答案时不得选择多选项");
        Check(answers.Match(display, prompt, 1) == 1 && answers.Match(display, prompt, 2) == 0,
            "偏好跟随任务表顺序，独立于 A 编号及界面索引");
        Check(answers.Match(display, "", -1) == -1 && answers.Match(display, "", 3) == -1,
            "损坏的偏好不可隐式选择第一项");
        Check(answers.Match([], prompt, 1) == -1 && answers.Match(["看海"], prompt, 0) == -1 &&
            answers.Match(["看海", "看山", "看星"], prompt, 1) == -1,
            "界面空白、未加载完整或出现额外选项时均不操作");
        Check(answers.Match(["看海", "看海"], prompt, 1) == -1 &&
            answers.Match(["看海", "看山。"], prompt, 1) == -1 &&
            answers.Match(["看海", " "], prompt, 2) == -1,
            "重复标签、近似文本及空行拒绝");
        Check(answers.Match(display, "", 1, 1) == 1 && answers.Match(display, "", 1, -1) < 0 &&
            answers.Match(display, "", 1, 2) < 0, "普通菜单要求上一句紧邻本题，不能使用无效行或另一题");
        Check(AdjacentQuestion(1, 4500, true, true, false, 0, 0), "同一交互的短时选项可继续核验");
        Check(!AdjacentQuestion(-1, 0, true, true, false, 0, 0) &&
            !AdjacentQuestion(1, 4501, true, true, false, 0, 0) &&
            !AdjacentQuestion(1, -1, true, true, false, 0, 0) &&
            !AdjacentQuestion(1, 0, false, true, false, 0, 0) &&
            !AdjacentQuestion(1, 0, true, false, false, 0, 0) &&
            !AdjacentQuestion(1, 0, true, true, true, 0, 0) &&
            !AdjacentQuestion(1, 0, true, true, false, 1, 0) &&
            !AdjacentQuestion(1, 0, true, true, false, 0, 1),
            "对话结束、超时、离开、演员冲突和其他事件均不能凭原文作答");
        const string other = "要说什么？";
        answers.Read(question, other);
        answers.Read(first, "看山");
        answers.Read(last, "看海");
        Check(answers.Match(display, "", 1) == -1 && answers.Match(display, "", 1, 1) == -1,
            "无题头时不能区分同一组文字的两个问题");
        Check(answers.Match(display, other, 1) == 0 && answers.Match(display, prompt, 1) == 1,
            "有题头时仅使用精确对应的分组");
        answers.Read(question, prompt);
        answers.Read(first, "看海");
        answers.Read(last, "看山");
        Check(answers.Match(display, prompt, 2) == -1, "相同题头与答案重复出现也必须停止");
        answers.Read(question, prompt);
        answers.Read(first, "没问题");
        answers.Read("TEXT_EXAMPLE_00100_SPEAKER_000_013", "对白间隔");
        answers.Read(last, "其他选项");
        Check(answers.Match(["没问题"], prompt, 0) == 0 &&
            answers.Match(["没问题", "其他选项"], prompt, 1) == -1, "只有连续答案属于同一问句");
        foreach (var restricted in new[] { "支付费用", "交出物品", "领取奖励", "放弃任务", "参加挑战", "乘坐渡船", "前往海都" })
        {
            var unsafeAnswers = new QuestAnswers();
            unsafeAnswers.Read(question, prompt);
            unsafeAnswers.Read(first, "听故事");
            unsafeAnswers.Read(last, restricted);
            Check(unsafeAnswers.Match(["听故事", restricted], prompt, 1) == -1,
                $"另一回答涉及「{restricted}」时整组选项交还手动处理");
        }
    }
}
