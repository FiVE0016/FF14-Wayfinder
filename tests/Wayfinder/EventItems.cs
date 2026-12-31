using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Site = Wayfinder.QuestReader.Site;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void EventItemGroups(GameData game)
    {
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
            vents[0].LowGate && vents.Skip(1).All(s => !s.LowGate),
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
            if (site.LowGate) vars[0] |= 1;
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
