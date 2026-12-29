using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using static Wayfinder.QuestInteraction;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void MovieOwnership()
    {
        foreach (var delay in new[] { 81, 88, 1500 })
        {
            var link = new MovieLink(10000, true);
            Check(link.Check(10000 + delay, 3, false, true, false), "已确认近距交互后直接进入过场");
            Check(link.Check(14200, 3, false, false, false), "同一场景隐藏对象时保留已核实关联");
            Check(link.Check(27557, 3, false, false, false), "等待较长的开场动画");
            Check(!link.Check(27600, 4, false, true, false), "不授权其他过场");
            Check(!link.Bound(3), "场景变化后旧关联失效");
            link.Exit();
            Check(!link.Check(27601, 3, false, true, false), "退出后场景号重用不继承授权");
        }
        Check(!new MovieLink(10000, true).Check(11501, 3, false, true, false), "没有交互证据的延迟过场");
        Check(!new MovieLink(10000, false).Check(10080, 3, false, true, false), "已有事件不接管");
        Check(!new MovieLink(10000, true).Check(10080, 3, false, false, true), "远离目标不建立关联");
        var warming = new MovieLink(10000, true);
        Check(warming.Check(10081, 0, false, true, false) &&
            warming.Check(10300, 1, false, true, false), "过场标志先于场景号可用");
        var active = new MovieLink(10000, true);
        Check(active.Check(22000, 4, false, true, true), "交互期间仍存在目标关联");
        Check(!active.Check(22010, 4, true, true, true), "冲突撤销关联");
        Check(!active.Check(22020, 4, false, true, true), "冲突消失不自动复用");
        var follow = new MovieLink(10000, true);
        follow.ObserveTalk(33000);
        Check(follow.Check(33600, 5, false, true, false), "已验证的对白接续过场");
        Check(!follow.Check(190001, 5, false, true, true), "交互到期");
    }

    private static void StoryScenes(GameData game, ExcelSheet<Quest> quests)
    {
        const string player = "测试冒险者";
        void CheckScene(uint questId, byte stage, uint npc, int start, string[] actors)
        {
            var quest = quests.GetRow(questId);
            var sites = QuestReader.Resolve(quest, stage, game.Excel.GetSheet<Level>());
            Check(sites.Any(x => x.BaseId == npc && x.Confidence >= 80), $"任务 {questId} 当前阶段交互对象");
            var lines = game.Excel.GetSheet<RawRow>(null, $"quest/{(ushort)questId / 100:000}/{quest.Id}");
            var script = new QuestDialogue();
            var part = new List<string>();
            foreach (var row in lines)
            {
                var key = row.ReadStringColumn(0).ToString();
                var raw = row.ReadStringColumn(1).AsSpan();
                var body = ScriptBody(raw, player);
                script.Read(key, body);
                if (part.Count == actors.Length || !key.EndsWith($"_000_{start + part.Count:000}", StringComparison.Ordinal)) continue;
                if (questId == 68702 && part.Count == 0 || questId == 68701 && part.Count == 15)
                {
                    Check(body.Contains(player) && !raw.ToString().Contains(player), "正文精确展开国服角色名占位符");
                    Check(ScriptBody(raw, "另一角色") != body && ScriptBody(raw, "") == "", "禁止模糊或无名匹配");
                }
                if (part.Count == 0) Check(ScriptLine(key, body), "首句为可验证正文");
                part.Add(body);
            }
            Check(part.Count == actors.Length, $"任务 {questId} 连续原文齐全");
            Check(script.UniqueLine(actors[0], part[0]) && script.UniqueLine(part[0], actors[0]),
                $"任务 {questId} 接取后的唯一长对白可核实，兼容两个节点顺序");
            Check(!script.Follows(actors[1], part[1], true, true, false), "未验证首句不承接");
            script.Observed(actors[0], part[0]);
            for (var i = 1; i < part.Count; i++)
            {
                Check(!script.Follows(actors[i], part[i], true, true, true), "冲突时不翻页");
                Check(script.Follows(actors[i], part[i], true, true, false), $"任务 {questId} 第 {start + i} 行承接");
                script.Observed(actors[i], part[i]);
            }
        }
        CheckScene(68701, 255, 1026581, 250, Enumerable.Repeat("青龙", 17).ToArray());
        CheckScene(68702, 1, 1026480, 50, ["玄武", "玄武", "青龙", "玄武", "青龙", "塔塔露", "玄武", "玄武", "塔塔露", "玄武"]);
        VillagerReplies(game, quests.GetRow(69572));
    }

    private static void VillagerReplies(GameData game, Quest quest)
    {
        var sheet = game.Excel.GetSheet<RawRow>(null, $"quest/{(ushort)quest.RowId / 100:000}/{quest.Id}");
        var residents = game.Excel.GetSheet<ENpcResident>();
        var answers = new QuestAnswers();
        var dialogue = new QuestDialogue();
        List<(string Key, string Body)> rows = [];
        foreach (var line in sheet)
        {
            var key = line.ReadStringColumn(0).ToString();
            var body = ScriptBody(line.ReadStringColumn(1).AsSpan(), "测试冒险者");
            rows.Add((key, body));
            answers.Read(key, body);
            dialogue.Read(key, body);
        }
        for (var n = 6; n <= 10; n++)
        foreach (var preference in new[] { 1, 2 })
        {
            var speaker = residents.GetRow((uint)(1035144 + n - 6)).Singular.ToString();
            var question = rows.FindIndex(r => r.Key.EndsWith($"_Q{n}_000_000", StringComparison.Ordinal));
            var start = question + (preference == 1 ? 3 : 5);
            var step = $"村民 Q{n} 第 {preference} 个回答";
            Check(question > 0 && question + 7 < rows.Count, step + " 原文窗口完整");
            if (n == 7 && preference == 1)
                Check(rows[start].Key.EndsWith("_000_258", StringComparison.Ordinal), "复现现场答后 _258");
            dialogue.Observed(speaker, rows[question - 1].Body);
            var anchor = dialogue.NextQuestionRow;
            dialogue.Break(); // Menu display clears ordinary line continuity.
            string[] reversed = [rows[question + 2].Body, rows[question + 1].Body];
            Check(answers.Match(reversed, "", preference, out var reply, anchor) == 2 - preference &&
                reply?.Question == question && reply?.Start == question + 3, step + " 反序菜单仍定位同一组");
            Check(!dialogue.AfterReply && !dialogue.Follows(speaker, rows[start].Body, true, true, false),
                step + " 仅显示菜单不能授权");
            dialogue.Answered(reply, anchor, speaker);
            Check(dialogue.InBranch && dialogue.AfterReply &&
                QuestDialogue.AwaitNext(false, false, 3054, dialogue.AfterReply) &&
                QuestDialogue.AwaitNext(false, true, 6570, dialogue.AfterReply), step + " 现场等待不会误结束");
            var first = rows[start].Body;
            Check(!dialogue.Follows("其他人", first, true, true, false) &&
                !dialogue.Follows(speaker, first, true, true, true) &&
                !dialogue.Follows(speaker, first, true, false, false) &&
                !dialogue.Follows(speaker, first, false, true, false), step + " 演员、冲突、占用和距离");
            Check(!dialogue.Follows(speaker, rows[question + 7].Body, true, true, false) &&
                !dialogue.Follows(speaker, rows[question - 1].Body, true, true, false) &&
                !dialogue.Follows(speaker, reversed[0], true, true, false), step + " 排除下一人物、先前问题和选项");
            Check(dialogue.Follows(first, speaker, true, true, false), step + " 识别客户端实际分支");
            dialogue.Observed(first, speaker);
            Check(!dialogue.AfterReply && !dialogue.Follows(speaker, first, true, true, false) &&
                dialogue.Follows(speaker, rows[start + 1].Body, true, true, false),
                step + " 不重复点击，接续同一分支下一句");
            dialogue.Break();
            Check(!dialogue.InBranch && !dialogue.Follows(speaker, rows[start + 1].Body, true, true, false),
                step + " 取消后不延续答复");
        }

        // Stage six starts with the quest target, passes the question to
        // a second participant and resumes with three different villagers.
        var levels = game.Excel.GetSheet<Level>();
        var q11 = rows.FindIndex(r => r.Key.EndsWith("_Q11_000_000", StringComparison.Ordinal));
        var target = residents.GetRow(1035630).Singular.ToString();
        var questioner = residents.GetRow(1035629).Singular.ToString();
        var opening = rows[q11 - 2].Body;
        var prompt = rows[q11 - 1].Body;
        Check(target != questioner && q11 >= 2, "多人提问人不同于最先点到的对象");
        dialogue.Observed(target, opening);
        Check(dialogue.Follows(questioner, prompt, true, true, false), "从目标接到紧邻的提问人");
        dialogue.Observed(questioner, prompt);
        Check(!dialogue.ChangedQuestioner(questioner, prompt), "没有出场证据不接管换人后的选项");
        dialogue.ReadCast(quest, id => levels.GetRowOrDefault(id)?.Object.RowId ?? 0,
            id => residents.GetRowOrDefault(id)?.Singular.ToString());
        Check(dialogue.ChangedQuestioner(questioner, prompt) && dialogue.ChangedQuestioner(prompt, questioner) &&
            !dialogue.ChangedQuestioner("无关角色", prompt) && !dialogue.ChangedQuestioner(questioner, opening),
            "核验问话角色、完整原文与实际绑定");
        var keyRow = dialogue.NextQuestionRow;
        var menu = rows.Skip(q11 + 1).Take(3).Select(r => r.Body).ToArray();
        Check(answers.Match(menu, "", 0, keyRow) < 0 && answers.Match(menu[..2], "", 1, keyRow) < 0 &&
            answers.Match(menu, "", 2, keyRow) == 2, "换人后仍按回复偏好核验整组选项");
        var pick = answers.Match(menu, "", 1, out var group, keyRow);
        Check(pick == 0 && group?.Question == q11, "多人场景仍需准确的提问行");
        dialogue.Break();
        dialogue.Answered(group, keyRow, target, true);
        var startRow = q11 + 4;
        Check(dialogue.InBranch && !dialogue.Follows("无关角色", rows[startRow].Body, true, true, false) &&
            !dialogue.Follows(target, rows[startRow + 1].Body, true, true, false), "多人回复不跳行或推进无关演员");
        uint[] cast = [1036495, 1036497, 1036496, 1029445, 1029445, 1029445, 1029445];
        for (var i = 0; i < cast.Length; i++)
        {
            var name = residents.GetRow(cast[i]).Singular.ToString();
            var body = rows[startRow + i].Body;
            Check(dialogue.Follows(name, body, true, true, false) &&
                !dialogue.Follows(name, body, true, false, false) &&
                !dialogue.Follows(name, body, true, true, true), $"多人答复后的第 {i + 1} 页");
            dialogue.Observed(name, body);
        }
        dialogue.Break();
    }
}
