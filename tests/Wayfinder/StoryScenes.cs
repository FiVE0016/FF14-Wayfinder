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
    }
}
