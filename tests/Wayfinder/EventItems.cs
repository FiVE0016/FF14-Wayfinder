using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Site = Wayfinder.QuestReader.Site;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void EventItemGroups(GameData game)
    {
        AreaItemChecks(game);
        var levels = game.Excel.GetSheet<Level>();
        var quests = game.Excel.GetSheet<Quest>();
        var areas = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? Obj(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        Site[] Read(uint id, byte seq) => QuestReader.ReadSites(quests.GetRow(id), seq, levels, areas, items, Script,
            actor => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(actor)?.Singular.ToString(), Obj,
            file => QuestReader.ValidQuestLayout(game.GetFile(file)?.Data) ? game.GetFile<Lumina.Data.Files.LgbFile>(file) : null,
            file => game.GetFile(file)?.Data, out _);

        Check(QuestReader.ItemInstruction("对受伤的幼鸟使用药剂", "受伤的幼鸟", "药剂") &&
            QuestReader.ItemInstruction("将诱饵撒在草丛上 获取尾羽", "草丛", "诱饵", "尾羽") &&
            QuestReader.ItemInstruction("在废墟使用烟雾弹，并收集硬壳。", "废墟", "烟雾弹", "硬壳") &&
            !QuestReader.ItemInstruction("将诱饵撒在草丛上 获取尾羽", "草丛", "尾羽", "诱饵") &&
            !QuestReader.ItemInstruction("将诱饵撒在草丛上 获取尾羽", "草丛", "诱饵") &&
            !QuestReader.ItemInstruction("对受伤的幼鸟使用药剂", "幼鸟", "药剂") &&
            !QuestReader.ItemInstruction("将药剂交给幼鸟", "幼鸟", "药剂"),
            "道具、目标和获取物按动作分别匹配，不将交付、缺失的后续条件或部分名称视为使用道具");
        Check(QuestReader.ItemInstruction("用绳网套住逃走的幼鸟后将其捕获", "逃走的幼鸟", "绳网") &&
            QuestReader.ItemInstruction("使用诱捕器捕捉走失的松鼠", "走失的松鼠", "诱捕器") &&
            !QuestReader.ItemInstruction("用绳网套住逃走的幼鸟后将其捕获", "幼鸟", "绳网") &&
            !QuestReader.ItemInstruction("用绳网套住逃走的幼鸟后将其捕获", "逃走的幼鸟", "装有幼鸟的绳网") &&
            !QuestReader.ItemInstruction("用绳网套住逃走的幼鸟后交给饲养员", "逃走的幼鸟", "绳网"),
            "捕获指令需要当前步骤中完整的工具、动作和目标名称");
        var captures = Read(66016, 2);
        Check(captures.Length == 3 && captures.All(s => s is
            { Kind: GoalKind.Interact, AllRequired: true, EventItemId: 2000435, RewardItemId: 0, Confidence: >= 80 }) &&
            captures.OrderBy(s => s.BaseId).Select(s => (s.BaseId, s.LevelId, s.CompletionMask))
                .SequenceEqual([(1002661u, 3982029u, (byte)128), (1002687u, 4102364u, (byte)64), (1002688u, 4102369u, (byte)32)]) &&
            captures.All(s => { var marker = levels.GetRow(s.LevelId);
                return marker.Type == 51 && marker.Object.RowId == 0 &&
                    System.Numerics.Vector3.Distance(s.Position, new(marker.X, marker.Y, marker.Z)) > 6; }) &&
            captures.Any(s => s.BaseId == 1002661 &&
                System.Numerics.Vector3.Distance(s.Position, new(574.77f,87.50f,-34.42f)) < .1f),
            "区域用道具保留任务栏标记，导航到任务场景内真实 NPC 的坐标和高度");
        var captureHints = new QuestReader.Hints();
        foreach (var s in captures) captureHints.Active.Add(s.LevelId);
        for (var bits = 0; bits < 8; bits++)
        {
            var flags = (byte)(bits << 5);
            var done = (byte)System.Numerics.BitOperations.PopCount((uint)bits);
            var pending = QuestReader.Select(captures, captureHints, [done, 0, 0, 0, 0, flags]);
            Check(pending.Length == 3 - done && pending.All(s => s.ProgressVerified &&
                (s.CompletionMask & flags) == 0 && s.EventItemId == 2000435), "捕获可乱序完成，重启时从实际进度恢复");
        }
        Check(QuestReader.Select(captures, captureHints, [1, 0, 0, 0, 0, 0]).All(s => s.Confidence < 80) &&
            Read(66016, 255) is [{ Kind: GoalKind.TurnIn, EventItemId: 0 }],
            "进度尚未同步时不重复使用，交付物不作为捕获道具");
        var actors = Read(66017, 2);
        Check(actors.Length == 3 && actors.All(s => s is
            { Kind: GoalKind.Interact, EventItemId: 2000437, RewardItemId: 0, AllRequired: true }) &&
            actors.Select(s => s.CompletionMask).SequenceEqual(new byte[] { 128, 64, 32 }) &&
            QuestReader.Select(actors, new(), [1, 0, 0, 0, 0, 64]) is
                [{ BaseId: 1002600, ProgressVerified: true }, { BaseId: 1002614, ProgressVerified: true }] &&
            QuestReader.Select(actors, new(), [3, 0, 0, 0, 0, 224]).Length == 0,
            "逐个 NPC 使用道具时按 ACTOR 的独立完成位跳过已处理的目标");
        var hunt = quests.GetRow(66019);
        var trap = Read(66019, 1);
        var spawns = QuestReader.ItemSpawns(hunt, 1, 0, 135, levels);
        Check(trap is [{ Kind: GoalKind.Interact, BaseId: 2001488, EventItemId: 2000438, RewardItemId: 2000439,
                CompletionMask: 128, HuntTotal: 3, UpperCount: false }] &&
            spawns.Length == 3 && spawns.All(s => s.Matches(49, trap[0].Position) && !s.Matches(50, s.Center) &&
                !s.Matches(49, s.Center + new System.Numerics.Vector3(50, 0, 0))) &&
            QuestReader.ItemSpawns(hunt, 1, 0, 134, levels).Length == 0 &&
            QuestReader.ItemSpawns(hunt, 1, 1, 135, levels).Length == 0 &&
            Read(66019, 255) is [{ Kind: GoalKind.TurnIn, EventItemId: 0, RewardItemId: 0 }],
            "单地点引怪任务区分施用物与收集物，敌人必须匹配目标槽位、触发阶段和区域");
        var partial = QuestReader.Select(actors, new(), [1, 0, 0, 0, 0, 64]);
        var live = partial[0];
        var npc = new Objective(live.BaseId, 18, "", live.Territory, live.Position, live.Kind, live.Confidence,
            "", AllRequired: true, ProgressVerified: live.ProgressVerified, EventItemId: live.EventItemId);
        Check(QuestInteraction.VerifiedItemTarget(npc, 2, 1) &&
            QuestInteraction.Eligible(npc, Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc, 3, false) &&
            !QuestInteraction.Eligible(npc, Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj, 2) &&
            !QuestInteraction.Eligible(npc with { EventItemId = 0 }, Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc, 1) &&
            !QuestInteraction.PendingItem(npc, [npc with { ObjectId = 19 }]), "NPC 只接受当前已核实实例的道具动作");
        var hints = new QuestReader.Hints();
        Check(QuestReader.Select(trap, hints, new byte[6]) is [{ Kind: GoalKind.Interact, EventItemId: > 0 }],
            "未触发时先使用任务道具");
        hints.Done.Add(trap[0].LevelId);
        for (byte count = 0; count < 3; ++count)
            Check(QuestReader.Select(trap, hints, [count, 0, 0, 0, 0, 128]) is
                [{ Kind: GoalKind.Fight, EventItemId: 0, BaseId: 0, ProgressVerified: true, RewardItemId: > 0 }],
                "中途恢复和逐次击杀均进入任务战斗，原投放标记消失也不重复投放");
        Check(QuestReader.Select(trap, new(), [3, 0, 0, 0, 0, 128]).Length == 0 &&
            QuestReader.Select([trap[0] with { CompletionMask = 0 }], new(), new byte[6]) is
                [{ Kind: GoalKind.Special, EventItemId: 0 }], "收集达标后停止选怪，缺少触发位时不猜测用药");
        CheckItemTransition(trap[0], npc);
        var row = quests.GetRow(66021);
        var raw = QuestReader.Resolve(row, 1, levels, Script);
        var original = new QuestReader.Hints();
        original.Active.Add(4031977);
        Check(QuestReader.Select(raw, original) is [{ BaseId: 2001500, Confidence: 75, Kind: GoalKind.Special }],
            "旧识别停在第一处任务标记，不能直接点场景物");
        var vents = Read(66021, 1);
        Check(vents.Length == 3 && vents.All(s => s is
        {
            Kind: GoalKind.Interact, Confidence: 90, Territory: 135,
            AllRequired: true, EventItemId: 2000440, UpperCount: true
        }) &&
            vents.Select(s => s.BaseId).SequenceEqual([2001500u, 2001501u, 2001502u]) &&
            vents.Select(s => s.CompletionMask).SequenceEqual(new byte[] { 128, 64, 32 }) &&
            vents[0].ItemGate == 1 && vents.Skip(1).All(s => s.ItemGate == 0),
            "纯文本指定高纯度土之水晶，三个喷气口按各自真实进度位绑定，保留单独限制");
        Check(QuestReader.EnemyBaseIds(row, 1, 135, levels).Contains(57u) &&
            Read(66021, 255) is [{ Kind: GoalKind.TurnIn, BaseId: 1002658, EventItemId: 0 }],
            "不把敌人监听当目标点，交付时也不再使用道具");
        foreach (var (id, seq, count) in new (uint, byte, int)[] { (67702, 2, 5), (68182, 3, 4), (69556, 2, 3), (71013, 2, 4) })
        {
            var sites = Read(id, seq);
            Check(sites.Length == count && sites.All(s => s is
            {
                EventItemId: > 0, Kind: GoalKind.Interact,
                CompletionMask: > 0, AllRequired: true, UpperCount: false
            }) &&
                QuestReader.Select(sites, new(), [1, 0, 0, 0, 0, sites[0].CompletionMask]).Length == count - 1,
                $"复核多地点道具 {id}/{seq} 的宏或原文和普通低半字节计数");
        }
        foreach (var id in new uint[] { 65696, 65656, 68228, 69743 })
            Check(Read(id, (byte)(id == 69743 ? 2 : 1)).All(s => s.EventItemId == 0),
                $"不把复合目标、混用目标或数量不一致的 {id} 自动归为使用道具");
        Check(QuestReader.WithEventItem(row, 1, raw, levels, Script, items, _ => "同名地点") == raw &&
            QuestReader.WithEventItem(row, 1, raw, levels, Script, items, i => i == 2001501 ? "别处" : Obj(i)) == raw &&
            QuestReader.WithEventItem(row, 1, raw, levels, _ => throw new InvalidDataException(), items, Obj) == raw &&
            QuestReader.WithEventItem(row, 1, raw, levels, Script, items, Obj) != raw &&
            QuestReader.WithEventItem(row, 2, raw, levels, Script, items, Obj) == raw, "名称、剧本和阶段必须一致");
        foreach (var bad in new Site[][] { [raw[0]], [raw[0], raw[1], raw[0]], raw.Reverse().ToArray(),
                     [raw[0] with { Territory = 134 }, raw[1], raw[2]], [raw[0] with { Position = default }, raw[1], raw[2]] })
            Check(QuestReader.WithEventItem(row, 1, bad, levels, Script, items, Obj) == bad, "不接受缺地点、错序或错误坐标");
        var candidate = QuestReader.WithEventItem(row, 1, raw, levels, Script, items, Obj);
        var broken = QuestReader.WithProgressFlags(row, 1, candidate, path => game.GetFile(path)!.Data[..64]);
        Check(QuestReader.Select(broken, original, new byte[6]).All(s => s.EventItemId == 0 && s.Confidence < 80),
            "截断进度脚本和单个任务栏地点不能授予道具操作");
        var exact = new QuestReader.Hints();
        exact.Counts.Add((1, 3));
        foreach (var site in vents.Skip(1)) { exact.Active.Add(site.LevelId); exact.Map.Add(site.LevelId); }
        Check(QuestReader.Select(broken, exact, new byte[6]) is [{ ProgressVerified: true }, { ProgressVerified: true }],
            "缺少静态位时仅接受数量、任务栏和地图一致的完整剩余集合");
        exact.Map.Remove(vents[2].LevelId);
        Check(QuestReader.Select(broken, exact, new byte[6]).All(s => s.EventItemId == 0), "地图缺点不允许推断");
        foreach (var bits in Enumerable.Range(0, 8))
        {
            var finished = vents.Where((_, i) => (bits & (1 << i)) != 0).ToArray();
            byte[] vars = [(byte)((finished.Length << 4) | (bits & 1)), 0, 0, 0, 0, (byte)finished.Sum(s => s.CompletionMask)];
            var pending = QuestReader.Select(vents, new(), vars);
            Check(pending.All(s => s.ProgressVerified && s.EventItemId != 0 && s.Confidence >= 80) &&
                pending.Select(s => s.BaseId).SequenceEqual(vents.Except(finished).Select(s => s.BaseId)),
                $"喷气口任意次序或中途恢复，掩码 {bits}");
        }
        foreach (var bad in new byte[][] { [1, 0, 0, 0, 0, 0], [0x20, 0, 0, 0, 0, 128], [0x10, 0, 0, 0, 0, 0] })
            Check(QuestReader.Select(vents, new(), bad).All(s => s.Confidence < 80), "未满足独立限制或进度位与数量冲突");
        Check(QuestReader.Select(vents, exact, new byte[6]).All(s => s.Confidence < 80), "任务栏计数落后时等待");
        CheckItemJourney(vents);
    }

    private static void CheckItemTransition(Site trap, Objective npc)
    {
        var run = new Expedition();
        var quest = new QuestEntry(0x10001, "采集", 1);
        var item = new Objective(trap.BaseId, 42, "", trap.Territory, trap.Position, GoalKind.Interact, 90,
            "", EventItemId: trap.EventItemId, RewardItemId: trap.RewardItemId);
        var fight = item with { Kind = GoalKind.Fight, ProgressVerified = true, DataId = 0, ObjectId = 0, EventItemId = 0 };
        var stamp = 1UL;
        Decision Tick(Objective goal, long now) => run.Tick(quest, stamp, false, goal.Territory, goal.Position, [goal], now);
        run.Start(quest, stamp, item.Territory, RouteMode.Continuous, 0);
        Tick(item, 500);
        Check(Tick(item, 1000).Intent == Intent.Use, "核实触发对象后使用道具");
        run.MarkRequested(1000);
        run.MarkSubmitted();
        Check(run.ReceiptPending && Tick(item, 1800).Intent == Intent.Watch, "等待道具受理");
        stamp++;
        Tick(fight, 2100);
        Tick(fight, 2500);
        run.Remaining(quest, stamp, [fight]);
        Check(!run.ReceiptPending && Tick(fight, 3100).Intent == Intent.Wait &&
            run.Locked?.Kind == GoalKind.Fight && run.State == Journey.AwaitProgress,
            "触发位稳定后移交野外战斗，释放原道具回执");
        run.Cancel("停止");
        Check(!run.Requested && !run.Active && Tick(fight, 4000).Goal == null, "停止后不再继续战斗步骤");

        run.Start(quest, stamp, npc.Territory, RouteMode.Continuous, 5000);
        long start = 5500;
        foreach (var delay in new[] { 1500, 3000, 20000 })
        {
            Tick(npc, start);
            Check(Tick(npc, start + 500).Intent == Intent.Use, "道具拒绝后可重新核实 NPC");
            run.ItemUnavailable(start + 500, "动作未受理", true);
            start += 500 + delay;
            Check(!run.ReceiptPending && Tick(npc, start - 1).Intent == Intent.Wait,
                "暂不可用的道具不持有回执，避免阻塞下一项");
        }
    }

    private static void CheckItemJourney(Site[] sites)
    {
        var quest = new QuestEntry(66021, "", 1);
        var run = new Expedition();
        long now = 100;
        var vars = new byte[6];
        var stamp = QuestReader.Progress(1, vars);
        run.Start(quest, stamp, 135, RouteMode.Continuous, now);
        Objective[] Goals() => QuestReader.Select(sites, new(), vars).Select(s => new Objective(
            s.BaseId, s.BaseId + 10u, "", s.Territory, s.Position, s.Kind, s.Confidence, "",
            AllRequired: s.AllRequired, ProgressVerified: s.ProgressVerified, EventItemId: s.EventItemId)).ToArray();
        foreach (var site in new[] { sites[2], sites[0], sites[1] })
        {
            var goals = Goals();
            Decision Tick(int delta) => run.Tick(quest, stamp, false, 135, site.Position, goals, now += delta);
            Check(Tick(600).Intent == Intent.Wait, "近处等待稳定复核");
            var step = Tick(600);
            Check(step.Intent == Intent.Use && step.Goal?.DataId == site.BaseId, "只提交仍未完成的现场对象");
            var actor = step.Goal!;
            Check(QuestInteraction.VerifiedItemTarget(actor, 1, 1) && !QuestInteraction.VerifiedItemTarget(actor, 1, 0) &&
                !QuestInteraction.VerifiedItemTarget(actor with { ProgressVerified = false }, 1, 1) &&
                QuestInteraction.PendingItem(actor, goals) && !QuestInteraction.PendingItem(actor, []) &&
                !QuestInteraction.PendingItem(actor, [actor, actor]) &&
                !QuestInteraction.PendingItem(actor, [actor with { ObjectId = 0 }]) &&
                !QuestInteraction.PendingItem(actor, [actor with { EventItemId = 2000999 }]) &&
                !QuestInteraction.PendingItem(actor, [actor with { ProgressVerified = false }]), "发起前复读现场、进度、道具和库存");
            run.MarkRequested(now);
            run.MarkSubmitted();
            Check(Tick(1300).Intent == Intent.Watch && Tick(1300).Intent == Intent.Watch, "已发出请求时不重复提交");
            run.AfterDialogue(now, false);
            Check(Tick(1500).Intent == Intent.Wait && run.State == Journey.Planning, "窗口收起仍等进度，不提前消耗下一份");
            vars[5] |= site.CompletionMask;
            vars[0] += 16;
            if (site.ItemGate == 1) vars[0] |= 1;
            stamp = QuestReader.Progress(1, vars);
            goals = Goals();
            Check(!QuestInteraction.PendingItem(actor, goals) && Tick(200).Intent == Intent.Wait &&
                Tick(400).Intent == Intent.Wait && run.State == Journey.Planning, "读到稳定进度后重新选点，旧对象不可再用");
        }
        Check(Goals().Length == 0 && run.Steps == 3, "三个地点均已完成后不再消耗");
        run.Cancel("手动停止");
        Check(!run.Active && run.Tick(quest, stamp, false, 135, sites[0].Position, Goals(), now + 1000).Intent == Intent.Wait,
            "手动停止保持有效");
    }
}
