using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void CatalogCoverage(GameData game, ExcelSheet<Quest> quests)
    {
        var npcs = game.Excel.GetSheet<ENpcResident>();
        var objects = game.Excel.GetSheet<EObjName>();
        var entries = quests.Select(q => QuestCatalog.Describe(q, npcs, objects))
            .OfType<QuestCatalog.Entry>().ToDictionary(e => e.Item.Id);
        Check(entries.Count > 5000 && entries.Values.All(e => e.Item.Id == e.Row.RowId &&
            e.Item.Territory != 0 && e.Item.Name.Length != 0 && e.Item.Issuer != 0 && e.Item.IssuerLevel != 0),
            "国服任务索引保留有名称、接取地和发放人的有效任务");
        Check(!entries.ContainsKey(66023) && !entries.ContainsKey(66964) && !entries.ContainsKey(66965),
            "下架但仍留有任务表的三条旧任务不进入完成率");
        var p = new QuestCatalog.Profile(38, 100, 1, 3, 5, 1, 16, 1186);
        CatalogQuest? Item(uint id, QuestCatalog.Profile state, HashSet<uint>? completed = null,
            Dictionary<uint, byte>? accepted = null, uint icon = 0) =>
            QuestCatalog.Evaluate(entries[id], state, entries, completed ?? [], accepted ?? [], [], icon);
        var unconfirmed = Item(70701, p, [70473]);
        var target = Item(70701, p, [70473], icon: entries[70701].Item.AvailableIcon);
        Check(unconfirmed is { PendingOffer: true, CanOffer: false } &&
              Item(70701, p, [70473], icon: uint.MaxValue) is { PendingOffer: false, CanOffer: false },
            "普通条件达标需待核实，不可用图标不能标为可接");
        foreach (var (quest, previous) in new[] { (67093u, 67060u), (67923u, 67092u) })
        {
            var local = p with { Area = entries[quest].Item.Territory };
            var candidate = Item(quest, local, [previous]);
            Check(candidate is { CanOffer: false, PendingOffer: true } &&
                new MapSweep(7, local.Area).Next([candidate], [], default, local.Area) == null,
                $"现场样本 {quest} 只有普通前置、没有匹配标记时不调度交互");
        }
        Check(target is { CanOffer: true, Territory: 1186, Issuer: 1051389, Level: 90 } &&
            target.Position != default && target.Name == "映射人心的小巷", "同步等级不限制高等级角色，按接取地归属");
        Check(Item(70701, p) is { CanOffer: false } && Item(70701, p with { Level = 85 }, [70473]) is { CanOffer: false } &&
            Item(70701, p with { Job = 8 }, [70473]) is { CanOffer: false }, "前置、等级和职业影响当前可接，不从统计分母移除");
        Check(Item(70701, p with { Expansion = 4 }, [70473]) == null &&
            Item(70701, p, [70701]) is { Completed: true, Accepted: false, CanOffer: false } &&
            Item(70701, p, [], new() { [70701] = 1 }) is { Completed: false, Accepted: true, CanOffer: false },
            "资料片上限和实际完成、接取状态分别处理");
        var repeat = entries.Values.First(e => e.Item.Repeatable).Item.Id;
        Check(Item(repeat, p, [repeat], new() { [repeat] = 1 }) is
            { Accepted: true, Completed: true, CanOffer: false }, "重复任务仅占一条，已完成和再次接受可以并存");
        Check(Item(70709, p, [70480]) is { OfferCandidate: false } &&
            Item(70709, p, [70480, 70690]) is { PendingOffer: true, CanOffer: false },
            "全部前置必须同时满足");
        var series = new QuestSeries(game.Excel.GetSheet<QuestRedo>(), game.Excel.GetSheet<QuestRedoChapterUI>(),
            game.Excel.GetSheet<QuestAcceptAdditionCondition>(), quests);
        CatalogQuest? Next(uint id, uint[] options, HashSet<uint>? done = null,
            Dictionary<uint, byte>? taken = null, HashSet<uint>? skip = null, QuestCatalog.Profile? state = null)
        {
            done ??= [id];
            var snapshot = done.Concat(options).Distinct().Select(key => Item(key, state ?? p, done, taken))
                .OfType<CatalogQuest>().ToArray();
            var log = taken?.Select(k => new QuestEntry(k.Key, entries[k.Key].Item.Name, k.Value)).ToArray() ?? [];
            return QuestCatalog.FindSuccessor(entries, snapshot, id, log, default, p.Area, skip, series, done);
        }
        Check(series.Name(70829).Contains("阿卡狄亚") && series.Order(70830, 70971) == 2 &&
            Next(70828, [70829])?.Id == 70829 && Next(70829, [70830])?.Id == 70830 &&
            Next(70830, [70971])?.Id == 70971 && Next(70829, [70971]) == null,
            "按真实章节顺序跨区、跨编号接续阿卡狄亚，不越过未交付环节");
        Check(Next(67650, [67651, 67652, 67766], [67205, 67650, 67699])?.Id == 67766 &&
            Next(67650, [67651, 67652, 67766], [67205, 67650]) == null,
            "优先接上古众神正篇，正篇尚未解锁也不误接极神支线");
        Check(Next(65970, [65972, 68617, 68737, 65971])?.Id == 65971,
            "金碟欢迎任务优先于同时解锁的训练师、时尚品鉴和方城战");
        Check(Next(70336, [70342, 70728], [70336, 70307, 70495], state: p with { Job = 19 })?.Id == 70728 &&
            Next(70336, [70342], [70336, 70307], state: p with { Job = 19 }) == null,
            "调查员正篇跨章节优先，武器支线有自己的前置任务");
        HashSet<uint> roles = [70359, 70365, 70371, 70377, 70383, 70495];
        foreach (var final in roles.Where(id => id != 70495))
            Check(Next(final, [70724], roles)?.Id == 70724, "五条职能线无论最后完成哪条都能合流");
        Check(Next(70371, [70724], [70359, 70365, 70371, 70377, 70495]) == null &&
            Next(70383, [70724], [70359, 70365, 70371, 70377, 70383]) == null &&
            Next(70495, [70724], roles) == null, "全职业分支和主线门槛均需满足，门槛本身不触发续接");
        Check(Next(70871, [70998], [70734, 70796, 70871])?.Id == 70998 &&
            Next(70871, [70998], [70796, 70871]) == null, "友好部族汇合必须确认全部前置");
        var watch = new HandInWatch();
        HashSet<uint> finished = [70500];
        uint Observe(long now, params uint[] ids) => watch.Observe(1, ids, now, finished.Contains);
        Check(Observe(1, 70500, 70828) == 0 && Observe(200) == 0, "不触发登录前已完成或尚未确认的旧任务");
        finished.Add(70828);
        Check(Observe(500) == 70828 && Observe(900) == 0, "待命时手动交付的延迟完成回执只触发一次");
        Observe(1000, 70829);
        watch.Ignore(1, 70829);
        finished.Add(70829);
        Check(Observe(1300) == 0, "主动停止不会因随后的交付而重启");
        Observe(1800, 70830);
        finished.Add(70830);
        Check(watch.Observe(2, [], 2000, finished.Contains) == 0, "更换角色丢弃待确认交付");
        Observe(2200, 70971);
        Observe(2500);
        finished.Add(70971);
        Check(Observe(18000) == 0, "放弃后不接续超期的旧记录");
        Check(Next(70500, [70501, 70825]) is { Id: 70501, Territory: 1224, Issuer: 1049792 } &&
            Next(70501, [70825]) is { Id: 70825, Territory: 1186, Issuer: 1050471, IssuerName.Length: > 0 },
            "阿卡狄亚按国服前置关系跨区接续，不猜测相邻编号或原交付人");
        Check(Next(70500, [70501], [70500, 70501]) == null && Next(70500, [70501], []) == null &&
            Next(70500, [70501], skip: [70501]) == null && Next(70500, [70501], taken: new() { [70500] = 255 }) == null,
            "完成回执、任务日志和本轮暂放记录共同约束续接");
        Check(Next(70500, [70501], taken: new() { [70501] = 1 }) is { Id: 70501, Accepted: true } &&
            Next(70500, [70501], state: p with { Job = 8 }) == null &&
            Next(70500, [70501], state: p with { Level = 90 }) == null,
            "已接续篇继续执行，职业等级未满足时不跨职业接取");
        Check(Next(70473, [70701, 70474])?.Id == 70474 && Next(70473, [70701]) == null &&
            Next(70495, [70496, 70780])?.Id == 70780 && Next(70495, [70496]) == null,
            "主线交付只续主线，不把同时开放的本地支线或编年史当续篇");
        Check(Next(70690, [70709]) == null && Next(70690, [70709], [70480, 70690])?.Id == 70709 &&
            Next(70480, [70709], [70480, 70690]) == null,
            "支线跨地图合流需满足全部前置，单纯主线阶段放行不当作续篇");
        Check(Next(69255, [69256, 69257]) == null &&
            Next(69255, [69256, 69257], taken: new() { [69257] = 1 }) is { Id: 69257, Accepted: true },
            "互斥分支只续已选定的路线");
        uint[] parallel = [70407, 70408, 70409, 70410, 70411, 70412, 70413, 70414];
        Check(Next(70406, parallel, [70400, 70406])?.Id == 70407 &&
            Next(70406, parallel, [70400, 70406, 70407, 70408])?.Id == 70409 &&
            Next(70406, parallel, [70400, 70406], skip: [70407]) == null &&
            Next(70406, parallel, [70400, 70406, 70413])?.Id == 70414,
            "并行主线沿合流条件找另一支最早可做的一步，暂放不重试，合流后继续");
        Check(QuestCatalog.Prerequisites(quests.GetRow(65564), [65659], []) &&
            !QuestCatalog.Prerequisites(quests.GetRow(65564), [], []), "任一前置按分支判断");
        Check(QuestCatalog.Prerequisites(quests.GetRow(67916), [], new() { [67915] = 2 }) &&
            !QuestCatalog.Prerequisites(quests.GetRow(67916), [], new() { [67915] = 1 }),
            "首项前置只要求中间阶段时不必先完成整个任务");
        Check(Item(65575, p) == null && Item(66130, p) != null && Item(65713, p) == null &&
            Item(65789, p) != null && Item(65821, p) == null && Item(65792, p) != null,
            "起始城市与职业互斥分支递归过滤，合流任务仍保留");
        Check(Item(66968, p, [66969]) == null && Item(66968, p, [], new() { [66970] = 1 }) == null,
            "已经接取或完成的互斥任务排除其他分支");
        Check(QuestCatalog.MarkerId(70701, 5165) == 70701 && QuestCatalog.MarkerId(0, 5165) == 70701 &&
            QuestCatalog.MarkerId(70701, 70702) == 0 && QuestCatalog.MarkerId(0, 0) == 0,
            "同一发放人多个任务时严格核对标记编号");
        var first = entries[70701].Item with { CanOffer = true };
        var pending = first with { CanOffer = false, PendingOffer = true };
        var plan = new MapSweep(123, first.Territory);
        Check(plan.Next([pending], [], default, first.Territory) == null &&
            plan.Next([pending], [], default, 399) == null, "目录估算不能启动本地或跨区接取");
        plan.Remember([first]);
        Check(plan.Next([pending], [], default, 399) != null &&
            plan.Next([pending], [], default, first.Territory) == null, "跨区可返回已确认的地图，点击前需重验");
        var reviews = new OfferReviews();
        reviews.Record(first.Id, "发放人只打开服务窗口");
        var denied = reviews.Apply(first, first.AvailableIcon);
        Check(!denied.CanOffer && denied.PendingOffer && plan.Next([denied], [], default, first.Territory) == null &&
            !reviews.Apply(first, first.AvailableIcon).CanOffer, "服务窗口后同一标记反复刷新不能重开");
        plan.TryOffer(first.Id);
        plan.Defer(first.Id, 0);
        plan.Withdraw(first.Id);
        Check(!plan.CanRetry && plan.Next([pending], [], default, 399) == null &&
            plan.Accepted([pending], [new(first.Id, first.Name, 1)]).Length == 1, "撤回失败候选仍接受迟到登记");
        reviews.Apply(pending, 0, fieldVisible: false);
        Check(!reviews.Apply(first, first.AvailableIcon).CanOffer, "过场和事件临时隐藏标记不能解禁");
        reviews.Apply(pending, 0);
        Check(reviews.Apply(first, first.AvailableIcon).CanOffer && plan.TryOffer(first.Id),
            "游戏重新出现可接证据后恢复");
        var second = first with { Id = 70702, Accepted = true, CanOffer = false };
        var prior = first with { Id = 70703, Completed = true, Repeatable = true };
        var locked = first with { Id = 70704, CanOffer = false };
        var other = first with { Id = 70705, Territory = 399 };
        CatalogQuest[] all = [first, second, prior, locked, other];
        var sweep = new MapSweep(7, first.Territory);
        QuestEntry[] journal = [new(70702, second.Name, 2), new(70705, other.Name, 1)];
        Check(sweep.SameOwner(7) && !sweep.SameOwner(9) && sweep.Accepted(all, journal) is [{ Id: 70702 }],
            "地图只提交原地图发放的未完成任务，切换角色不续接");
        sweep.EndRound([70702], [70702]);
        Check(sweep.Deferred == 1 && sweep.Completed == 0 && sweep.Accepted(all, journal).Length == 0,
            "暂放项目保留在日志且本轮不循环");
        Check(sweep.Next(all, journal, default, 399)?.Id == 70701 && sweep.TryOffer(70701) &&
            !sweep.TryOffer(70701) && sweep.Next(all, journal, default, 399) == null,
            "途中跨区仍用启动地图，过滤重复任务、已提交和暂不可接项");
        sweep.EndRound([70701], []);
        Check(sweep.Completed == 1 && sweep.Next([.. all, locked with { CanOffer = true }], journal, default, 399)?.Id == locked.Id,
            "完成前置后检查新解锁的后续任务");
        var offer = new OfferSession(first, new(first.Issuer, 10, first.IssuerName, first.Territory,
            first.Position, GoalKind.Talk, 100, "地图接取"), 100);
        Check(!offer.Matches("无关任务", 70701) && !offer.Matches(first.Name, 70702) &&
            offer.Matches(first.Name, 0) && offer.Matches(first.Name, 70701), "标题与事件必须指向同一任务");
        Check(!offer.Ready("menu", 6, 200) && !offer.Ready("menu", 7, 710) &&
            offer.Ready("menu", 7, 1300), "接取菜单重排需重新确认");
        offer.Sent(OfferAction.Selected, 7, 1300);
        Check(!offer.Ready("menu", 7, 2000) && !offer.Ready("offer", 8, 2100) &&
            offer.Ready("offer", 8, 2600), "选择任务标题后允许接取但不重复选单");
        offer.Sent(OfferAction.Accepted, 8, 2600);
        Check(!offer.Ready("offer", 8, 4000) && !offer.Ready("offer", 8, 5000), "接取请求只提交一次");
        offer.Yield();
        Check(offer.Submitted && offer.Selected && !offer.Ready("offer", 8, 5400),
            "接取中断保留已选标题和提交记录");
        var conflict = new OfferSession(first, offer.Issuer, 100);
        Check(!conflict.Ready("offer", 1, 150), "接取窗口先等待稳定");
        conflict.Yield();
        Check(conflict.Yielded && !conflict.Ready("offer", 1, 1200) &&
            !conflict.Ready("menu", 2, 2400) && !conflict.Ready("menu", 2, 3700),
            "出现其他窗口后仅核对日志，不重复选择标题或提交接取");
        var catalog = new QuestCatalog();
        catalog.SetOwner(7);
        var generation = catalog.Version;
        catalog.SetOwner(7);
        Check(catalog.Version == generation && !catalog.Ready, "同一角色不反复丢弃快照");
        catalog.SetOwner(8);
        catalog.SetOwner(0);
        Check(catalog.Version == generation + 2 && !catalog.Ready && catalog.Rows.Length == 0,
            "切换角色与登出不保留完成记录");
    }


    private static void CheckSheets(string path)
    {
        using var game = new GameData(path, new LuminaOptions
        {
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified,
        });
        var levels = game.Excel.GetSheet<Level>();
        var quests = game.Excel.GetSheet<Quest>();
        ExcelSheet<RawRow> ReadScript(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? NpcName(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        DutyUnlockChecks(game);
        EventItemGroups(game);
        CatalogCoverage(game, quests);
        Examples(quests, levels);
        Rewards(game);
        QuestReader.Site[] Recipient(uint id, byte seq)
        {
            var q = quests.GetRow(id);
            return QuestReader.WithDelivery(q, seq, QuestReader.Resolve(q, seq, levels, ReadScript, NpcName),
                levels, ReadScript, NpcName);
        }
        Check(Recipient(65542, 2) is [{ BaseId: 1000239, Kind: GoalKind.Talk, Confidence: >= 80 }] &&
            Recipient(65543, 255) is [{ BaseId: 1000292, Kind: GoalKind.TurnIn, Confidence: >= 80 }],
            "交付目标含物品名宏时也能找到对应角色");
        Check(Recipient(65546, 2) is [{ Kind: GoalKind.Talk, Confidence: >= 80 }],
            "读取含全角空格的物品编号");
        foreach (var (id, stage) in new (uint, byte)[] { (65546,1), (65737,255), (65825,1), (69586,1) })
        {
            var q = quests.GetRow(id);
            var raw = QuestReader.Resolve(q, stage, levels, ReadScript, NpcName);
            Check(QuestReader.WithDelivery(q, stage, raw, levels, ReadScript, NpcName) == raw,
                "查看装备、穿戴等要求不可当成交物");
        }
        var areas = game.Excel.GetSheet<TerritoryType>();
        bool Duty(uint id, byte sequence) =>
            QuestReader.RequiresDuty(quests.GetRow(id), sequence, levels, areas, ReadScript);
        Check(Duty(70500, 1) && !Duty(70500, 0) && !Duty(70500, 2) && !Duty(70500, 255),
            "爆炸的恶意只在轻量级3需要进本，后续亚纳对话与交付可继续");
        Check(Duty(65620, 4) && Duty(65620, 5) && Duty(67916, 1) && Duty(70182, 3),
            "副本区域、同一讨伐的室外入口、无地点随机任务和多变迷宫均可识别");
        Check(!Duty(71008, 1) && !Duty(71008, 5) && Duty(71008, 6) &&
            !Duty(70964, 5) && !Duty(65774, 4),
            "后续有副本也保留当前野外战斗、剧情和使用道具，危命任务不算副本");
        foreach (var mapBatch in new[] { false, true })
        {
            QuestEntry[] accepted = [new(70500, "爆炸的恶意", 1), new(65620, "冷若霜雪的冰神希瓦", 5),
                new(71008, "发动", 1)];
            var queue = new AcceptedBatch(7, accepted, mapBatch);
            while (!queue.Done && Duty(queue.Current.Id, queue.Current.Sequence)) queue.Finish(false);
            Check(!queue.Done && queue.Current.Id == 71008 && queue.Deferred is [70500, 65620] &&
                queue.Completed == 0 && accepted[0].Sequence == 1,
                "地图和已接列表均连续暂放副本，不计为完成，接着执行普通任务");
        }
        Lumina.Data.Files.LgbFile? LoadLayout(string name) =>
            QuestReader.ValidQuestLayout(game.GetFile(name)?.Data) ? game.GetFile<Lumina.Data.Files.LgbFile>(name) : null;
        foreach (var zone in new ushort[] { 130, 141 })
        {
            var bg = areas.GetRow(zone).Bg.ToString();
            var prefix = "bg/" + bg[..(bg.LastIndexOf('/') + 1)];
            var planner = game.GetFile(prefix + "planner.lgb")?.Data;
            if (planner is { Length: >= 36 } && planner.AsSpan(32, 4).SequenceEqual("LGP1"u8))
                Check(!QuestReader.ValidQuestLayout(planner), "拒绝把新版场景文件的分块标志读成层数");
            var scene = game.GetFile(prefix + "planevent.lgb")!.Data;
            Check(QuestReader.ValidQuestLayout(scene) && !QuestReader.ValidQuestLayout(scene.AsSpan(0, 35)),
                "标准场景布置可以读取，头部截断时提前返回");
            var invalid = scene.ToArray();
            BitConverter.TryWriteBytes(invalid.AsSpan(32), int.MaxValue);
            Check(!QuestReader.ValidQuestLayout(invalid), "拒绝异常层数");
            invalid = scene.ToArray();
            BitConverter.TryWriteBytes(invalid.AsSpan(36), int.MaxValue);
            Check(!QuestReader.ValidQuestLayout(invalid), "拒绝越界场景图层");
        }
        QuestReader.Site[] Search(uint id, byte step, bool missing = false, bool wrong = false)
        {
            var row = quests.GetRow(id);
            var raw = QuestReader.Resolve(row, step, levels, ReadScript, NpcName);
            return QuestReader.WithSearchAreas(row, step, raw, levels, areas,
                path => missing ? null : LoadLayout(path),
                ReadScript, actor => wrong ? "其他人" : NpcName(actor),
                actor => wrong ? "坏掉的探索辅助机？" : game.Excel.GetSheet<EObjName>().GetRowOrDefault(actor)?.Singular.ToString());
        }
        QuestReader.Site[] Named(uint id, byte seq)
        {
            var q = quests.GetRow(id);
            return QuestReader.WithNamedTalkers(q, seq, QuestReader.Resolve(q, seq, levels, ReadScript, NpcName),
                ReadScript, NpcName);
        }
        var named = Named(65855, 2);
        Check(named.Length == 2 && named.All(s => s.AllRequired && s.Kind == GoalKind.Talk) &&
            named.Select(s => s.BaseId).Order().SequenceEqual([1002686u, 1002713u]), "分行点名须分别访谈");
        var partial = new QuestReader.Hints();
        partial.Done.Add(named[0].LevelId);
        Check(QuestReader.Select(named, partial).Single().BaseId == named[1].BaseId, "每人独立的地点完成标记");
        Check(Named(69977, 5) is [{ BaseId: 1039722, AllRequired: false }], "多人同场只访问任务点名的富尔什诺");
        foreach (var (qid, step) in new (uint, byte)[] { (65855, 7), (66245, 1), (68288, 1), (68689, 1),
            (68816, 2), (69500, 1), (69919, 3) })
        {
            var q = quests.GetRow(qid);
            var original = QuestReader.Resolve(q, step, levels, ReadScript, NpcName);
            Check(QuestReader.WithNamedTalkers(q, step, original, ReadScript, NpcName) == original,
                $"不推断带额外条件、同名或数量不明的任务 {qid}");
        }
        var sharedTalk = QuestReader.WithProgressFlags(quests.GetRow(67006), 5, Search(67006, 5), name => game.GetFile(name)?.Data);
        Check(sharedTalk.Length == 3 && sharedTalk.All(s => s.AllRequired && s.Kind == GoalKind.Talk) &&
            QuestReader.Select(sharedTalk, new(), [2, 0, 0, 0, 0, 160]).Single().BaseId == 1009156,
            "同一搜索范围内逐人核实交谈进度");
        var dock = QuestReader.WithProgressFlags(quests.GetRow(70316), 2, Search(70316, 2), name => game.GetFile(name)?.Data);
        Check(dock.Length == 3 && dock.All(s => s is { Kind: GoalKind.Talk, Territory: 135,
            AllRequired: true, Confidence: >= 80 }) && dock.Select(s => s.BaseId).Order().SequenceEqual([1045623u, 1045624u, 1045625u]) &&
            dock.Count(s => s.LevelId == 9910638) == 2 && dock.Single(s => s.LevelId == 9910639).BaseId == 1045624,
            "多搜索区的三人情报任务按实际场景还原，保留重复地点");
        Check(Search(70316, 2, missing: true).All(s => s.BaseId == 0 && !s.AllRequired), "缺场景证据时不交互");
        foreach (var id in new uint[] { 68747, 70081 })
        {
            var other = Search(id, 1);
            Check(other.Length == 3 && other.Select(s => s.LevelId).Distinct().Count() == 2 &&
                other.All(s => s.Kind == GoalKind.Talk && s.AllRequired), "同类多搜索圈采访 " + id);
        }
        var dockHints = new QuestReader.Hints();
        dockHints.Active.UnionWith([9910638, 9910639]);
        Check(QuestReader.Select(dock, dockHints, new byte[6]).Length == 3 &&
            dock.All(s => s.CompletionMask != 0) && dock.Select(s => s.CompletionMask).Distinct().Count() == 3,
            "同一地点的受访者有独立任务进度");
        for (var bits = 0; bits < 8; ++bits)
        {
            byte mask = (byte)(bits << 5);
            var done = (byte)System.Numerics.BitOperations.PopCount((uint)bits);
            var left = QuestReader.Select(dock, dockHints, [done, 0, 0, 0, 0, mask]);
            Check(left.Length == 3 - done && left.All(s => s.ProgressVerified && (mask & s.CompletionMask) == 0),
                "同圈人物独立跳过已询问者 " + bits);
        }
        QuestReader.Site[] Interviews(uint id, byte seq, bool missingScene = false)
        {
            var q = quests.GetRow(id);
            var sites = QuestReader.Resolve(q, seq, levels, ReadScript, NpcName);
            return QuestReader.WithInterviews(q, seq, sites, levels, areas,
                path => missingScene ? null : LoadLayout(path), ReadScript);
        }
        QuestReader.Site[] Company(uint id, byte step)
        {
            var q = quests.GetRow(id);
            return QuestReader.WithProgressFlags(q, step, QuestReader.Resolve(q, step, levels, ReadScript, NpcName),
                name => game.GetFile(name)?.Data);
        }
        Check(Company(70974, 2) is [{ Kind: GoalKind.Talk, BaseId: 1056308, Confidence: >= 80 }],
            "同行开始时主动和唯一同伴交谈");
        var fans = Company(70974, 3);
        Check(fans.Length == 3 && fans.All(s => s.AllRequired && s.Kind == GoalKind.Talk && s.Confidence >= 80) &&
            fans.OrderBy(s => s.BaseId).Select(s => (s.BaseId, (int)s.CompletionMask))
                .SequenceEqual([(1056310u, 128), (1056311u, 64), (1056312u, 32)]),
            "同行的两人不是三名支持者，进度来自当前任务脚本");
        for (var bits = 0; bits < 8; bits++)
        {
            var remaining = QuestReader.Select(fans, new(), [(byte)System.Numerics.BitOperations.PopCount((uint)bits),
                0, 0, 0, 0, (byte)(bits << 5)]);
            Check(remaining.Length == 3 - System.Numerics.BitOperations.PopCount((uint)bits) &&
                remaining.All(s => s.ProgressVerified && (s.CompletionMask & (bits << 5)) == 0),
                "同行对话从未完成名单续接 " + bits);
        }
        Check(Company(70974, 255) is [{ Kind: GoalKind.TurnIn, BaseId: 1049787, Confidence: >= 80 }],
            "同行交付只和任务指定的工作人员对话");
        Check(Company(69639, 3) is { Length: 3 } group && group.All(s => s.AllRequired && s.Kind == GoalKind.Talk) &&
            Company(70531, 2) is { Length: 4 } interviews && interviews.All(s => s.AllRequired && s.Kind == GoalKind.Talk),
            "单同伴的分组对话与收集情报");
        Check(!Company(70713, 2).Any(s => s.Kind == GoalKind.Talk) &&
            !Company(70531, 4).Any(s => s.Kind == GoalKind.Talk) &&
            !QuestReader.Resolve(quests.GetRow(70974), 3, levels, _ => throw new InvalidDataException())
                .Any(s => s.Kind == GoalKind.Talk), "区域触发、寻找和原文缺失不可猜成聊天");
        var residents = Interviews(70704, 1);
        Check(residents.Length == 3 && residents.All(s => s is { Territory: 1186, AllRequired: true,
            Kind: GoalKind.Talk, Confidence: >= 80 }) &&
            residents.Select(s => s.BaseId).Order().SequenceEqual([1051398u, 1051399u, 1051400u]),
            "听取三位市民的要求，不把交付人列为第四位");
        Check(QuestReader.WithProgressFlags(quests.GetRow(70704), 1, residents,
            name => game.GetFile(name)?.Data).All(s => s.CompletionMask == 0),
            "独立计数不能猜成单一累计进度");
        for (var bits = 0; bits < 8; bits++)
        {
            var h = new QuestReader.Hints();
            for (var i = 0; i < residents.Length; i++)
                if ((bits & 1 << i) != 0) h.Done.Add(residents[i].LevelId);
            var pending = QuestReader.Select(residents, h);
            Check(pending.Length == 3 - System.Numerics.BitOperations.PopCount((uint)bits) &&
                pending.All(s => !h.Done.Contains(s.LevelId)), "按各自完成地点过滤受访者 " + bits);
        }
        var station = QuestReader.WithProgressFlags(quests.GetRow(66094), 3, Interviews(66094, 3),
            name => game.GetFile(name)?.Data);
        Check(station.Length == 3 && station.All(s => s.AllRequired && s.CompletionMask != 0) &&
            QuestReader.Select(station, new(), [2, 0, 0, 0, 0, 160]) is [{ CompletionMask: 64, ProgressVerified: true }],
            "有逐人进度的收集情报任务可直接排除已问过的角色");
        Check(Interviews(70360, 3) is { Length: > 1 } people && people.All(s => s.AllRequired) &&
            Interviews(70704, 1, true).All(s => !s.AllRequired), "核对常驻居民或任务场景数据，缺少布置时不扩大对象范围");
        foreach (var (id, seq) in new (uint, byte)[] { (65856, 2), (69644, 3), (68901, 2), (69718, 1),
            (68379, 1), (70911, 3), (70911, 4), (69840, 1) })
        {
            var q = quests.GetRow(id);
            var raw = QuestReader.Resolve(q, seq, levels, ReadScript, NpcName);
            Check(QuestReader.WithInterviews(q, seq, raw, levels, areas,
                LoadLayout, ReadScript) == raw,
                $"不把交物、特殊行为或附加条件当作逐人询问 {id}/{seq}");
        }
        foreach (var invalid in new[] { "在旅店展示凭证收集情报", "向店员询问情况，随后交付物品", "在街道使用道具打听情报",
            "偷听居民的谈话", "和朋友交谈后进行战斗", "在广场收集情报 后续任务" })
            Check(!QuestReader.InterviewInstruction(invalid), "排除混合指令 " + invalid);
        Check(QuestReader.InterviewInstruction("听取新配发装备使用者的意见") &&
            QuestReader.InterviewInstruction("向市民询问情况"), "按询问语义区分人名和物品操作");
        QuestReader.StoryEntrance? Entrance(uint id, byte seq) =>
            QuestReader.FindEntrance(quests.GetRow(id), seq, Search(id, seq), levels, areas, ReadScript);
        const string question = "要前往阿卡狄亚协会的休息室吗？";
        Check(Entrance(70496, 1) is { Destination: 1224, Question: question } &&
            Entrance(70825, 5) is { Destination: 1224, Question: question } &&
            Entrance(70286, 1) is { Destination: 844, Question: "要前往观星室吗？" },
            "用任务原文、接引人和下一阶段的非副本房间核对入口");
        Check(Entrance(70496, 2) == null && Entrance(70496, 255) == null && Entrance(68464, 4) == null,
            "已在屋内、交付和副本相关场景不授权入口");
        var guide = new Objective(1049787, 17, "工作人员", 1186, new(1, 2, 3), GoalKind.Talk, 90, "",
            GateTo: 1224, GatePrompt: question);
        Check(AreaGate.Confirm(guide, question) && !AreaGate.Confirm(guide, "要前往休息室吗？") &&
            !AreaGate.Confirm(guide with { ObjectId = 0 }, question) &&
            !AreaGate.Confirm(guide with { GateTo = 0 }, question) &&
            !AreaGate.Confirm(guide with { GatePrompt = null }, question) &&
            !AreaGate.Confirm(guide with { Kind = GoalKind.TurnIn }, question), "仅确认本次入口对应的完整原文");
        foreach (var invalid in new[] { "要前往休息室吗？确认", "要支付100金币前往休息室吗？", "要前往战斗场吗？",
            "要前往需要支付金币的休息室吗？", "要前往副本：测试的休息室吗？" })
            Check(!QuestReader.EntranceQuestion(invalid, "休息室"), "排除费用和其他场景 " + invalid);
        Check(Search(65748, 3).Single() is { Kind: GoalKind.Talk, BaseId: 1010607, Confidence: >= 80 },
            "单人区域定位佩利姆·哈乌利姆");
        Check(Search(65748, 4).Single() is { Kind: GoalKind.Talk, BaseId: 1010611, Confidence: >= 80 },
            "区域限定词后核对农妇的完整名称");
        Check(Search(65581, 4).Single() is { Kind: GoalKind.Interact, BaseId: 2004629, Confidence: >= 80 } tent &&
            Math.Abs(System.Numerics.Vector3.Distance(tent.Position,
                QuestReader.Resolve(quests.GetRow(65581), 4, levels).Single().Position) - 25.345f) < .05f,
            "按场景布置定位帐篷，避免在搜索圈中心等待");
        Check(Search(65776, 2).Single() is { Kind: GoalKind.Interact, BaseId: 2004847 },
            "明确搜索指令末尾允许单个表格占位符");
        Check(Search(65748, 3, missing: true).Single().Kind == GoalKind.Unknown &&
            Search(65748, 3, wrong: true).Single().Kind == GoalKind.Unknown,
            "缺失场景或人物姓名冲突不提升目标");
        Check(Search(65771, 3).Single().Kind == GoalKind.Unknown &&
            Search(69561, 3).Single().Kind == GoalKind.Unknown, "特殊动作和任务搜索器区域不提升");
        Check(Search(69586, 1).All(s => !s.AllRequired && s.BaseId == 0), "不能单点推断多件任务物品");
        var stones = QuestReader.WithProgressFlags(quests.GetRow(69087), 1, Search(69087, 1), name => game.GetFile(name)?.Data);
        Check(stones.Length == 3 && stones.All(s => s is { LevelId: 7960476, AllRequired: true, Kind: GoalKind.Interact }) &&
            stones.Select(s => s.Position).Distinct().Count() == 3 &&
            stones.OrderBy(s => s.BaseId).Select(s => (s.BaseId, (int)s.CompletionMask))
                .SequenceEqual([(2010357u, 128), (2010358u, 64), (2010359u, 32)]), "一个搜索圈内按三个实物分别识别进度");
        var nearStone = new Objective(2010357, 0, "石子", 814, new(1, 2, 3), GoalKind.Interact, 88, "", true, true);
        var activeStone = nearStone with { DataId = 2010359, ObjectId = 42, Position = new(10, 2, 3) };
        Check(Expedition.Choose([nearStone, activeStone], 814, nearStone.Position) == activeStone &&
            Expedition.Choose([activeStone, nearStone], 814, nearStone.Position) == activeStone,
            "共用地图标记时优先选择仍可交互的实物");
        for (var bits = 0; bits < 8; bits++)
        {
            var shared = new QuestReader.Hints();
            shared.Active.Add(7960476);
            shared.Map.Add(7960476);
            var count = (byte)System.Numerics.BitOperations.PopCount((uint)bits);
            shared.Counts.Add((count, 3));
            var remaining = QuestReader.Select(stones, shared, [count, 0, 0, 0, 0, (byte)(bits << 5)]);
            Check(remaining.Length == 3 - count && remaining.All(s => s.ProgressVerified &&
                (s.CompletionMask & bits << 5) == 0), "同圈采集任意顺序 " + bits);
            Check(QuestReader.Select(stones, shared).All(s => !s.ProgressVerified), "同圈标记不能证明单件完成");
        }
        Check(QuestReader.Select(stones, new(), [1, 0, 0, 0, 0, 0]).All(s => s.Confidence < 80),
            "采集计数与逐件进度冲突时等待刷新");
        Check(Search(71021, 7) is [{ Kind: GoalKind.Interact, BaseId: 2015411, AllRequired: false }],
            "寻找探索辅助机时排除魔导兵器和枯木");
        Check(Search(69087, 1, missing: true).Single().Kind == GoalKind.Unknown &&
            Search(71021, 7, wrong: true).Single().Kind == GoalKind.Unknown &&
            Search(69240, 1).Single().Kind == GoalKind.Unknown && Search(70417, 4).Single().Kind == GoalKind.Unknown,
            "缺少场景、同名干扰和不明单件要求均保留搜索圈");
        Check(!QuestReader.SearchLayer("QST_JobNin3001_001", "QST_JobNin300") &&
            QuestReader.SearchLayer("QST_JOBNIN300_001", "QST_JobNin300"), "完整任务图层名边界");
        foreach (var invalid in new[] { "寻找并使用", "调查并战斗", "调查后交付", "寻找后等待", "调查解开谜题", "寻找并解谜", "调查后提交" })
            Check(!QuestReader.SearchInstruction(invalid, false, null, false), "拒绝特殊指令 " + invalid);
        Check(!QuestReader.SearchInstruction("和佩利姆对话", true, "佩利姆", true) &&
            !QuestReader.SearchInstruction("寻找可疑目标后讨伐", false, null, false),
            "拒绝不完整姓名和复合任务");
        foreach (var hop in new (ushort From, ushort To, ushort Expected)[] {
            (814, 896, 895), (895, 896, 896), (896, 814, 895), (895, 814, 814) })
        {
            var route = AreaGate.Next(hop.From, [new(0, 0, "", hop.To, new(1, 1, 1), GoalKind.Interact, 90, "")], true);
            Check(route is { } link && link.To == hop.Expected &&
                game.Excel.GetSheet<EObjName>().GetRow(link.Actor).Singular.ToString() == link.Title &&
                game.Excel.GetSheet<Warp>().GetRow(link.Actor switch
                {
                    2010829 => 131348u, 2010832 => 131349u, 2010830 => 131350u, _ => 131351u
                }).Question.ToString() == $"要{link.Title}吗？" &&
                (link.Level == 0 || levels.GetRow(link.Level).Object.RowId == link.Actor &&
                    levels.GetRow(link.Level).Territory.RowId == link.From), "坑道与工厂双向入口核查");
        }
        var ruins = quests.GetRow(69586);
        var search = QuestReader.Resolve(ruins, 1, levels);
        string? Background(ushort area) => game.Excel.GetSheet<TerritoryType>().GetRowOrDefault(area)?.Bg.ToString();
        var zoo = quests.GetRow(70714);
        var circle = QuestReader.Resolve(zoo, 2, levels);
        var entryPoint = levels.GetRow(10500052);
        var fight = QuestReader.WithFieldCombat(zoo, 2, circle, levels);
        Check(fight is [{ Kind: GoalKind.Fight, BaseId: 0, Confidence: >= 80, LevelId: 10500064 }] &&
            fight[0].Position == new System.Numerics.Vector3(entryPoint.X, entryPoint.Y, entryPoint.Z) &&
            System.Numerics.Vector3.Distance(fight[0].Position, circle[0].Position) > 50 &&
            QuestReader.EnemyBaseIds(zoo, 2, 1192, levels) is [17686] &&
            QuestReader.EnemyBaseIds(zoo, 3, 1192, levels).Length == 0 &&
            QuestReader.EnemyBaseIds(zoo, 2, 1186, levels).Length == 0,
            "同一阶段三个怪物点交叉验证实际触发区，换区或推进后不再锁定");
        Check(QuestReader.EnemyBaseIds(quests.GetRow(67398), 1, 400, levels) is [4036],
            "普通野怪的名称编号不作为战斗对象编号");
        QuestReader.Site[] CombatSites(uint id, byte step)
        {
            var q = quests.GetRow(id);
            return QuestReader.Select(QuestReader.WithFieldCombat(q, step,
                QuestReader.Resolve(q, step, levels, ReadScript, NpcName), levels), new());
        }
        var eggs = CombatSites(67378, 1);
        var crabs = CombatSites(65935, 1);
        Check(crabs is [{ LevelId: 3925125, Territory: 134, Kind: GoalKind.Fight, RoamingHunt: true }] &&
            QuestReader.EnemyBaseIds(quests.GetRow(65935), 1, 134, levels) is [326] &&
            QuestReader.EnemyBaseIds(quests.GetRow(65935), 255, 134, levels).Length == 0,
            "只有讨伐阶段可用当前地图的游荡目标补充区域高度");
        Check(!fight[0].RoamingHunt && eggs.All(s => !s.RoamingHunt),
            "已核实的刷怪触发点不能被附近目标替代");
        Check(eggs.Length == 3 && eggs.All(s => s is { LevelId: 5887589, Kind: GoalKind.Fight,
                Alternatives: true, Confidence: >= 80 }) && eggs.Select(s => s.Position).Distinct().Count() == 3,
            "同一搜索圈可关联多个真实的刷怪触发区");
        var machines = CombatSites(67482, 1);
        Check(machines.Length == 3 && machines.Select(s => s.LevelId).Distinct().Count() == 3 &&
            machines.All(s => s is { Kind: GoalKind.Fight, Alternatives: true, Confidence: >= 80 } &&
                s.Position.Y > 77 && s.Position.Y < 79), "多个独立搜索区分别使用真实触发高度");
        Check(CombatSites(67480, 1) is { Length: 3 } hunting &&
            hunting.All(s => s is { Kind: GoalKind.Fight, Alternatives: true, Confidence: >= 80 }) &&
            QuestReader.EnemyBaseIds(quests.GetRow(67480), 1, 399, levels) is [4033],
            "同一种普通怪有多个活动区域时允许轮换");
        Check(CombatSites(65561, 1) is [{ Kind: GoalKind.Fight, Confidence: >= 80 }] &&
            QuestReader.EnemyBaseIds(quests.GetRow(65557), 2, 148, levels).Order().SequenceEqual([37u, 47u, 49u]) &&
            QuestReader.EnemyBaseIds(quests.GetRow(65855), 3, 135, levels).Length == 0,
            "低等级讨伐绑定各自的任务栏位，排除与实际刷怪记录不符的编号");
        Check(CombatSites(65571, 1) is [{ Kind: GoalKind.Interact }] &&
            QuestReader.EnemyBaseIds(quests.GetRow(65571), 1, 148, levels) is [142] &&
            QuestReader.EnemyBaseIds(quests.GetRow(65571), 1, 135, levels).Length == 0,
            "调查后刷怪保留原交互点，怪物记录只在该地点所在地图有效");
        var papers = quests.GetRow(70715);
        var areasToSearch = QuestReader.Resolve(papers, 1, levels);
        var choices = QuestReader.WithEventObjects(papers, 1, areasToSearch, levels, Background,
            LoadLayout, ReadScript);
        Check(choices.Select(s => s.BaseId).SequenceEqual([2013913u, 2013914u, 2013915u]) &&
            QuestReader.Select(choices, new()).All(s => s is { Kind: GoalKind.Interact, Confidence: >= 80,
                Alternatives: true, AllRequired: false }) && Math.Abs(choices[0].Position.X - 226f) < .1f,
            "多个搜索圈只需一张图纸，逐处前往纸片的真实位置");
        Check(QuestReader.WithEventObjects(papers, 1, areasToSearch, levels, Background,
            LoadLayout, _ => throw new InvalidDataException()) == areasToSearch,
            "任务宏丢失不能把多个地点当成可任选");
        var books = quests.GetRow(70711);
        var volumes = QuestReader.WithEventObjects(books, 1, QuestReader.Resolve(books, 1, levels), levels, Background,
            LoadLayout, ReadScript);
        Check(volumes.Length == 3 && volumes.All(s => s is { AllRequired: true, Alternatives: false,
            Kind: GoalKind.Interact, BaseId: >= 2013901 and <= 2013903 }), "三本书仍需全部回收");
        var lamps = Search(70712, 2);
        Check(Search(70712, 1) is [{ Kind: GoalKind.Interact, BaseId: 2013904 }] &&
            lamps.Select(s => s.BaseId).Order().SequenceEqual([2013905u, 2013906u, 2013907u, 2013908u]) &&
            lamps.All(s => s is { Alternatives: true, AllRequired: false, Kind: GoalKind.Interact }) &&
            Search(70712, 3) is [{ Kind: GoalKind.Interact, BaseId: 2013909 }] &&
            Search(70712, 255) is [{ Kind: GoalKind.TurnIn, BaseId: 1050622 }],
            "寻找解谜线索按阶段定位木箱、候选街灯、花盆和最后的交付角色");
        var fountain = quests.GetRow(70710);
        var water = QuestReader.Resolve(fountain, 3, levels);
        var items = game.Excel.GetSheet<EventItem>();
        Check(QuestReader.WithEventItem(fountain, 3, water, levels, ReadScript, items) is
            [{ Kind: GoalKind.Interact, BaseId: 2013899, EventItemId: 2003566, Confidence: >= 80 }],
            "使用任务道具时原文地点和古老金币的宏都必须匹配");
        Check(QuestReader.WithEventItem(fountain, 2, water, levels, ReadScript, items) == water &&
            QuestReader.WithEventItem(fountain, 3, water, levels, _ => throw new InvalidDataException(), items) == water &&
            QuestReader.WithEventItem(fountain, 3, water, levels,
                _ => ReadScript($"quest/{(ushort)papers.RowId / 100:000}/{papers.Id}"), items) == water,
            "道具条件跨阶段、缺失脚本或脚本不对应时都不使用");
        var salvage = QuestReader.WithEventObjects(ruins, 1, search, levels, Background,
            LoadLayout);
        Check(salvage.Length == 2 && salvage.All(s => s.AllRequired && s.Territory == 896 &&
            s.Kind == GoalKind.Interact && s.Confidence >= 80) && salvage[0].BaseId == 2011456 &&
            salvage[1].BaseId == 2011457 && Math.Abs(salvage[0].Position.Z + 307.876f) < 0.05f &&
            Math.Abs(salvage[1].Position.X + 643.469f) < 0.05f, "复制工厂废墟按实物位置调查两件机械残骸");
        var collected = new QuestReader.Hints();
        var flagged = QuestReader.WithProgressFlags(ruins, 1, salvage, name => game.GetFile(name)?.Data);
        Check(flagged[0].CompletionMask == 128 && flagged[1].CompletionMask == 64 &&
            QuestReader.Select(flagged, new(), [1, 0, 0, 0, 0, 128]).Single().BaseId == 2011457,
            "残骸拾取进度取自当前任务的逐件标志");
        collected.Done.Add(salvage[0].LevelId);
        Check(QuestReader.Select(salvage, collected).Single().BaseId == 2011457, "已拾取残骸不再访问");
        Check(QuestReader.WithEventObjects(ruins, 1, search, levels, Background, _ => null) == search,
            "缺少场景布置时不推断实物位置");
        Check(QuestReader.Resolve(ruins, 255, levels).Single() is { Kind: GoalKind.TurnIn, BaseId: 1036042,
            Territory: 814, Confidence: >= 80 }, "残骸交给古姆拉村的悲观的村民");
        DialogueObjectives(quests, levels, ReadScript, NpcName);
        VillagerProgress(game, quests.GetRow(69572), levels, ReadScript, NpcName);
        DialogueSheets(game, quests);
        StoryScenes(game, quests);
        CheckHints(QuestReader.Resolve(quests.GetRow(65542), 1, levels).Single());
        var entry = new QuestEntry(65542, "", 1);
        var row = quests.GetRow(entry.Id);
        var level = QuestReader.Resolve(row, entry.Sequence, levels).Single().LevelId;
        var liveLevel = new QuestReader.Hints();
        liveLevel.Active.Add(level);
        Check(QuestReader.Select(QuestReader.Recover(entry, null, liveLevel, levels), liveLevel).Single()
            is { Kind: GoalKind.Unknown, Confidence: 75 }, "任务表缺行时当前任务栏只能授权前往");
        Check(QuestReader.Recover(entry, row, liveLevel, levels).Single() is { Kind: GoalKind.Talk, Confidence: >= 80 },
            "缺少静态地点时用当前任务栏与对话监听恢复交互");
        Check(QuestReader.Recover(entry, quests.GetRow(69572), liveLevel, levels).Length == 0, "拒绝错误任务行");
        liveLevel.Done.Add(level);
        Check(QuestReader.Recover(entry, row, liveLevel, levels).Length == 0, "恢复目标也排除已完成地点");
        Check(QuestReader.Select(QuestReader.Resolve(row, 2, levels), new()).Single() is { Kind: GoalKind.Special, Confidence: 75 },
            "特殊地点可先前往，不授权普通对话");

        var total = 0;
        var stages = 0;
        var located = 0;
        var trusted = 0;
        var hasTrustedStage = 0;
        var visits = 0;
        int confirmedByScript = 0, groups = 0, groupMembers = 0, trackedGroups = 0;
        var byKind = new Dictionary<GoalKind, int>();
        var empty = new QuestReader.Hints();
        foreach (var quest in quests)
        {
            if (quest.Name.IsEmpty || quest.RowId < 65536) continue;
            ++total;
            var sequences = new HashSet<byte>();
            foreach (var todo in quest.TodoParams)
                if (todo.ToDoCompleteSeq != 0) sequences.Add(todo.ToDoCompleteSeq);

            var before = trusted;
            foreach (var sequence in sequences)
            {
                ++stages;
                var context = $"任务 {quest.RowId} 阶段 {sequence}";
                var sites = QuestReader.Resolve(quest, sequence, levels, ReadScript, NpcName);
                var selected = QuestReader.Select(sites, empty);
                if (selected.Length > 1 && selected.Any(s => s.Confidence >= 80))
                {
                    Check(selected.All(s => s.AllRequired && s.Kind == GoalKind.Talk && s.Confidence >= 80 &&
                            s.Territory == selected[0].Territory) &&
                        selected.Select(s => s.BaseId).Distinct().Count() == selected.Length,
                        $"{context} 多人任务须为同区且各有不同的必访对话角色");
                    groups++;
                    groupMembers += selected.Length;
                    var bound = QuestReader.WithProgressFlags(quest, sequence, sites, name => game.GetFile(name)?.Data);
                    if (bound.Any(s => s.CompletionMask != 0))
                    {
                        Check(bound.All(s => System.Numerics.BitOperations.IsPow2((uint)s.CompletionMask)) &&
                            bound.Select(s => s.CompletionMask).Distinct().Count() == bound.Length,
                            $"{context} 逐人进度必须是完整且一一对应的标志位");
                        trackedGroups++;
                    }
                }
                if (selected.Length > 0) ++located;
                Check(selected.Select(s => s.LevelId).Distinct().Count() == selected.Length, $"{context} 有重复地点");
                foreach (var site in selected)
                {
                    Check(site.LevelId > 0 && site.Territory > 0 && QuestReader.Valid(site.Position), $"{context} 无效坐标");
                    if (site.Kind == GoalKind.Visit)
                    {
                        ++visits;
                        var live = new QuestReader.Hints();
                        live.Map.Add(site.LevelId);
                        var confirmed = QuestReader.Select(sites, live).Single();
                        Check(site.Confidence < 80 && confirmed.LevelId == site.LevelId && confirmed.Confidence >= 80,
                            $"{context} 到访必须依赖当前标记确认");
                    }
                    if (site.Confidence < 80 || site.AllRequired) continue;
                    Check(selected.Length == 1 && site.Kind is GoalKind.Talk or GoalKind.TurnIn or GoalKind.Interact,
                        $"{context} 静态数据不足以独立确定交互");
                    if (QuestReader.Resolve(quest, sequence, levels).Single(s => s.LevelId == site.LevelId).Kind == GoalKind.Special)
                        ++confirmedByScript;
                    if (site.Kind == GoalKind.TurnIn)
                        Check(sequence == byte.MaxValue && site.BaseId == quest.TargetEnd.RowId, $"{context} 错误交付对象");
                    ++trusted;
                    byKind[site.Kind] = byKind.GetValueOrDefault(site.Kind) + 1;
                }
            }
            if (trusted > before) ++hasTrustedStage;
        }
        Check(visits > 0, "未检出任何有效到访区域");
        Console.WriteLine($"国服 {total:N0} 个任务，{stages:N0} 个阶段，{located:N0} 个阶段含地点。");
        Console.WriteLine($"{hasTrustedStage:N0} 个任务至少有一个阶段存在唯一可信目标，共 {trusted:N0} 个阶段，其中任务原文补证 {confirmedByScript:N0} 个。");
        Console.WriteLine($"另有 {groups:N0} 个同区逐人对话阶段，共 {groupMembers:N0} 位必访角色。");
        Console.WriteLine($"其中 {trackedGroups:N0} 个阶段可通过客户端任务变量核实逐人进度。");
        Console.WriteLine($"对话 {byKind[GoalKind.Talk]:N0}，调查 {byKind[GoalKind.Interact]:N0}，" +
                          $"交付 {byKind[GoalKind.TurnIn]:N0}。另有 {visits} 个到访候选需要实时标记。");
    }

    private static void DialogueObjectives(ExcelSheet<Quest> quests, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> script, Func<uint, string?> npcName)
    {
        QuestReader.Site[] From(uint id, byte stage) =>
            QuestReader.Resolve(quests.GetRow(id), stage, levels, script, npcName);

        var quest = quests.GetRow(69572);
        Check(From(69572, 3).Single() is { BaseId: 1035133, Territory: 895, Kind: GoalKind.Talk, Confidence: >= 80 },
            "村民们的想法第三阶段可根据原文与同阶段监听核实跨区对话");
        Check(QuestReader.Resolve(quest, 3, levels, _ => throw new IOException(), npcName).Single().Kind == GoalKind.Special,
            "任务原文不可用时保留原有分类");
        Check(QuestReader.Resolve(quest, 3, levels, script, _ => "其他角色").Single().Kind == GoalKind.Special,
            "不同角色的任务文字不能补证");
        Check(From(66975, 2).Single().Kind == GoalKind.Talk && From(66976, 3).Single().Kind == GoalKind.Special,
            "同一 NPC 与行为编号，原文只支持对话，不支持交付");
        Check(!QuestReader.TalkInstruction("和商人交易后，再和老爹对话", "老爹", false) &&
            !QuestReader.TalkInstruction("和矮人族老爹对话", "老爹", false) &&
            !QuestReader.TalkInstruction("将物品交给老爹", "老爹", false), "拒绝复合、片段匹配或非对话目标");

        var all = From(69572, 5);
        var hints = new QuestReader.Hints();
        var pending = QuestReader.Select(all, hints);
        Check(pending.Length == 5 && pending.All(s => s.AllRequired &&
            s.Territory == 895 && s.Kind == GoalKind.Talk && s.Confidence >= 80), "五个村民均须对话");
        hints.Active.Add(all[0].LevelId);
        hints.Map.Add(all[0].LevelId);
        Check(QuestReader.Select(all, hints).Length == 5, "只显示一个标记时不丢失其他必访角色");
        hints.Done.Add(all[0].LevelId);
        Check(QuestReader.Select(all, hints).Length == 4 && QuestReader.Select(all, hints).All(s => s.BaseId != all[0].BaseId),
            "过时的地图或任务栏标记不能恢复已完成的目标");
        hints.Map.Add(all[1].LevelId);
        hints.Active.Add(all[2].LevelId);
        Check(QuestReader.Select(all, hints).All(s => s.Confidence < 80), "必访组也要保留冲突保护");
        hints.Done.UnionWith(all.Select(s => s.LevelId));
        Check(QuestReader.Select(all, hints).Length == 0, "全部完成后不再尝试对话");
        Check(From(65856, 2).All(s => !s.AllRequired), "物品交付不能因为数量与地点相等就按逐人对话执行");
        Check(QuestReader.Select(QuestReader.Resolve(quest, 5, levels), new()).All(s => s.Confidence < 80),
            "没有原文印证时保留多地点保护");
    }

    private static void VillagerProgress(GameData game, Quest quest, ExcelSheet<Level> levels,
        Func<string, ExcelSheet<RawRow>> text, Func<uint, string?> npcName)
    {
        var all = QuestReader.Resolve(quest, 5, levels, text, npcName);
        byte[]? Load(string path) => game.GetFile(path)?.Data;
        var bound = QuestReader.WithProgressFlags(quest, 5, all.Reverse().ToArray(), Load);
        var ordered = bound.OrderBy(s => s.BaseId).ToArray();
        Check(ordered.Select(s => s.BaseId).SequenceEqual(new uint[] { 1035144, 1035145, 1035146, 1035147, 1035148 }) &&
            ordered.Select(s => s.CompletionMask).SequenceEqual(new byte[] { 128, 64, 32, 16, 8 }),
            "按任务原生提示条件核实五人进度，改变地点顺序不影响角色与标志位的对应");
        foreach (var state in Enumerable.Range(0, 32))
        {
            var count = System.Numerics.BitOperations.PopCount((uint)state);
            var pending = QuestReader.Select(bound, new(), [(byte)(0xA0 | count), 1, 2, 3, 4, (byte)(state << 3 | 3)]);
            Check(pending.Length == 5 - count && pending.All(s => s.ProgressVerified && s.Confidence >= 80) &&
                pending.Select(s => s.BaseId).Order().SequenceEqual(
                    ordered.Where((_, i) => (state & (16 >> i)) == 0).Select(s => s.BaseId)),
                "无会话历史、无地图标记时正确识别全部五人进度组合，忽略不相关任务变量");
        }
        var hints = new QuestReader.Hints();
        hints.Active.Add(ordered[4].LevelId);
        hints.Map.Add(ordered[4].LevelId);
        var afterTalk = QuestReader.Select(bound, hints, [1, 0, 0, 0, 0, 8]);
        Check(afterTalk.Length == 4 && afterTalk.All(s => s.ProgressVerified && s.BaseId != ordered[4].BaseId),
            "交谈过的目标不受滞后标记影响");
        Check(QuestReader.Select(bound, hints, [2, 0, 0, 0, 0, 8]).All(s => !s.ProgressVerified && s.Confidence < 80),
            "任务计数与标志位不同步时等待刷新");
        hints.Counts.Add((4, 5));
        Check(QuestReader.Select(all, hints).Single() is { BaseId: 1035148, ProgressVerified: true },
            "任务栏数量及两个完整标记集合共同确认最后一人");
        Check(QuestReader.Select(bound, hints, [4, 0, 0, 0, 0, 120]).Single() is { ProgressVerified: false, Confidence: < 80 },
            "两个渠道对剩余目标意见冲突时不自动前往");
        hints.Map.Clear();
        Check(QuestReader.Select(all, hints).Length == 5, "缺少独立交叉核对时单个标记不能排除其余目标");
        Check(QuestReader.WithProgressFlags(quest, 6, all, Load).All(s => s.CompletionMask == 0) &&
            QuestReader.WithProgressFlags(quest, 5, all, name => Load(name)?[..128]).All(s => s.CompletionMask == 0) &&
            QuestReader.WithProgressFlags(quest, 5, all, _ => null).All(s => s.CompletionMask == 0),
            "阶段错误、脚本损坏或缺失时均不可假定标志位映射");
    }

    private static void OfferMenu(GameData game, Quest quest)
    {
        var sheet = game.Excel.GetSheet<RawRow>(null, $"quest/{(ushort)quest.RowId / 100:000}/{quest.Id}");
        var speaker = game.Excel.GetSheet<ENpcResident>().GetRow(quest.IssuerStart.RowId).Singular.ToString();
        var answers = new QuestAnswers();
        var dialogue = new QuestDialogue();
        List<(string Key, string Text)> rows = [];
        foreach (var line in sheet)
        {
            var key = line.ReadStringColumn(0).ToString();
            var text = QuestInteraction.ScriptBody(line.ReadStringColumn(1).AsSpan(), "测试冒险者");
            answers.Read(key, text);
            dialogue.Read(key, text);
            rows.Add((key, text));
        }
        var q = rows.FindIndex(r => r.Key.Contains("_Q1_", StringComparison.Ordinal));
        Check(q >= 2 && q + 3 < rows.Count, "接取问答和三项回答可读");
        dialogue.Observed(speaker, rows[q - 1].Text);
        Check(QuestInteraction.CanAnchor(true, GoalKind.Unknown, 0) &&
            !QuestInteraction.CanAnchor(false, GoalKind.Unknown, 0) && dialogue.NextQuestionRow == q,
            "接取时发放人离开对象表，仍保留已核实的对白题号");
        string[] labels = [rows[q + 3].Text, rows[q + 2].Text, rows[q + 1].Text];
        Check(QuestInteraction.OfferQuestion(true, true, true, true, false, 0, 0, 1000, 1380) &&
            QuestInteraction.StoryChoice(answers, labels, rows[q].Text, 1, QuestInteraction.Proof.AcceptanceStory,
                -1, true, out var pick) == 2 && pick?.Question == q &&
            QuestInteraction.StoryChoice(answers, labels, "", 2, QuestInteraction.Proof.AcceptanceStory,
                q, true, out _) == 0, "接取阶段未返回事件编号时按剧本作答，兼容丢失题号和重新排序");
    }

    private static void VillagerMenus(GameData game, Quest quest)
    {
        var script = game.Excel.GetSheet<RawRow>(null, $"quest/{(ushort)quest.RowId / 100:000}/{quest.Id}");
        var speakers = game.Excel.GetSheet<ENpcResident>();
        var answers = new QuestAnswers();
        var dialogue = new QuestDialogue();
        List<(string Key, string Text)> rows = [];
        // Mirror LoadText exactly. Do not compact empty rows, headers or choices.
        foreach (var line in script)
        {
            var key = line.ReadStringColumn(0).ToString();
            var text = QuestInteraction.ScriptBody(line.ReadStringColumn(1).AsSpan(), "测试冒险者");
            answers.Read(key, text);
            dialogue.Read(key, text);
            rows.Add((key, text));
        }
        for (var n = 6; n <= 10; n++)
        {
            var question = rows.FindIndex(row => row.Key.EndsWith($"_Q{n}_000_000", StringComparison.Ordinal));
            Check(question > 0 && question + 3 < rows.Count &&
                rows[question + 1].Key.EndsWith($"_A{n}_000_001", StringComparison.Ordinal) &&
                rows[question + 2].Key.EndsWith($"_A{n}_000_002", StringComparison.Ordinal),
                $"村民 Q{n} 有两个紧邻的完整答复");
            var speaker = speakers.GetRow((uint)(1035144 + n - 6)).Singular.ToString();
            var prompt = rows[question].Text;
            string[] labels = [rows[question + 1].Text, rows[question + 2].Text];
            string[] reversed = [labels[1], labels[0]];
            dialogue.Observed(speaker, rows[question - 1].Text);
            var anchor = dialogue.NextQuestionRow;
            Check(anchor == question, $"村民 Q{n} 的上一页能唯一定位问题");
            Check(answers.Match(labels, "", 0, anchor) == -1 &&
                answers.Match(labels, "", 1, anchor) == 0 && answers.Match(labels, "", 2, anchor) == 1,
                $"村民 Q{n} 普通菜单无标题时仍遵守回复偏好");
            Check(answers.Match(reversed, prompt, 1, anchor) == 1 &&
                answers.Match(reversed, prompt, 2, anchor) == 0, $"村民 Q{n} 反序菜单按原文映射");
            var other = rows.FindIndex(row => row.Key.EndsWith($"_Q{(n == 10 ? 6 : n + 1)}_000_000", StringComparison.Ordinal));
            Check(answers.Match([rows[other + 1].Text, rows[other + 2].Text], "", 1, anchor) == -1 &&
                answers.Match([labels[0], rows[other + 2].Text], "", 1, anchor) == -1 &&
                answers.Match([labels[0]], "", 1, anchor) == -1, $"村民 Q{n} 拒绝串题、混拼与不完整选项");
            dialogue.Break();
            Check(dialogue.NextQuestionRow == -1 && answers.Match(labels, "", 1, dialogue.NextQuestionRow) == -1,
                $"村民 Q{n} 已释放的对白不再授权选项");
        }
    }

    private static void DialogueSheets(GameData game, ExcelSheet<Quest> quests)
    {
        QuizSheets(game, quests);
        VillagerMenus(game, quests.GetRow(69572));
        OfferMenu(game, quests.GetRow(70708));
        var dwarfTask = quests.GetRow(69090);
        var levelRows = game.Excel.GetSheet<Level>();
        string? ActorName(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        ExcelSheet<RawRow> TaskSheet(string name) => game.Excel.GetSheet<RawRow>(null, name);
        var actionSites = QuestReader.Resolve(dwarfTask, 2, levelRows, TaskSheet, ActorName);
        var emotes = game.Excel.GetSheet<Emote>();
        var alley = quests.GetRow(70701);
        var residents = QuestReader.Resolve(alley, 3, levelRows, TaskSheet, ActorName);
        Check(QuestReader.FindEmote(alley, 3, residents, levelRows, TaskSheet, ActorName, emotes) is
            { EmoteId: 12, Target.BaseId: 1051391 }, "任务要求中的市民与实际角色称呼不同时用系统提示核实动作");
        Check(QuestReader.FindEmote(dwarfTask, 2, actionSites, levelRows, TaskSheet, ActorName, emotes) is
            { EmoteId: 6, Name: "加油", Target.BaseId: 1030817 }, "在正确阶段核对动作表和目标发放人");
        Check(QuestReader.FindEmote(dwarfTask, 1, actionSites, levelRows, TaskSheet, ActorName, emotes) == null &&
            QuestReader.EmoteInstruction("对消沉的矮人做“加油”的情感动作", "爱操心的矮人") == null &&
            QuestReader.EmoteInstruction("在聊天频道说加油", "消沉的矮人") == null,
            "跨阶段、同地图其他人和聊天任务不能触发情感动作");
        QuestAnswers Load(uint id, params string[] required)
        {
            var quest = quests.GetRow(id);
            var lines = game.Excel.GetSheet<RawRow>(null, $"quest/{(ushort)id / 100:000}/{quest.Id}");
            var answers = new QuestAnswers();
            var bodies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                var text = QuestInteraction.Normalize(line.ReadStringColumn(1).ToString());
                answers.Read(line.ReadStringColumn(0).ToString(), text);
                bodies.Add(text);
            }
            Check(lines.Count is > 0 and <= 2000 && required.All(bodies.Contains), $"国服任务 {id} 的原始脚本和样例");
            return answers;
        }

        const string prompt = "如何作答？";
        var dwarf = Load(69088, "尘族的女性怎么说？");
        string[] report = ["她好像喜欢我", "与外表无关", "喜欢善良的人"];
        Check(dwarf.Match(report, "尘族的女性怎么说？", 1) == 2 &&
            dwarf.Match(report, "", 2) == 0 && dwarf.Match(report, "", 0) == -1,
            "剧情转述按本任务完整答案组和偏好映射，不依赖固定问法");
        Check(dwarf.Match(report[..2], "", 1) == -1 && dwarf.Match(report, "怎么回答？", 1) == -1 &&
            dwarf.VisibleReply(report, "尘族的女性怎么说？", 1, out _) == -1,
            "缺项、问题不同或缺失剧本均不能凭普通问号猜测");
        var beasts = Load(68551, "要离开醴泉神社吗？", "要前往醴泉神社吗？");
        string[] opening = ["真拿你们没办法", "愿意帮忙"];
        Check(beasts.Match(opening, prompt, 1) == 1 && beasts.Match(opening, "", 2) == 0,
            "四圣兽传说按完整答复文本识别普通和剧情菜单");
        Check(beasts.Match(["别担心", "一定会成功镇魂的"], "要对白虎说什么？", 2) == 0,
            "对白虎的第二个回答可映射到第一行");
        Check(beasts.Match(["别担心", "一定会成功镇魂的"], "要对玄武说什么？", 1) == -1 &&
            beasts.Match(["愿意帮忙", "别担心"], "", 1) == -1,
            "不能交叉拼接不同人物或不同题目的答案");
        Check(beasts.Match(["是", "否"], "要前往醴泉神社吗？", 1) == -1,
            "区域传送问句没有对应剧情答复，禁止代选");
        var tortoise = Load(68552, "和醴泉神社的玄武对话");
        Check(tortoise.Match(opening, prompt, 1) == -1, "穿越时空的龟不复用前置任务的剧本");

        var repeated = Load(68556, "要付多少金币？", "用900000金币买下", "还是算了");
        string[] clues = ["……", "画像先扔一边，去收集情报吧", "我明白犯人的特征了，去收集情报吧"];
        Check(repeated.Match(clues, prompt, 1) == 1 && repeated.Match(clues, prompt, 2) == 0,
            "同一任务反复出现 Q1，仅识别紧随该题的三个答案");
        Check(repeated.Match(["用900000金币买下", "还是算了"], "", 1) == -1,
            "相同 Q1 后面的高额交易不得自动确认");
        string[] travel = ["准备好了，向黎铎拉纳大灯塔出发！", "抱歉，还有点事。请稍等一会！"];
        var lighthouse = Load(68627, travel);
        Check(lighthouse.Match(travel, prompt, 1) == -1 && lighthouse.Match(travel, "", 2) == -1,
            "即使标题是如何作答，也不得自动决定出发");
        var departure = Load(68015, "要出发吗？", "拜托了", "稍等一下");
        Check(departure.Match(["拜托了", "稍等一下"], "", 1) == -1,
            "无标题且标签看似普通，也应排除脚本中的出发询问");
    }

    private static void Examples(ExcelSheet<Quest> quests, ExcelSheet<Level> levels)
    {
        // 固定示例只作回归对照。运行中的 WAYFINDER 不会加载此目录或根据任务编号决定路线。
        void Expect(uint id, byte seq, GoalKind kind, uint target, bool trusted)
        {
            var site = QuestReader.Resolve(quests.GetRow(id), seq, levels).Single();
            Check(site.Kind == kind && site.BaseId == target && (site.Confidence >= 80) == trusted,
                $"任务 {id} 阶段 {seq} 应为 {kind}，目标 {target}，实际 {site}");
        }

        Check(QuestReader.Resolve(quests.GetRow(68309), 0, levels).Length == 0, "未接受任务没有目标");
        Expect(68309, 1, GoalKind.Talk, 1022480, true);
        Expect(68309, 2, GoalKind.Interact, 2008528, true);
        Expect(68309, 3, GoalKind.Talk, 1022481, true);
        Expect(68309, 4, GoalKind.Interact, 2008529, true);
        Expect(68309, 5, GoalKind.Talk, 1022482, true);
        Expect(68309, 6, GoalKind.Interact, 2008530, true);
        Expect(68309, 255, GoalKind.TurnIn, 1022479, true);
        Expect(65542, 1, GoalKind.Talk, 1000239, true);
        Expect(65542, 2, GoalKind.Special, 1000239, false);
        Expect(67398, 1, GoalKind.Fight, 0, false);
        Expect(67398, 2, GoalKind.Unknown, 0, false);
    }

    private static void CheckHints(QuestReader.Site first)
    {
        var other = first with { LevelId = first.LevelId + 1 };
        QuestReader.Site[] sites = [first, other];
        var hints = new QuestReader.Hints();
        Check(QuestReader.Select(sites, hints).All(s => s.Confidence < 80), "多个候选默认不执行");
        hints.Active.Add(first.LevelId);
        hints.Map.Add(other.LevelId);
        Check(QuestReader.Select(sites, hints).All(s => s.Confidence < 80), "任务栏与地图冲突");
        hints.Map.Clear();
        hints.Map.Add(first.LevelId);
        Check(QuestReader.Select(sites, hints).Single() == first, "任务栏与地图一致");
        hints.Active.Clear();
        hints.Map.Clear();
        hints.Done.Add(first.LevelId);
        Check(QuestReader.Select(sites, hints).Single() == other, "排除已完成目标");
        hints.Done.Add(other.LevelId);
        Check(QuestReader.Select(sites, hints).Length == 0, "本阶段无剩余目标");
        Check(QuestReader.Progress(1, [1, 2]) != QuestReader.Progress(1, [1, 3]), "同一阶段的进度变量变化");
        Check(QuestReader.Progress(1, [1, 2]) != QuestReader.Progress(2, [1, 2]), "不同阶段使用相同变量");
    }
}
