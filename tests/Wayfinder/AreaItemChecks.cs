using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Site = Wayfinder.QuestReader.Site;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void AreaItemChecks(GameData game)
    {
        var levels = game.Excel.GetSheet<Level>();
        var areas = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        var quests = game.Excel.GetSheet<Quest>();
        string? ObjectName(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        LgbFile? Layout(string file) => QuestReader.ValidQuestLayout(game.GetFile(file)?.Data)
            ? game.GetFile<LgbFile>(file) : null;
        Site[] Read(uint id, byte step = 1, bool progress = true, bool layout = true, bool mixed = false) =>
            QuestReader.ReadSites(quests.GetRow(id), step, levels, areas, items,
                path => game.Excel.GetSheet<RawRow>(null, path),
                actor => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(actor)?.Singular.ToString(),
                actor => mixed && actor == 2001943 ? "另一物件" : ObjectName(actor),
                path => layout ? Layout(path) : null, path => progress ? game.GetFile(path)?.Data : null, out _);

        var boxes = Read(66268).OrderBy(s => s.BaseId).ToArray();
        Check(boxes.Length == 3 && boxes.All(s => s is
            { LevelId: 4309495, Kind: GoalKind.Interact, AllRequired: true, UpperCount: true,
              Territory: 153, EventItemId: 2000586, SearchRadius: 0, Confidence: >= 80 }) &&
            boxes.Select(s => (s.BaseId,s.CompletionMask,s.ItemGate)).SequenceEqual(
                [(2001942u,(byte)128,(byte)1), (2001943u,(byte)64,(byte)2), (2001944u,(byte)32,(byte)3)]) &&
            boxes.Select(s => s.Position).Distinct().Count() == 3 &&
            Vector3.Distance(boxes[2].Position, new(-294.648f,25.022f,-194.390f)) < .6f,
            "同圈三个场景物按任务层独立定位，保留原标记并绑定火壶、完成位和各自的条件");

        var hints = new QuestReader.Hints();
        hints.Active.Add(boxes[0].LevelId);
        hints.Map.Add(boxes[0].LevelId);
        for (var state = 0; state < 8; ++state)
        {
            int done = BitOperations.PopCount((uint)state);
            byte bits = (byte)(state << 5);
            byte[] vars = [(byte)((done << 4) | (state >> 2)), (byte)(((state & 2) << 3) | (state & 1)), 0, 0, 0, bits];
            var pending = QuestReader.Select(boxes, hints, vars);
            Check(pending.Length == 3 - done && pending.All(s => s.ProgressVerified &&
                s.EventItemId == 2000586 && (s.CompletionMask & bits) == 0),
                "同圈道具操作支持任意次序和中途恢复，标记仍在时跳过已完成物件");
        }
        foreach (var vars in new byte[][] { [1,0,0,0,0,0], [0,16,0,0,0,0], [0,1,0,0,0,0],
                     [16,0,0,0,0,0], [0,0,0,0,0,32] })
            Check(QuestReader.Select(boxes, hints, vars).All(s => !s.ProgressVerified && s.Confidence < 80),
                "任一物件条件领先完成位、总数与完成位不符时等待回执");
        hints.Counts.Add((0,3));
        Check(QuestReader.Select(Read(66268, progress: false), hints, new byte[6]).All(s => s.EventItemId == 0) &&
            Read(66268, layout: false).All(s => s.EventItemId == 0) &&
            Read(66268, mixed: true).All(s => s.EventItemId == 0) &&
            Read(66268, 255) is [{ Kind: GoalKind.TurnIn, EventItemId: 0 }],
            "共用标记不能证明单个物件完成，布置缺失、同组异名及交付阶段均不使用道具");
        var other = Read(66401);
        var five = Read(66438);
        GroundItem? Aim(uint key, Site site)
        {
            var item = items.GetRow(site.EventItemId);
            return QuestReader.GroundAction(new(key, "", 1), site, item,
                game.Excel.GetSheet<EObj>().GetRow(site.BaseId),
                game.Excel.GetSheet<Lumina.Excel.Sheets.Action>().GetRow(item.Action.RowId));
        }
        var first = QuestReader.Select(boxes, new(), new byte[6]).First();
        var aim = Aim(66268, first);
        Check(aim is { Range: 10 } && aim.Point == first.Position &&
            Aim(66401, QuestReader.Select(other, new(), new byte[6]).First()) != null &&
            Aim(66438, QuestReader.Select(five, new(), new byte[6]).First()) == null,
            "同为多物件任务，以道具关联动作区分普通交互和指定地点施放");
        Check(Aim(66401, first) == null && Aim(66268, first with { ProgressVerified = false }) == null &&
            Aim(66268, first with { CompletionMask = 0 }) == null && Aim(66268, first with { SearchRadius = 35 }) == null,
            "错误归属、缺少完成依据和区域中心都不作为施放位置");
        var goal = new Objective(first.BaseId, 0, "", first.Territory, first.Position, GoalKind.Interact,
            first.Confidence, "", true, true, true, EventItemId: first.EventItemId)
            { GroundUse = aim, Marker = first.LevelId };
        var player = goal.Position + new Vector3(.834f,-1.393f,2.339f);
        Check(QuestInteraction.GroundRange(goal, player) && QuestInteraction.VerifiedItemTarget(goal, 1, 3) &&
            QuestInteraction.PendingItem(goal, [goal]) && !QuestInteraction.PendingItem(goal, []) &&
            !QuestInteraction.PendingItem(goal, [goal with { Marker = 0 }]) &&
            !QuestInteraction.PendingItem(goal, [goal with { Position = player }]) &&
            !QuestInteraction.VerifiedItemTarget(goal with { GroundUse = null }, 1, 3) &&
            !QuestInteraction.VerifiedItemTarget(goal, 1, 0) && !QuestInteraction.VerifiedItemTarget(goal, 2, 3) &&
            !QuestInteraction.GroundRange(goal, goal.Position + Vector3.UnitY * 4),
            "真实落点、阶段、库存和逐箱进度均有效才允许对地请求");
        var task = new QuestEntry(66268, "", 1);
        var run = new Expedition();
        run.Start(task, 9, goal.Territory, RouteMode.Continuous, 1);
        run.Tick(task, 9, false, goal.Territory, player, [goal], 1200);
        Check(run.Tick(task, 9, false, goal.Territory, player, [goal], 2000).Intent == Intent.Use,
            "已到施放位置无需等待可选对象");
        run.MarkRequested(2000);
        run.MarkSubmitted();
        Check(run.Tick(task, 9, false, goal.Territory, player, [goal], 2500).Intent == Intent.Watch &&
            run.ReceiptPending, "对地使用后等待回执，未确认进度不重复施放");
        var near = goal.Position + new Vector3(.756f, -1.588f, 2.506f);
        var far = goal.Position + Vector3.UnitX * 8;
        Check(Vector3.Distance(near, goal.Position) > Expedition.Tolerance(goal) &&
            QuestInteraction.GroundRange(goal, near) &&
            QuestInteraction.GroundRange(goal, far, (_,_) => true) &&
            !QuestInteraction.GroundRange(goal, far, (_,_) => false) &&
            !QuestInteraction.GroundRange(goal, far + Vector3.UnitX * 3, (_,_) => true) &&
            !QuestInteraction.GroundRange(goal, far + Vector3.UnitY * 4, (_,_) => true),
            "区分靠近、可见远端、遮挡、射程外和错层");
        var approach = new Expedition();
        approach.Start(task, 12, goal.Territory, RouteMode.Continuous, 1);
        Decision Step(Vector3 at, long time, bool clear) => approach.Tick(task, 12, false, goal.Territory, at,
            [goal], time, reachable: g => QuestInteraction.GroundRange(g, at, (_,_) => clear));
        Check(Step(far, 1000, false).Intent == Intent.Travel && Step(near, 1200, false).Intent == Intent.Wait &&
            Step(near, 1700, false).Intent == Intent.Use, "接近到 3.06 米即可释放导航并在停稳后施放");
        var lead = new Expedition();
        lead.Start(task, 13, goal.Territory, RouteMode.Lead, 1);
        Check(lead.Tick(task, 13, false, goal.Territory, far, [goal], 1000, reachable: _ => true).Intent == Intent.Travel,
            "仅带路仍按行程抵达范围判断");
        Check(other.Length == 3 && other.All(s => s.EventItemId == 2000672 && s.ItemGate != 0) &&
            QuestReader.Select(other, new(), [0x10,1,0,0,0,32]).Length == 2 &&
            five.Length == 5 && five.All(s => s.EventItemId == 2000706 && s.ItemGate == 0 && !s.UpperCount) &&
            QuestReader.Select(five, new(), [2,0,0,0,0,192]).Length == 3 &&
            Read(65583).All(s => s.EventItemId == 0), "多物件兼容爆破和普通指令，数量不匹配不推定全部必做");
        Check(!QuestReader.ItemInstruction("使用火壶破坏保管箱并获取材料", "保管箱", "火壶") &&
            !QuestReader.ItemInstruction("用火壶将毒液保管箱爆破", "保管箱", "火壶"),
            "复合条件和不完整目标名称不授权使用道具");
    }
}
