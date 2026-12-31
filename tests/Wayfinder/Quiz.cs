using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using static Wayfinder.QuestInteraction;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void QuizDecisions()
    {
        const string prompt = "如何作答？";
        const string wrong = "很遗憾，回答错误！";
        string[] labels = ["松树", "雪花", "红叶"];
        QuestAnswers Make(string clue = "", string feedback = wrong, string title = prompt, bool literal = true)
        {
            var sheet = new QuestAnswers();
            sheet.Read("TEXT_SAMPLE_54321_SIGN_000_010", clue, literal);
            sheet.Read("TEXT_SAMPLE_54321_Q3_000_011", title);
            for (int i = 0; i < labels.Length; i++)
                sheet.Read($"TEXT_SAMPLE_54321_A3_000_{9 - i}", labels[i]);
            sheet.Read("TEXT_SAMPLE_54321_NPC_000_015", feedback);
            return sheet;
        }
        foreach (var clue in new[] { "口令是“雪花”。", "正确答案为「雪花」。", "只要回答“雪花”就行。",
                     "暗号是雪花。", "请报上“雪花”这个暗号。", "暗号是“雪花”。口令是“雪花”。" })
        {
            var quiz = Make(clue);
            Check(quiz.Match(labels, prompt, 0) < 0 &&
                quiz.Match(labels, "", 1, out var picked) == 1 && picked is { FromClue: true } &&
                quiz.Match(["红叶", "松树", "雪花"], prompt, 2) == 2 &&
                quiz.Match(["雪花"], prompt, 1) < 0, "唯一线索优先，保留唯一选项设置和完整性");
        }
        foreach (var clue in new[] { "我喜欢“雪花”。", "暗号是“雪花”吗？", "不要回答“雪花”。",
                     "暗号是“雪花”。口令是“红叶”。", "口令是“小雪花”。" })
        {
            var story = Make(clue);
            Check(story.Match(labels, prompt, 1, out var preferred) == 0 && preferred is { FromClue: false } &&
                story.Match(labels, prompt, 2) == 2, "普通对白、疑问、否定、歧义和近似命中保留偏好");
        }
        Check(Make("暗号是“雪花”。", literal: false).Match(labels, prompt, 1) == 0 &&
            Make(feedback: "正确答案是“雪花”。").Match(labels, prompt, 1) == 0,
            "不根据未展开的宏或题后解释改变首次回复");
        Check(Make("答案是“红叶”。", title: "要支付多少金币？").Match(labels, "", 1) < 0,
            "任何线索都不授权付款");
        var unsafeList = Make("口令是“雪花”。", title: "口令是什么？");
        Check(unsafeList.Match(["松树", "雪花", "取消"], "", 1) < 0, "额外取消行不替代原始题组");
        var ordinary = Make();
        ordinary.LoadQuizScript = () => throw new InvalidDataException();
        Check(ordinary.Match(labels, prompt, 2) == 2 && ordinary.Match(labels, prompt, 1) == 0,
            "缺失剧本时不丢弃普通回复偏好");
        foreach (var invalid in new byte[][] { [], [1, 2, 3], "\u001bLuaQ\0\u0001\u0004\u0004\u0004\b\0"u8.ToArray() })
            Check(QuestQuizScript.Read(invalid).Count == 0, "损坏游戏数据不产生答案");

        int Again(QuestAnswers s, string[] names, int preference = 1, int adjacent = -1,
            long now = 5000, uint disabled = 0, string heading = prompt) =>
            s.Retry(names, heading, preference, adjacent, now, disabled, out _);
        foreach (var text in new[] { "有一题答错了，不过还好啦！", "也有可能是我们猜错了。", "重来重来，请听题！", "回答正确！" })
        {
            var no = Make(feedback: text);
            no.Match(labels, prompt, 1, out var first);
            no.Sent(first, 1000);
            no.Feedback("提问者", text, 3000);
            Check(Again(no, labels) < 0, "非本题的明确错答不能授权重试");
        }
        var s = Make();
        Check(s.Match(labels, prompt, 1, out var r) == 0 && r is { } a && s.Reserve(a), "已匹配并预约首项");
        s.Feedback("提问者", wrong, 2000);
        Check(Again(s, labels) < 0, "未实际发送，不能只凭反馈猜测刚刚选择的答案");
        s.Sent(r, 2100);
        s.Feedback("提问者", "回答错误", 2900);
        Check(Again(s, labels[1..]) < 0 && Again(s, labels) < 0, "缺项、重绘和非原文的错误提示不触发");
        s.Feedback(wrong, "提问者", 3000);
        Check(Again(s, labels) == 1 && Again(s, ["红叶", "雪花"]) == 1 &&
            Again(s, ["雪花", "红叶"], 2) == 1 && Again(s, labels, disabled: 1) == 1,
            "排除错项，重排、删项、禁用已错项及完整重问都按原文顺序选择");
        Check(Again(s, ["红叶"]) < 0 && Again(s, ["雪花", "雪花"]) < 0 && Again(s, ["雪花", "未知"]) < 0 &&
            Again(s, labels, disabled: 2) < 0 && Again(s, labels, 0) < 0 &&
            Again(s, labels, adjacent: 90) < 0 && Again(s, labels, now: 40000) < 0 &&
            Again(s, labels, heading: "怎么回答？") < 0, "缺项、混题、禁用、唯一设置和过期均不得重选");
        var reenter = Make();
        reenter.Restore(s.Rejected!, 4000);
        Check(Again(reenter, labels) == 1, "同一交互对象重新开启场景后可继续排除");
        reenter.Feedback("提问者", "答对了！", 4500);
        Check(Again(reenter, labels) < 0, "答对后不再排除");
        Check(s.Retry(labels[1..], "", 1, -1, 5000, 0, out var second) == 0 &&
            second is { Attempt: 1 } b && s.Reserve(b) && !s.Reserve(b), "同一轮重问只提交一次");
        s.Sent(second, 5000);
        Check(Again(s, labels) < 0, "不能重复使用之前的错误反馈");
        s.Feedback("提问者", wrong, 6000);
        Check(s.Retry(["红叶"], prompt, 1, -1, 8000, 0, out var third) == 0 &&
            third is { Attempt: 2, Answer: 2 }, "只剩一个答案时仍可继续");
        s.Sent(third, 8000);
        s.Feedback(wrong, "提问者", 8500);
        Check(Again(s, labels, now: 9000) < 0, "所有答案已错则停止，不循环乱选");
        s.ClearAttempt();
        Check(s.Rejected == null, "取消后清除错答记录");

        var loop = Make(feedback: "再听一遍吧。");
        Check(StoryChoice(loop, labels, prompt, 1, Proof.Native, -1, true, out var original, now: 1000) == 0 &&
            original is { } initial && loop.Reserve(initial), "证实本任务后线索不足按首项回答");
        loop.TaskSent(original, 1000);
        Check(StoryChoice(loop, labels, prompt, 1, Proof.Native, -1, true, out _, now: 2100) < 0 &&
            StoryChoice(loop, ["雪花", "松树", "红叶"], prompt, 1, Proof.Native, -1, true, out _, now: 2200) < 0,
            "旧框停留或刷新顺序不产生第二次发送");
        loop.TaskPage(2400);
        Check(StoryChoice(loop, ["雪花", "松树", "红叶"], prompt, 1, Proof.Native, -1, true,
            out var reask, now: 3000) == 0 && reask is { Attempt: 1, Answer: 1 } n && loop.Reserve(n),
            "没有明确答错文字时，剧情已推进又重问，按原顺序换未试回答");
        loop.TaskSent(reask, 3000);
        Check(StoryChoice(loop, ["红叶", "松树"], prompt, 1, Proof.Native, -1, true,
            out var removed, now: 4100) == 0 && removed is { Attempt: 2, Answer: 2 },
            "已选项消失且重排时准确还原剧本顺序");
        loop.TaskSent(removed, 4100);
        loop.TaskPage(4900);
        Check(StoryChoice(loop, labels, prompt, 1, Proof.Native, -1, true, out _, now: 5300) < 0,
            "同一轮不重复已试尽的回答");
        var available = Make("暗号是“雪花”。");
        Check(StoryChoice(available, labels, prompt, 2, Proof.Native, -1, true, out _, 2, 1000) == 2 &&
            StoryChoice(available, labels, prompt, 2, Proof.Native, -1, true, out _, 7, 1000) < 0 &&
            StoryChoice(available, labels, prompt, 0, Proof.Native, -1, true, out _, 3, 1000) < 0,
            "线索对应项禁用时按偏好挑可用项，全部禁用或只准唯一则不选");
        var code = new QuestAnswers();
        string[] options = ["春天", "秋天", "取消"];
        Check(StoryChoice(code, options, "暗号是……", 2, Proof.Native, -1, true, out var entry, now: 1000) == 1 &&
            StoryChoice(code, options, "暗号是……", 2, Proof.Journey, -1, true, out _) < 0 &&
            StoryChoice(code, options, prompt, 2, Proof.None, -1, true, out _) < 0,
            "当前任务原生事件下暗号无剧本线索时略过取消，弱归属不能选");
        StoryChoice(code, options, "暗号是……", 2, Proof.Native, -1, true, out var chosen, now: 1200);
        code.TaskSent(chosen, 1200);
        Check(StoryChoice(code, options, "暗号是……", 2, Proof.Native, -1, true, out _, 2, 1900) == 0 &&
            StoryChoice(code, ["取消", "春天"], "暗号是……", 2, Proof.Native, -1, true, out var left, 0, 2100) == 1 &&
            left is { Attempt: 1 }, "无剧本选项被禁用或移除后按已核实的题目接续");
        foreach (var risk in new[] { "放弃任务", "支付", "交易", "缴纳", "捐赠", "投票", "交给他", "扣除10吉尔" })
            Check(StoryChoice(code, ["春天", risk], prompt, 1, Proof.Native, -1, true, out _) < 0,
                "本任务剧情窗口也不处理实质操作菜单");
    }

    private static void QuizSheets(GameData game, ExcelSheet<Quest> quests)
    {
        // Fixtures are test-only. All choices and clues come from live CN sheets.
        (QuestAnswers Sheet, string[] Body) Load(uint id, bool useScene = true)
        {
            var quest = quests.GetRow(id);
            var name = $"quest/{(ushort)id / 100:000}/{quest.Id}";
            var sheet = new QuestAnswers();
            var body = new List<string>();
            foreach (var line in game.Excel.GetSheet<RawRow>(null, name))
            {
                var raw = line.ReadStringColumn(1).AsSpan();
                body.Add(ScriptBody(raw, "测试冒险者"));
                sheet.Read(line.ReadStringColumn(0).ToString(), body[^1], raw);
            }
            if (useScene) sheet.LoadQuizScript = () => game.GetFile($"game_script/{name}.luab".ToLowerInvariant())?.Data;
            return (sheet, body.ToArray());
        }

        foreach (var (id, row, count, correct, branch) in new (uint, int, int, int, bool)[]
            { (70712,64,3,2,false), (65748,121,2,1,false), (68079,60,3,2,false),
              (66426,54,4,3,false), (68945,59,2,1,false), (68487,51,3,3,true),
              (70905,234,3,3,true), (70913,95,3,2,true), (67978,83,3,2,true) })
        {
            var (sheet, body) = Load(id, branch);
            var labels = body[(row + 1)..(row + 1 + count)];
            var display = labels[1..].Append(labels[0]).ToArray();
            foreach (var pref in new[] { 1, 2 })
            {
                var pick = StoryChoice(sheet, display, body[row], pref, Proof.Journey, -1, true, out var r);
                Check(sheet.TaskChoice(display, body[row], pref, 0, Proof.Journey, -1, true, 1000, out _) == pick,
                    $"国服 {id} 执行入口保留已知答案");
                Check(pick >= 0 && display[pick] == labels[correct - 1] && r is { FromClue: true } &&
                    sheet.Match(labels, "", pref, row) == correct - 1, $"国服 {id} 多项回复按线索和完整键匹配");
            }
            Check(sheet.Match(labels, body[row], 0) < 0 && sheet.Match(labels[..^1], body[row], 1) < 0,
                $"国服 {id} 不改变唯一设置或允许缺项");
        }
        var (report, lines) = Load(70662);
        Check(report.Match(lines[56..59], lines[55], 2, out var reportReply) == 2 &&
            reportReply is { FromClue: false }, "逐项汇报菜单不误判为解谜");
        var (again, rows) = Load(70784);
        var options = rows[166..169];
        Check(again.Match(options, rows[165], 1, out var start) == 0, "无确定线索时先按偏好回答");
        again.Sent(start, 1000);
        again.Feedback("提问者", rows[169], 2500);
        var (same, _) = Load(70784);
        Check(again.Rejected != null, "国服明确错答反馈");
        same.Restore(again.Rejected!, 5000);
        Check(same.Retry(options, rows[165], 1, 165, 7000, 0, out _) == 1, "同一题完整重开后排除错答");
    }
}
