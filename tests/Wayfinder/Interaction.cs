using System.Reflection;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using AtkTextNode = FFXIVClientStructs.FFXIV.Component.GUI.AtkTextNode;
using static Wayfinder.QuestInteraction;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Acceptance()
    {
        var itemGoal = new Objective(2013899, 17, "指定地点", 1192, new(1, 2, 3), GoalKind.Interact, 90,
            "任务道具", EventItemId: 2003566);
        Check(VerifiedItemTarget(itemGoal, 3, 1) && !VerifiedItemTarget(itemGoal, 3, 0) &&
            !VerifiedItemTarget(itemGoal with { ObjectId = 0 }, 3, 1) &&
            !VerifiedItemTarget(itemGoal with { EventItemId = 1234 }, 3, 1) &&
            !VerifiedItemTarget(itemGoal with { Kind = GoalKind.Talk }, 3, 1) &&
            !VerifiedItemTarget(itemGoal with { Confidence = 60 }, 3, 1) &&
            !VerifiedItemTarget(itemGoal, 255, 1), "只在当前任务地点向现场对象使用已持有的任务道具");
        EmoteAliases();
        FreeDialogueChecks();
        LongAcceptanceScene();
        var scenery = itemGoal with { EventItemId = 0 };
        foreach (var goal in new[] { scenery, scenery with { Kind = GoalKind.Talk } })
        {
            Check(MayRecheck(goal, false, false, false, false), "普通物件与对话无反馈交还给行程重查");
            Check(!MayRecheck(goal, false, false, true, false) &&
                !MayRecheck(goal, false, false, false, true) &&
                !MayRecheck(goal, true, false, false, false) &&
                !MayRecheck(goal, false, true, false, false), "有回应、已提交、接取与过场不重发");
        }
        Check(!MayRecheck(scenery with { Kind = GoalKind.TurnIn }, false, false, false, false) &&
            !MayRecheck(scenery with { GateTo = 12 }, false, false, false, false) &&
            !MayRecheck(itemGoal, false, false, false, false), "防止交付、入口或道具操作重复");
        Check(!Stalled(false, 500, 900000, 300) && Stalled(false, 1, 900000, 180001) &&
            Stalled(true, 360, 60000, 300), "主动行程按最近推进时间判断停滞，接取监听仍保留上限");
        foreach (var autoOffer in new[] { false, true })
        foreach (var skipOffer in new[] { false, true })
        foreach (var advance in new[] { false, true })
        foreach (var rapid in new[] { false, true })
        foreach (var movies in new[] { false, true })
        {
            var offer = Playback(true, autoOffer, skipOffer, advance, rapid, movies);
            Check(offer == (skipOffer ? (advance, rapid, movies, advance && !rapid) : (autoOffer, false, false, autoOffer)),
                "接取时跳过优先，否则按独立开关正常阅读或手动");
            Check(Playback(false, autoOffer, skipOffer, advance, rapid, movies) == (advance, rapid, movies, advance && !rapid),
                "接取结束不改变后续任务的对话或动画设置");
        }
        AutomaticReading();
        var reading = new AcceptanceWatch();
        reading.Observe(7, 814, [], 100);
        Check(reading.Introduce(69090, 120), "长篇接取对白绑定");
        for (var t = 1000; t <= 190000; t += 1000)
        {
            if (t % 5000 == 0) reading.Reading(t);
            reading.Observe(7, 814, [], t);
        }
        Check(reading.Introducing && !reading.ClosingOffer(190000), "正常阅读持续推进不因总时长而停下，也不重开接取窗口");
        var intro = new AcceptanceWatch();
        Check(!intro.Introduce(69090, 0), "无角色和区域时不处理接取前对白");
        intro.Observe(7, 814, [new(8, 1)], 100);
        intro.Offer("图尔和古格", 120);
        Check(!intro.Introduce(65544, 140) && intro.Introduce(69090, 140) &&
            intro.Quest == 69090 && intro.Introducing && intro.Stage == 0, "接取窗口关闭后可在日志登记前开始剧情，排除旧任务");
        for (var step = 1; step <= 12; step++)
        {
            var now = 140 + step * 1000;
            Check(!intro.Observe(7, 814, [new(8, 1)], now) && intro.Occupied(true, now) && intro.Introducing,
                "日志登记前可连续处理多页对白和动作间隔");
        }
        Check(intro.Observe(7, 814, [new(8, 1), new((ushort)(69090 - 65536), 1)], 12400) &&
            !intro.Introducing && intro.Quest == 69090 && intro.Stage == 1, "对白后提交同一任务，接续已登记阶段");
        intro.End();
        Check(intro.Introduce(69083, 12500) && !intro.Occupied(false, 12501) &&
            !intro.Occupied(false, 13800) && !intro.Active, "取消后不带入下一段剧情");
        Check(AcceptanceWatch.EventQuest(0, 69090) == 69090 && AcceptanceWatch.EventQuest(69083, 69083) == 69083 &&
            AcceptanceWatch.EventQuest(69083, 69090) == uint.MaxValue && AcceptanceWatch.EventQuest(0, 0) == 0,
            "原生事件冲突与空事件分别处理");
        Check(intro.Introduce(69083, 14000) && !intro.Observe(8, 814, [], 14001) && !intro.Active,
            "更换角色终止接取前对白");
        var watch = new AcceptanceWatch();
        AcceptanceWatch.Slot old = new(8, 2), fresh = new(9, 1);
        Check(!watch.Active && !watch.Watching && watch.Quest == 0, "未启用时无任务");
        Check(!watch.Observe(7, 42, [old], 100) && watch.Watching, "首次仅记录已有任务");
        watch.Offer("测试任务", 120);
        Check(watch.Matched("\uE0BE 测试任务", 120), "接取窗可省略任务名的等级同步图标");
        Check(watch.Matched("测试任务", 120) && !watch.Matched("测试", 120) &&
            !watch.Matched("测试任务", 119) && !watch.Matched("测试任务", 2121), "接取窗标题必须完全一致且新鲜");
        Check(!watch.Observe(7, 42, [old], 150) && !watch.Active, "出现接取窗但尚未确认不执行");
        Check(!watch.Observe(7, 42, [new(8, 3), new(9, 0)], 180), "旧任务更新或新任务阶段未就绪不执行");
        Check(watch.Observe(7, 42, [fresh, old], 200) && watch.Matched("测试任务", 200) &&
            watch.Quest == 0x10009 && watch.Stage == 1, "顺序变化时精确识别新接编号和阶段");
        Check(watch.ClosingOffer(1700) && !watch.ClosingOffer(1701), "仅在紧邻接取时等待原窗口关闭");
        Check(!watch.Observe(7, 42, [old, fresh], 250) && watch.Active, "同一接取只处理一次");
        Check(!watch.Occupied(false, 250) && watch.Active && watch.Occupied(true, 400),
            "切换界面时不输入，事件恢复后继续");
        Check(!watch.Observe(7, 42, [old, new(9, 2)], 450) && !watch.Active, "阶段改变立即交还");
        Check(!watch.Observe(7, 42, [], 480) && !watch.Observe(7, 42, [fresh], 510),
            "短时丢失与恢复不重复接管");
        Check(!watch.Observe(7, 42, [new(11, 1), new(10, 1)], 600) && !watch.Active,
            "多任务一起变化不猜测目标");
        Check(!watch.Observe(8, 42, [old], 700) && !watch.Matched("测试任务", 700),
            "角色改变重新建立快照并清空接取证据");
        Check(!watch.Observe(8, 43, [fresh], 800), "换区重新建立快照");
        Check(!watch.Observe(8, 43, [fresh, old], 3001), "长时间停帧重新建立快照");
        Check(watch.Observe(8, 43, [new(20, 1)], 3100) && !watch.Matched("测试任务", 3100),
            "游戏或其他插件接取时不依赖出现接取窗口");
        Check(!watch.Occupied(false, 3100) && !watch.Occupied(true, 4301) && !watch.Active,
            "事件中断后不再接管新的交互");
        Check(watch.Observe(8, 43, [new(21, 1)], 4400) &&
            !watch.Observe(8, 43, [], 4500) && !watch.Active, "任务移除立即失效");
        Check(watch.Observe(8, 43, [new(22, 1)], 4600), "可继续监听下一次接取");
        watch.End();
        Check(watch.Watching && !watch.Observe(8, 43, [new(22, 1)], 4700) && !watch.Active,
            "手动撤销或受保护窗口结束本次，不再重试同一任务");
        Check(watch.Observe(8, 43, [new(23, 1)], 4800), "新任务独立观察");
        for (var i = 1; i <= 180; i++) watch.Observe(8, 43, [new(23, 1)], 4800 + 1000 * i);
        Check(watch.Active && !watch.Observe(8, 43, [new(23, 1)], 184801) && !watch.Active, "接取上下文超时");
        watch.Reset();
        Check(!watch.Watching && !watch.Observe(8, 43, [old], 185000), "关闭再启用时不处理存量任务");
        Check(!watch.Observe(0, 43, [fresh], 185100) && !watch.Watching &&
            !watch.Observe(8, 0, [fresh], 185200) && !watch.Watching, "无角色或地图时不建立快照");

        const string key = "TEXT_TEST_00001_ISSUER_000_001";
        const string body = "这是一句足够长的接取对白。";
        var script = new QuestDialogue();
        script.Read(key, "(-任务人-)" + body);
        Check(script.UniqueLine("任务人", body) && !script.UniqueLine("其他人", body) &&
            !script.UniqueLine("", body), "接取对白只能匹配同一说话人和完整正文");
        script.Read(key, "好吧");
        Check(!script.UniqueLine("任务人", "好吧"), "短语不能锚定接取剧情");
        script.Read(key, body);
        Check(!script.UniqueLine("任务人", body), "任务内重复正文不作独立证据");
        var dialog = new QuestInteraction(null!, null!, null!);
        dialog.BindAcceptance(new(0x10009, "测试任务", 1), new(0, 0, "", 42, default,
            GoalKind.Unknown, 0, ""), false, 250);
        Check(dialog.Accepting && dialog.Active, "被动接续不依赖任何点击或主动交互");
        dialog.Reset();
        Check(!dialog.Accepting && !dialog.Active, "清理接取状态后主动执行不继承权限");
    }

    private static void LongAcceptanceScene()
    {
        // Exercise both journal timings. The game can register a quest only
        // after its entire introduction, or before the first movie frame.
        foreach (var registered in new[] { false, true })
        {
            var watch = new AcceptanceWatch();
            var session = new QuestInteraction(null!, null!, null!);
            var keys = new WayNavigation.MovementGate();
            AcceptanceWatch.Slot old = new(4, 2), fresh = new(17, 1);
            uint id = 0x10000u | fresh.Id;
            var quest = new QuestEntry(id, "接取样例", fresh.Stage);
            var intro = quest with { Sequence = 0 };
            const long start = 1000, end = start + 360000;
            watch.Observe(7, 42, [old], start - 100, autoStart: true);
            Check(watch.Introduce(id, start), "接取前剧情建立临时阶段");
            session.BindAcceptance(intro, new(1, 2, "发放人", 42, default, GoalKind.Talk, 100, ""), true, start);
            bool Register(long now) => watch.Observe(7, 42, [old, fresh], now, autoStart: true) &&
                session.CommitAcceptance(quest);
            if (registered) Check(Register(start + 10), "日志先登记时保留接取对白");
            var w = WayNavigation.MovementGate.Bit(SeVirtualKey.W);
            var retained = true;
            long until = 0;
            var resumes = 0;
            for (var now = start + 500; now <= end; now += 500)
            {
                var held = now - start is <= 4500 or 7500 or 8000;
                var cinematic = now - start >= 6500;
                var moving = keys.Read(held ? w : 0, held ? w : 0, false, false, cinematic) != 0;
                var pause = WayNavigation.MovementGate.Pause(moving, now, ref until);
                if (pause.Resumed) resumes++;
                if (cinematic && watch.Active && session.AcceptingQuest == watch.Quest) watch.Reading(now);
                retained &= !watch.Observe(7, 42, registered ? [old, fresh] : [old], now, autoStart: true) &&
                    watch.Quest == id && watch.Introducing != registered && watch.PendingStart == (registered ? id : 0u) &&
                    watch.TakeStart(now, false) == 0 &&
                    session.AcceptingQuest == id && session.Active && moving == (held && !cinematic);
                if (pause.Waiting) { session.SuspendDialogue(); continue; }
                retained &= watch.Occupied(true, now);
            }
            Check(retained && resumes == 1 && until == 0 && session.LastSubmit == start,
                "WASD 后只恢复一次，长过场保留接取上下文，不代翻页、不提前启动");
            // The last Talk timestamp arrives before the cutscene exit is
            // dispatched and can be much older than the last live movie frame.
            watch.Reading(start + 6000);
            Check(!watch.Observe(7, 42, registered ? [old, fresh] : [old], end + 1, autoStart: true) &&
                watch.Quest == id && watch.Introducing != registered && session.AcceptingQuest == id,
                "退出过场时收到旧对白时间，仍沿用最近的剧情活动记录");
            session.ResumeAfterScene(end + 1);
            var restart = (long)typeof(QuestInteraction).GetField("started", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(session)!;
            Check(restart == end + 1 && !Stalled(true, 1, end + 500 - restart, 499) &&
                Stalled(true, 1, end + 180002 - restart, 180001),
                "剧情时长不计入接取下一页的等待时间，恢复后无反馈仍会超时");
            Check(!session.ResumeDialogue(end + 2) && session.LastProgress == end + 1 &&
                session.Accepting && !session.CommitAcceptance(quest with { Id = id + 1 }),
                "过场结束重新核实当前对白，不再次恢复或接续其他任务");
            Check(!watch.Occupied(false, end + 50) && watch.Active && watch.Occupied(true, end + 350),
                "过场退出短暂清空事件标记时不点击，随后接续同一段对白");
            if (!registered) Check(Register(end + 400), "长剧情结束后首次登记仍能接续同一任务");
            Check(!session.CommitAcceptance(quest) && !watch.Introducing && watch.PendingStart == id,
                "同一段接取剧情只转入正式阶段一次");
            watch.End();
            Check(watch.TakeStart(end + 500, false) == 0 && watch.TakeStart(end + 600, true) == 0 &&
                watch.TakeStart(end + 749, true) == 0 && watch.TakeStart(end + 750, true) == id &&
                watch.TakeStart(end + 800, true) == 0, "窗口关闭并稳定后仅启动一次");
            session.Reset();
            session.ResumeAfterScene(end + 1000);
            Check(!session.Active && !session.Accepting && session.AcceptingQuest == 0,
                "停止后迟到的过场结束通知不会自启");
        }
    }

    private static void EmoteAliases()
    {
        const string todo = "对粗俗的市民做“质疑”的情感动作";
        const string actor = "粗俗的珲族";
        const string hint = "目标在前方。\n对粗俗的珲族使用情感动作“质疑”赶走他们。";
        string? Match(string task, string evidence) => QuestReader.EmoteInstruction(task, actor,
            action => QuestReader.SystemEmote(evidence, actor, action));
        Check(QuestReader.EmoteInstruction(todo, actor) == null && Match(todo, hint) == "质疑",
            "别称只在同一系统提示明确要求对已知角色做同一动作时成立");
        Check(Match(todo, "请勿对粗俗的珲族使用情感动作“质疑”。") == null &&
            Match(todo, "对粗俗的珲族同伴使用情感动作“质疑”。") == null &&
            Match(todo, "对粗俗的珲族使用情感动作“激励”。") == null &&
            Match("和粗俗的市民对话", hint) == null, "排除否定句、相似名字、其他动作和普通对话");
    }

    private static void ScriptBodyCompatibility()
    {
        // Real SeString envelope: string(gstr1), with a one-byte literal on either side.
        static string Read(string name, params byte[] bytes) =>
            ScriptBody(new Lumina.Text.ReadOnly.ReadOnlySeStringSpan(bytes), name);
        byte[] valid = [65, 2, 0x29, 3, 0xEB, 2, 3, 66];
        Check(Read("冒险者", valid) == "A冒险者B" && Read("", valid) == "", "仅在角色名可用时展开 gstr1");
        Check(Read("甲", 2, 0x29, 3, 0xEB, 2, 3, 2, 0x29, 3, 0xEB, 2, 3) == "甲甲",
            "多个角色名宏分别展开");
        Check(Read("甲", 2, 0x29, 3, 0xEA, 2, 3) == "" && Read("甲", 2, 0x29, 3, 0xEB, 3, 3) == "",
            "排除局部字符串和其他全局槽位");
        Check(Read("甲", 2, 0x29, 2, 0xEB, 3) == "" && Read("甲", 2, 0x29, 4, 0xEB, 2, 2, 3) == "",
            "排除缺少参数或带有额外参数的角色名宏");
    }

    private static void Interaction()
    {
        ScriptBodyCompatibility();
        Check(Eligible(GoalKind.Talk, 80, ObjectKind.EventNpc, 3.5f), "对话距离和置信度边界");
        Check(Eligible(GoalKind.Talk, 90, ObjectKind.EventNpc, 4, true) &&
            !Eligible(GoalKind.Talk, 90, ObjectKind.EventNpc, 1, false) &&
            !Eligible(GoalKind.Talk, 90, ObjectKind.EventObj, 1, true) &&
            !Eligible(GoalKind.Talk, 90, ObjectKind.EventNpc, float.NaN, true),
            "客户端范围判断优先，仍校验对象类型及距离有效性");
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
        InitialNpcMenus();
        Check(UniqueChoice("任务甲", ["任务甲", "任务甲 "]) == -1, "不选择重名选项");
        Check(UniqueChoice("任务甲", ["任务甲前置"]) == -1, "拒绝部分匹配");
        Check(UniqueChoice("", [""]) == -1, "拒绝空标题");
        Check(UniqueChoice("\uE0BE 恋情步步为营", ["恋情步步为营"]) == 0 &&
            UniqueChoice("恋情步步为营", ["\uE0BE 恋情步步为营"]) == 0, "任务表和菜单可能只一方显示同步图标");
        Check(UniqueChoice("\uE0BE 任务", ["\uE0BE 任务", "任务"]) == -1, "去图标后有同名项时不误选");
        Check(UniqueChoice("\uE0BE", [""]) == -1 && !SameTitle("\uE0BF 任务", "任务") &&
            !SameTitle("任\uE0BE务", "任务"), "仅忽略开头的等级同步图标，不允许空标题");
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
        DialogueInput();
        HiddenResume();
        ReplyMatching();
        AnswerWindows();
        StoryConfirmations();
        JourneyFallback();
    }

    private unsafe delegate int MeasurePage(int fingerprint, AtkTextNode* body);

    private static unsafe void AutomaticReading()
    {
        Check(ReadingCharacters("") == 0 && ReadingCharacters(" \r\n\t\u3000\u0001") == 0 &&
            ReadingCharacters(" 你好，\r\n  世界！") == 6 && ReadingCharacters("e\u0301👩‍🚀") == 2,
            "正文只计算可见字符和标点，忽略换行与控制符，组合字符不重复计数");
        Check(ReadingTime(0) == 500 && ReadingTime(4) == 500 && ReadingTime(5) == 625 &&
            ReadingTime(40) == 5000 && ReadingTime(160) == 20000 &&
            ReadingTime(int.MaxValue, 2) == 120000, "短句留出阅读时间，长句按每秒八字计算且不溢出");
        Check(ReadingTime(40, 2) == 20000 && ReadingTime(40, 12) == 3334 &&
            ReadingTime(40, 30) == 1334 && ReadingTime(40, 0) == 20000 &&
            ReadingTime(60, int.MaxValue) == 2000, "速度可调，零值和异常值限制在合法范围内，毫秒向上取整");

        // Synthetic Talk text, entirely on the stack. Reuse one page while
        // changing the configured speed, then replace it with a shorter page.
        var speed = 8;
        var dialog = new QuestInteraction(null!, null!, null!) { ReadingSpeed = () => speed };
        var delay = typeof(QuestInteraction).GetMethod("PageDelay", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<MeasurePage>(dialog);
        AtkTextNode body = default;
        ref var text = ref body.NodeText;
        var bytes = System.Text.Encoding.UTF8.GetBytes("一二三四五六七八\n一二三四五六七八", text.InlineBuffer);
        fixed (byte* buffer = text.InlineBuffer)
        {
            text.StringPtr = buffer;
            text.BufSize = text.InlineBuffer.Length;
            text.BufUsed = bytes + 1;
            text.StringLength = bytes;
            text.IsUsingInlineBuffer = true;
            Check(delay(40, &body) == 2000, "按中文正文字数计时，忽略换行与 UTF-8 字节长度");
            speed = 16;
            Check(delay(40, &body) == 1000, "同一页调整速度立即生效，不沿用旧截止时间");
            text.BufUsed = 4;
            text.StringLength = 3;
            buffer[3] = 0;
            Check(delay(41, &body) == 500, "正文节点复用时按新页重新计字");
        }

        var flow = new FreeDialogue();
        Check(flow.Enter(1, 22, true, 1000), "进入日常对话");
        int longPage = ReadingTime(ReadingCharacters(new string('字', 96)), 6);
        int shortPage = ReadingTime(ReadingCharacters("走吧。"), 6);
        Check(!flow.Ready("Talk", 20, 1000, longPage, null) &&
            !flow.Ready("Talk", 20, 16999, longPage, null) &&
            flow.Ready("Talk", 20, 17000, longPage, null) &&
            !flow.Ready("Talk", 20, 34000, longPage, null),
            "长页按正文和速度完整等待读完，停在同页不再次提交");
        Check(!flow.Ready("Talk", 21, 35000, longPage, null) &&
            !flow.Ready("Talk", 22, 50000, shortPage, null) &&
            !flow.Ready("Talk", 22, 50499, shortPage, null) &&
            flow.Ready("Talk", 22, 50500, shortPage, null),
            "玩家提前翻页后，下一页从文字实际出现时独立计时");
        Check(!Stable(false, 499, 500, true) && !Stable(false, 500, 499, true) &&
            Stable(false, 500, 500, true) && !Stable(false, 500, 500) &&
            Stable(true, 110, 180, true) && !Stable(true, 109, 180, true),
            "短句阅读不额外等待普通选单的冷却，快速跳过仍用独立时间");

        var quest = new CatalogQuest(0x10001, "示例", 22, 1, 1, "发放人", default, false, false, false, true, "", "");
        var issuer = new Objective(1, 2, "发放人", 22, default, GoalKind.Talk, 100, "");
        var first = new OfferSession(quest, issuer, 1000);
        var clock = new OfferReading();
        Check(!clock.Ready(first, 31, 30000, longPage) && !clock.Ready(first, 31, 45999, longPage) &&
            clock.Ready(first, 31, 46000, longPage), "接取前等待 NPC 出现的时间不计入本页阅读");
        first.Sent(OfferAction.Advanced, 31, 46000);
        Check(!first.Ready("talk", 31, 62000) && !first.Ready("talk", 31, 63000),
            "接取前已提交的页即使停留超时也不会重复翻页");
        Check(!clock.Ready(first, 32, 64000, longPage) && !clock.Ready(first, 33, 79999, shortPage) &&
            !clock.Ready(first, 33, 80498, shortPage) && clock.Ready(first, 33, 80499, shortPage),
            "接取前玩家手动切到下一页时重新计算等待时长");
        var next = new OfferSession(quest, issuer, 81500);
        Check(!clock.Ready(next, 33, 83000, shortPage) && clock.Ready(next, 33, 83500, shortPage),
            "重新接取时相同正文不沿用上一次的计时");
        Check(!clock.Ready(next, 34, 84000, ReadingTime(48, 4)) &&
            !clock.Ready(next, 34, 86999, ReadingTime(48, 16)) && clock.Ready(next, 34, 87000, ReadingTime(48, 16)),
            "阅读途中加速按新速度重新计算，保留已等待的时间");
    }

    private static void FreeDialogueChecks()
    {
        var flow = new FreeDialogue();
        Check(flow.Enter(1, 22, true, 1000), "手动打开 NPC 对话，无需先运行任务");
        Check(!flow.Ready("Talk", 10, 1000, 1800, null) &&
            !flow.Ready("Talk", 10, 2799, 1800, null) &&
            flow.Ready("Talk", 10, 2800, 1800, null) &&
            !flow.Ready("Talk", 10, 6000, 1800, null), "留出阅读时间，同页不重复翻页");
        flow.Pause();
        Check(!flow.Ready("Talk", 11, 6100, 1800, null) &&
            !flow.Ready("Talk", 12, 7900, 1800, null) &&
            flow.Ready("Talk", 12, 9700, 1800, null), "手动翻页后只处理稳定的新页");
        flow.Stop();
        Check(!flow.Enter(1, 22, true, 10000) && !flow.Enter(1, 22, false, 10050) &&
            !flow.Enter(1, 22, true, 10300), "停止后原对话短暂收起也不恢复");
        Check(!flow.Enter(1, 22, false, 10400) && !flow.Enter(1, 22, false, 11000) &&
            flow.Enter(1, 22, true, 11200), "新对话重新按偏好处理");
        flow.Stop();
        Check(flow.Enter(2, 22, true, 11300) && !flow.Enter(0, 22, true, 11400),
            "角色变更隔离，未登录不处理");
        var sheet = new QuestAnswers();
        const string prompt = "如何作答？";
        string[] names = ["仰望星空", "眺望大海"];
        Check(FreeChoice(sheet, names, prompt, 1, false, false, out var answer) == 0 &&
            FreeChoice(sheet, names, prompt, 2, false, false, out _) == 1 &&
            FreeChoice(sheet, names, prompt, 0, false, false, out _) < 0,
            "无任务剧本的普通提问遵守首项、末项和唯一偏好");
        Check(FreeChoice(sheet, ["今晚晴朗"], prompt, 0, false, false, out _) == 0 &&
            FreeChoice(sheet, names, "", 1, true, false, out _) == 0 &&
            FreeChoice(sheet, names, "", 1, false, false, out _) < 0 &&
            FreeChoice(sheet, names, prompt, 1, false, true, out _) < 0, "专用过场列表、普通菜单和禁用选项分开");
        foreach (var risk in new[] { "传送", "参加副本", "需要500金币", "是", "取消", "兑换", "放弃任务", "接受任务", "领取奖励" })
            Check(FreeChoice(sheet, ["你好", risk], prompt, 1, false, false, out _) < 0 &&
                FreeChoice(sheet, ["你好", risk], "", 1, true, false, out _) < 0, $"日常对话不操作 {risk}");
        Check(!flow.Ready("SelectString", 1, 12000, 850, answer) &&
            flow.Ready("SelectString", 1, 12850, 850, answer) &&
            !flow.Ready("SelectString", 2, 13200, 850, answer) &&
            !flow.Ready("SelectString", 2, 14700, 850, answer), "选项重排不重复提交");
        sheet.Read("TEXT_TEST_00100_Q1_000_100", prompt);
        sheet.Read("TEXT_TEST_00100_A1_000_101", names[0]);
        sheet.Read("TEXT_TEST_00100_A1_000_102", names[1]);
        Check(FreeChoice(sheet, [names[1], names[0]], "", 1, false, false, out _) == 1 &&
            FreeChoice(sheet, [names[1], names[0]], "", 2, false, false, out _) == 0 &&
            FreeChoice(sheet, [names[0]], prompt, 1, false, false, out _) < 0,
            "日常对话有剧本时尊重剧本顺序，不替残缺列表作答");
    }

    private static void JourneyFallback()
    {
        Check(RequiredItems(69572, 0, 69572, 1, true) && RequiredItems(69572, 69572, 0, 5, true),
            "交付仅限游戏已放齐且当前事件明确对应的物品");
        Check(!RequiredItems(69572, 0, 0, 1, true) && !RequiredItems(69572, 69572, 69573, 1, true) &&
            !RequiredItems(69572, 69572, 0, 0, true) && !RequiredItems(69572, 69572, 0, 6, true) &&
            !RequiredItems(69572, 69572, 0, 1, false), "拒绝未放齐、事件未知、其他任务冲突和异常的交付");
        Check(AllowJourney(false, true, false, true, true, false), "主动行程事件号缺失时可继续普通对白");
        Check(AllowJourney(false, true, false, true, false, true), "主动行程菜单仍须核实内容");
        Check(!AllowJourney(true, true, false, true, true, false) &&
            !AllowJourney(false, false, false, true, true, false) &&
            !AllowJourney(false, true, true, true, true, false) &&
            !AllowJourney(false, true, false, false, true, false) &&
            !AllowJourney(false, true, false, true, false, false),
            "待命接取、任务丢失、其他任务、事件结束和结果窗口均不能借对白权限");
        var answers = new QuestAnswers();
        const string prompt = "如何作答？";
        string[] options = ["仰望星空", "眺望大海"];
        Check(answers.VisibleReply(options, prompt, 0, out _) < 0 &&
            answers.VisibleReply(options, prompt, 1, out var a) == 0 &&
            answers.VisibleReply(options, prompt, 2, out var b) == 1 && a != null && a == b,
            "缺失脚本时只有明确剧情问题才按可见顺序遵守偏好");
        Check(answers.VisibleReply(["晴天"], "要说什么？", 0, out _) == 0 &&
            answers.VisibleReply(options, "", 1, out _) < 0 &&
            answers.VisibleReply(options, "要继续吗？", 1, out _) < 0 &&
            answers.VisibleReply(["一样", "一样"], prompt, 1, out _) < 0,
            "只有剧情题头和完整无重复的回复可用");
        foreach (var risk in new[] { "是", "否", "取消", "交付物品", "更换职业", "使用500金币", "购买道具",
            "不可撤销", "确认", "领取奖励", "前往船坞", "放弃任务", "接受任务", "需要费用", "跳过动画" })
            Check(answers.VisibleReply(["你好", risk], prompt, 1, out _) < 0, $"不代选 {risk}");
        answers.Read("TEXT_TRIAL_00100_Q1_000_100", prompt);
        answers.Read("TEXT_TRIAL_00100_A1_000_101", options[0]);
        answers.Read("TEXT_TRIAL_00100_A1_000_102", options[1]);
        Check(answers.VisibleReply([options[0], "未知"], prompt, 1, out _) < 0,
            "不能把现有剧本中的不完整候选当成缺失剧本");
    }

    private static void DialogueSettings()
    {
        bool[] states = [false, true];
        foreach (var skip in states)
        foreach (var advance in states)
        foreach (var choose in states)
        foreach (var turnIn in states)
        {
            Check(!Enabled(true, false, skip, advance, choose, turnIn, true) &&
                !AutoPage(true, skip, advance), "过场对白交给游戏播放，普通与快速翻页均不抢先");
            Check(Enabled(true, true, skip, advance, choose, turnIn, true) == choose &&
                Enabled(false, false, skip, advance, choose, turnIn, true) == turnIn,
                "剧情选项和结算按各自开关处理");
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

    private static void DialogueInput()
    {
        const MouseButtonFlags left = MouseButtonFlags.LBUTTON, right = MouseButtonFlags.RBUTTON;
        var gate = new InputGate();
        uint frame = 0;
        foreach (var key in new[] { left, right, left | right })
        {
            Check(gate.Read(++frame, false, true, key, key, 0) == InputState.Wait && !gate.CapturedClick,
                "鼠标点击只让出交互，不结束任务");
            Check(gate.Read(++frame, false, true, key, 0, 0) == InputState.Wait,
                "持续按住跨越选项或交付窗口不接管");
            Check(gate.Read(++frame, false, true, 0, 0, key) == InputState.Wait &&
                  gate.Read(++frame, false, true, 0, 0, 0) == InputState.Clear,
                "松开后检查新页面并继续");
        }
        Check(gate.Read(++frame, true, true, 0, 0, 0) == InputState.Wait &&
              gate.Read(++frame, false, true, 0, 0, 0) == InputState.Clear,
              "确认、取消、跳跃键及手柄输入不结束任务");
        Check(gate.Read(++frame, false, true, left, 0, left) == InputState.Wait,
            "接取释放时旧帧按住状态不误认为新对话输入");
        Check(gate.Read(++frame, false, true, 0, left, left) == InputState.Wait,
            "极短翻页在同帧按下和抬起也不停止");
        Check(gate.Read(++frame, false, false, 0, 0, 0) == InputState.Wait, "输入接口暂不可用只等待");
        gate.Capture(frame, true);
        Check(gate.Read(++frame, false, true, left, left, 0) == InputState.Wait && gate.CapturedClick,
            "点击遮住原生对白的插件窗口不会停止");
        gate.Capture(frame, false);
        Check(gate.Read(frame, false, true, 0, 0, 0) == InputState.Wait && gate.CapturedClick,
            "同帧重复读取不因隐藏动作改变结论");
        Check(gate.Read(++frame, false, true, left, 0, 0) == InputState.Wait && gate.CapturedClick,
            "隐藏后持续按住仍属于插件");
        Check(gate.Read(++frame, false, true, 0, 0, left) == InputState.Wait && !gate.CapturedClick,
            "松开后交回鼠标，此帧不得同时代选");
        Check(gate.Read(++frame, false, true, left, left, 0) == InputState.Wait && !gate.CapturedClick,
            "下一次点击仍只暂停操作");
        Check(gate.Unavailable() == InputState.Wait && !gate.CapturedClick, "丢失框架时不延续插件捕获");
        gate.Capture(uint.MaxValue, true);
        Check(gate.Read(0, false, true, left, left, 0) == InputState.Wait && gate.CapturedClick &&
            gate.Read(2, false, true, left, 0, 0) == InputState.Wait && !gate.CapturedClick,
            "帧计数回绕仍处理上帧，跳帧后重新识别");

        foreach (var code in Enum.GetValues<SeVirtualKey>())
            Check((WayNavigation.MovementGate.Bit(code) != 0) ==
                (code is SeVirtualKey.W or SeVirtualKey.A or SeVirtualKey.S or SeVirtualKey.D),
                "仅四个物理移动键有中断资格 " + code);
        for (uint held = 0; held < 16; ++held)
        for (uint moving = 0; moving < 16; ++moving)
        {
            var keys = new WayNavigation.MovementGate();
            Check(keys.Read(held, moving, false, false) == (held & moving), "仅游戏绑定实际生效的方向键停止");
            Check(keys.Read(held, moving, true, false) == 0 &&
                  keys.Read(held, moving, false, false) == 0 &&
                  keys.Read(held, moving, false, false) == 0,
                  "聊天、插件输入框、失焦期间的按键和跨越输入结束的长按不停止");
            keys.Read(0, 0, false, false);
            Check(keys.Read(held, moving, false, false) == (held & moving), "松开后重新按下才中断");
            Check(keys.Read(held, moving, false, true) == 0 &&
                  keys.Read(held, moving, false, false) == 0,
                  "仅插件可停止模式忽略 WASD，关闭模式后已按住的键不会误停");
        }
        var mix = new WayNavigation.MovementGate();
        mix.Read(1, 0, true, false);
        Check(mix.Read(1, 1, false, false) == 0 && mix.Read(9, 9, false, false) == 8,
            "一直按着输入的 W 时新按下 D 依然能中断");
        long until = 0;
        (bool Waiting, bool Resumed) Pause(bool moving, long now) =>
            WayNavigation.MovementGate.Pause(moving, now, ref until);
        Check(Pause(false, 100) == (false, false) && Pause(true, 110) == (true, false) &&
            Pause(true, 800) == (true, false) && Pause(false, 1349) == (true, false),
            "方向键按住时让行，按最后一次移动重新计算恢复时间");
        Check(Pause(false, 1350) == (false, true) && until == 0 &&
            Pause(false, 1351) == (false, false) && Pause(false, 181351) == (false, false),
            "松开 550 毫秒仅通知一次恢复，不让旧的暂停提示留到下一段过场");
        Check(Pause(true, 190000).Waiting, "新一次手动移动仍可暂让");
        until = 0; // Explicit stop clears the pending release.
        Check(Pause(false, 192000) == (false, false), "手动停止清除恢复资格");
        foreach (var bit in new uint[] { 1, 2, 4, 8 })
        {
            var movie = new WayNavigation.MovementGate();
            var other = bit == 8 ? 1u : bit << 1;
            Check(movie.Read(bit, bit, false, false, cinematic: true) == 0 &&
                movie.Read(bit, 0, false, false, cinematic: true) == 0 &&
                movie.Read(bit, bit, false, false) == 0 &&
                movie.Read(bit | other, bit | other, false, false) == other,
                "过场按住的方向键不遗留暂停，退出后新按的其他方向键仍有效");
            Check(movie.Read(0, 0, false, false) == 0 && movie.Read(bit, bit, false, false) == bit,
                "过场结束松手后同键重新按下，恢复正常手动移动");
        }
    }

    private static void TurnInRequests(Lumina.GameData game)
    {
        var items = game.Excel.GetSheet<Lumina.Excel.Sheets.EventItem>();
        var quests = game.Excel.GetSheet<Lumina.Excel.Sheets.Quest>();
        foreach (var (quest, target, item) in new[] { (66019u, 1002659u, 2000439u), (66016u, 1002657u, 2000436u) })
        {
            var need = new Need(item, 3, items.GetRow(item).Quest.RowId);
            Check(quests.GetRow(quest).TargetEnd.RowId == target && need.Quest == quest, "本机国服任务物品与交付人");
            var plan = MatchRequest(quest, 0, 0, 1, [need], false, true);
            Check(!OwnsRequest(quest, 0, 0, 1) && plan.Proof == RequestProof.TalkAndItems &&
                plan.Count == 1 && plan.Step(false, false) == RequestStep.Fill, "对白后事件缺号，按本任务清单填入一格三件");
            Check(NextKeySlot([new(item, 3, 0, false)]) == 0 && MatchingChoice(0, item, 0, 1, item, 9, 9) &&
                NextKeySlot([new(item, 3, item, false)]) < 0, "空格、唯一物品菜单和已填状态");
            Check(plan.Step(true, false) == RequestStep.Submit && plan.Step(true, true) == RequestStep.Wait,
                "填妥后使用相同依据，仅提交一次");
            var resumed = MatchRequest(quest, 0, 0, 0, [need], false, false);
            Check(resumed.Proof == RequestProof.QuestItems && resumed.Step(true, false) == RequestStep.Submit,
                "从打开的交付窗口接续，按已同步的任务专属清单核验");
            Check(MatchRequest(quest, 0, 0, 1, [need], true, true).Proof == RequestProof.None &&
                MatchRequest(quest, quest, quest + 1, 1, [need], false, true).Proof == RequestProof.None &&
                MatchRequest(quest, 0, 0, 1, [need with { Quest = quest + 1 }], false, true).Proof == RequestProof.None,
                "交付人、其他事件或物品归属冲突时不沿用对白");
        }
        const uint q = 0x10110;
        var a = new Need(2000100, 2, q);
        var b = new Need(2000200, 1, q);
        Check(MatchRequest(q, 0, 0, 2, [a,b], false, false).Step(false, false) == RequestStep.Fill &&
            MatchRequest(q, 0, 0, 2, [a,b with { Quest = 0 }], false, true).Step(true, false) == RequestStep.Wait,
            "多格中每一格都须匹配");
        Check(MatchRequest(q, 0, 0, 1, [a,b], false, true).Proof == RequestProof.None &&
            MatchRequest(q, 0, 0, 1, [], false, true).Proof == RequestProof.None &&
            MatchRequest(q, 0, 0, 1, [a with { Quantity = 0 }], false, true).Proof == RequestProof.None,
            "清单未同步、缺项和空数量不提交");
        Check(MatchRequest(q, 0, 0, 1, [new(8,1,0)], false, true).Proof == RequestProof.None &&
            MatchRequest(q, q, 0, 1, [new(8,1,0)], false, false).Step(true, false) == RequestStep.Submit,
            "普通物品仍需原生事件和游戏确认");
    }

    private static void RequestItems()
    {
        const uint quest = 0x10021, item = 2000123;
        RequestSlot empty = new(item, 3, 0, false);
        RequestSlot full = empty with { Placed = item };
        Check(OwnsRequest(quest, 0, quest, 1) && OwnsRequest(quest, quest, 0, 5) &&
            !OwnsRequest(quest, 0, 0, 1) && !OwnsRequest(quest, quest, quest + 1, 1) &&
            !OwnsRequest(quest, quest, 0, 6), "交付清单核对两个事件和格数");
        Check(!RequiredItems(quest, quest, 0, 1, false) && RequiredItems(quest, quest, 0, 1, true),
            "填入道具后仍须游戏启用交付按钮");
        Check(NextKeySlot([empty]) == 0 && NextKeySlot([full]) < 0, "单格需要三件，游戏已放入时不重复选择");
        for (var n = 1; n <= 5; n++)
        {
            var slots = Enumerable.Repeat(full, n).ToArray();
            for (var i = n - 1; i >= 0; --i)
            {
                slots[i] = empty with { Item = item + (uint)i };
                Check(NextKeySlot(slots) == i, "跳过已填格，按当前窗口重新读数量和顺序");
            }
        }
        Check(NextKeySlot([empty, full with { Placed = item + 1 }]) < 0 && NextKeySlot([]) < 0 &&
            NextKeySlot([empty with { Quantity = 0 }]) < 0, "异常清单和填入物冲突不能选");
        Check(NextKeySlot([empty with { Item = 42 }]) < 0 && NextKeySlot([empty, empty with { Special = true }]) < 0,
            "不选择普通背包物品和特殊品质物品");
        Check(MatchingChoice(0, item, 0, 1, item, 42, 42) && MatchingChoice(2, item, 2, 1, item, 42, 0),
            "当前格唯一匹配的任务道具");
        Check(!MatchingChoice(0, item, 0, 2, item, 42, 42) && !MatchingChoice(0, item, 0, 1, item + 1, 42, 42)
            && !MatchingChoice(0, item, 1, 1, item, 42, 42) && !MatchingChoice(0, item, 0, 1, item, 42, 43),
            "多选项、错误物品、错误格与其他窗口均不代选");
    }

    private static void InitialNpcMenus()
    {
        var actor = new Objective(123, 456, "委托人", 42, default, GoalKind.TurnIn, 90, "");
        const string title = "任务甲";
        string[] menu = ["任务甲前置", "\uE0BE 任务甲", "取消"];
        Check(RecentNpcMenu(500, 1200, true, false) && RequestedTitle(title, "", menu, 1) == 1,
            "缺少事件编号时仅选择刚刚交互的同一 NPC 菜单中唯一可用的任务名");
        Check(!RecentNpcMenu(0, 1200, true, false) && !RecentNpcMenu(500, 1200, false, false) &&
            !RecentNpcMenu(500, 1200, true, true) && !RecentNpcMenu(500, 12501, true, false),
            "旁观、对象变化、事件冲突和过期请求均不能授权菜单");
        Check(RequestedTitle(title, "要怎么做？", menu, 0) < 0 && RequestedTitle(title, "", menu, 2) < 0 &&
            RequestedTitle(title, "", [title, title], 1) < 0 && RequestedTitle(title, "", ["任务甲后续"], 0) < 0,
            "不选剧情问题、禁用项、重复或部分标题");
        var dialog = new QuestInteraction(null!, null!, null!);
        dialog.BindMovie(new(0x10009, title, 255), actor, 500);
        for (var now = 4000; now <= 75000; now += 5000)
            Check(dialog.WaitForEvidence("等待菜单") == DialogState.Waiting && dialog.LastProgress == 500,
                "重复等待同一窗口不刷新交互进度");
        Check(!RetryTurnInMenu(actor, 255, false, 0, 11999) && RetryTurnInMenu(actor, 255, false, 0, 12000) &&
            !RetryTurnInMenu(actor, 255, true, 0, 72000) && !RetryTurnInMenu(actor, 255, false, 1, 72000) &&
            RetryTurnInMenu(actor, 255, false, 1, 12000, unchangedTitle: true) &&
            !RetryTurnInMenu(actor, 255, true, 1, 72000, unchangedTitle: true) &&
            !RetryTurnInMenu(actor with { Kind = GoalKind.Talk }, 255, false, 0, 72000),
            "只退回已超时且未提交的交付初始菜单，保留已提交操作及后续剧情");
        var quest = new QuestEntry(0x10009, title, 255);
        var npc = actor with { Position = new(2, 1, 1) };
        var run = new Expedition();
        run.Start(quest, 1, npc.Territory, RouteMode.Continuous, 0);
        Decision Tick(long t) => run.Tick(quest, 1, false, npc.Territory, npc.Position, [npc], t);
        long start = 500;
        foreach (var delay in new[] { 4000, 8000, 20000 })
        {
            Check(Tick(start).Intent == Intent.Wait && Tick(start + 500).Intent == Intent.Use, "复核交付对象后再交互");
            run.MarkRequested(start + 500);
            run.ObserveResponse();
            var closed = start + 16000;
            run.AfterDialogue(closed, true);
            Check(!run.ReceiptPending && Tick(closed + delay - 1).Intent == Intent.Wait,
                "未提交的交付菜单关闭后可重开，也允许批次在空闲期间暂放");
            start = closed + delay;
        }
        Tick(start);
        Check(Tick(start + 500).Intent == Intent.Use, "延迟后可复核交付");
        run.MarkRequested(start + 500);
        run.MarkSubmitted();
        run.AfterDialogue(start + 5000, true);
        Check(run.ReceiptPending && Tick(start + 60000).Intent != Intent.Use, "交付已提交时不得重新打开菜单");

        run.Cancel("新一轮");
        run.Start(quest, 1, npc.Territory, RouteMode.Continuous, 0);
        Tick(500);
        Check(Tick(1000).Intent == Intent.Use, "重新核实交付人");
        run.MarkRequested(1000);
        run.MarkSubmitted();
        run.MarkRewardWindow(true);
        run.MarkSubmitted();
        Check(run.HandInAlreadySent && run.ReceiptPending && Tick(3000).Intent == Intent.Watch,
            "进入可选奖励页后只记录已交物，窗口仍开着时不重开交付人");
        run.AfterDialogue(6000, true);
        Check(run.HandInAlreadySent && !run.ReceiptPending && Tick(9999).Intent == Intent.Wait,
            "可选奖励窗口关闭且日志未变时，保留物品回执并释放交付人");
        Tick(10000);
        Check(Tick(10500).Intent == Intent.Use && run.HandInAlreadySent, "退避后可重新联系交付人，不重复交物");
        run.MarkRequested(10500);
        run.MarkRewardWindow(false);
        run.MarkSubmitted();
        run.Hold(quest.Id, RouteMode.Continuous, "窗口中断");
        Check(run.ResumeHeld(quest, 1, npc.Territory, 16000, false) && run.HandInAlreadySent && !run.ReceiptPending,
            "领奖中断恢复时不把已核实的交物误当作未收到回执");
        run.Cancel("手动停止");
        Check(!run.HandInAlreadySent && !run.Requested && !run.Active && Tick(90000).Intent == Intent.Wait,
            "停止后不恢复旧的领奖操作");
    }

    private static void HiddenResume()
    {
        var session = new QuestInteraction(null!, null!, null!);
        session.ResumeAfterHidden(4000);
        Check(!session.Active && session.LastSubmit == 0 && !session.VisibleDialogue, "待命时恢复不会创建交互");
        session.BindAcceptance(new(0x10009, "测试任务", 1), new(1, 2, "人物", 42, default,
            GoalKind.Talk, 100, ""), false, 4200);
        Check(!session.VisibleDialogue, "仅有绑定但无事件占用不能接管隐藏界面");
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        object? Read(string name) => typeof(QuestInteraction).GetField(name, fields)!.GetValue(session);
        void Write(string name, object value) => typeof(QuestInteraction).GetField(name, fields)!.SetValue(session, value);
        var script = new QuestDialogue();
        script.Answered(new QuestAnswers.Reply(1, 4), -1, "");
        Write("dialogue", script);
        Write("last", ("SelectString", 123));
        Write("candidate", ("Talk", 456));
        Write("closed", 4300L);
        Write("unverified", 4300L);
        Write("questionRow", 5);
        Write("changedQuestioner", true);
        session.SuspendDialogue();
        Check(session.ResumeDialogue(60500) && !session.ResumeDialogue(62000),
            "对白比游戏界面先出现时只恢复一次，不逐帧延长时限");
        Check(session.Accepting && session.AwaitingReply && Read("last") is ValueTuple<string, int> last &&
            last == ("SelectString", 123), "恢复保留已提交指纹及答复关联");
        Check(session.LastProgress == 60500 && Read("started") is 60500L && Read("changed") is 60500L &&
            Read("closed") is 0L && Read("unverified") is 0L && Read("candidate") == null,
            "恢复后重新计算窗口稳定、关闭和无反馈时间");
        Check(Read("questionRow") is -1 && Read("changedQuestioner") is false,
            "恢复不延长过期的选项授权");
    }

    private static void StoryConfirmations()
    {
        foreach (var bits in Enumerable.Range(0, 16))
        {
            var enabled = (bits & 1) != 0;
            var occupied = (bits & 2) != 0;
            var conflict = (bits & 4) != 0;
            var isolated = (bits & 8) != 0;
            Check(QuestAnswers.ConfirmationAllowed(enabled, occupied, conflict, isolated) == (bits == 11),
                $"自动选择需开启、事件占用、归属无冲突且无重叠窗口 {bits}");
        }

        const string question = "TEXT_TRIAL_00100_Q3_000_000";
        const string line = "TEXT_TRIAL_00100_ACTOR_000_100";
        const string prompt = "要以现在的装备出席庆典吗？";
        var script = new QuestAnswers();
        script.Read(line, "仪式开始之前可以整理一下衣着。");
        script.Read(question, prompt);
        script.Read("TEXT_TRIAL_00100_ACTOR_000_200", "庆典正式开始了！");
        Check(script.StoryConfirmation(prompt, 1, false) == 1 &&
            script.StoryConfirmation(prompt, -1, true) == 1, "紧邻的已核实对白或原生归属可绑定无答案组的剧情确认");
        Check(script.StoryConfirmation(prompt, -1, false) == -1 &&
            script.StoryConfirmation(prompt, 2, false) == -1 &&
            script.StoryConfirmation("要以现在的装备出席庆典？", 1, true) == -1 &&
            script.StoryConfirmation("", 1, true) == -1, "缺失归属、错行、近似文字和空白均不可确认");
        Check(script.Reserve(new(1, 2)) && !script.Reserve(new(1, 2)),
            "确认窗口重绘不能重复提交");
        script.Read("TEXT_TRIAL_00100_Q4_000_000", prompt);
        Check(script.StoryConfirmation(prompt, -1, true) == -1 &&
            script.StoryConfirmation(prompt, 2, true) == -1 &&
            script.StoryConfirmation(prompt, 3, false) == 3 && script.Reserve(new(3, 4)),
            "重复的剧情问题需相邻行定位，另一处同文问题能单独提交");

        var first = new QuestAnswers();
        first.Read(question, prompt);
        Check(first.StoryConfirmation(prompt, -1, true) == 0, "第零行也是有效的剧情确认");
        first.Read("TEXT_TRIAL_00100_A1_000_001", "身穿礼服");
        Check(first.StoryConfirmation(prompt, 0, true) == -1, "紧邻答案行的题组不可当作是非确认");
        var dynamicPrompt = new QuestAnswers();
        dynamicPrompt.Read(question, prompt, literal: false);
        Check(dynamicPrompt.StoryConfirmation(prompt, 0, true) == -1, "拒绝包含动态替换的确认提示");
        var ordinary = new QuestAnswers();
        ordinary.Read(line, prompt);
        Check(ordinary.StoryConfirmation(prompt, 0, true) == -1, "对白中的同文问句不授权确认");
        foreach (var text in new[] { "要支付金币观看典礼吗？", "要消耗物品继续吗？", "要放弃当前任务吗？",
            "要解除同行吗？", "要为候选者投票吗？", "要乘坐渡船吗？", "要丢弃物品吗？" })
        {
            var restricted = new QuestAnswers();
            restricted.Read(line, "这是一次有实际影响的操作。");
            restricted.Read(question, text);
            Check(restricted.StoryConfirmation(text, 1, true) == -1,
                $"即使原生归属和相邻对白都匹配，也不能授权「{text}」");
        }
    }

    private static void AnswerWindows()
    {
        foreach (var occupied in new[] { false, true })
        {
            var maximum = occupied ? 35000 : 12000;
            Check(QuestDialogue.AwaitNext(false, occupied, 2800) &&
                !QuestDialogue.AwaitNext(false, occupied, 2801), "普通菜单关闭后仍然及时返回");
            foreach (var elapsed in new[] { -1, 0, 40, 2801, 3054, 6570, maximum, maximum + 1 })
                Check(QuestDialogue.AwaitNext(false, occupied, elapsed, true) == (elapsed >= 0 && elapsed <= maximum),
                    $"答后等待限制 {occupied} {elapsed}");
        }
        var script = new QuestDialogue();
        var answers = new QuestAnswers();
        void Add(string key, string value)
        {
            script.Read("TEXT_TRIAL_00100_" + key, value);
            answers.Read("TEXT_TRIAL_00100_" + key, value);
        }
        const string speaker = "测试人物";
        const string opening = "前往目的地之前你有什么看法？";
        Add("NPC_000_100", opening);
        Add("Q1_000_000", "如何作答？");
        Add("A1_000_001", "晴天");
        Add("A1_000_002", "雨天");
        Add("NPC_000_102", "好。");
        Add("NPC_000_103", "嗯。");
        Add("NPC_000_104", "真的？");
        Add("NPC_000_105", "嗯。");
        Add("NPC_000_106", "再见！");
        Add("NPC_000_107", "无论怎么决定我们都会一起出发。");
        Add("NPC_001_108", "别的场景。");
        script.Observed(speaker, opening);
        var anchor = script.NextQuestionRow;
        Check(answers.Match(["晴天", "雨天"], "", 2, out var reply, anchor) == 1 &&
            reply is { Question: 1, Start: 4 }, "提交后绑定实际答复组");
        Check(reply is { } first && answers.Reserve(first) &&
            answers.Match(["雨天", "晴天"], "", 2, out var reordered, anchor) == 0 &&
            reordered is { } rebuilt && !answers.Reserve(rebuilt), "选项顺序刷新不能重新提交同一问题");
        script.Answered(null, anchor, speaker);
        Check(!script.AfterReply && !script.InBranch, "同名任务菜单不授权等待和衔接");
        script.Answered(reply, -1, speaker);
        Check(script.AfterReply && !script.InBranch, "核实选项但无前文时只能等待，不能靠短句推断");
        script.Answered(reply, anchor, speaker);
        Check(script.Follows(speaker, "真的？", true, true, false) &&
            !script.Follows(speaker, "嗯。", true, true, false) &&
            !script.Follows(speaker, "别的场景。", true, true, false), "同角色分支不等长，首句须唯一且同一场景");
        script.Observed(speaker, "真的？");
        Check(script.Follows(speaker, "嗯。", true, true, false) &&
            !script.Follows(speaker, "再见！", true, true, false), "分支锁定后仅接续紧邻短句");
        Check(script.Follows(speaker, "无论怎么决定我们都会一起出发。", true, true, false) &&
            !script.Follows("另一人", "无论怎么决定我们都会一起出发。", true, true, false),
            "跳过其他分支后可以核实同一场景内的唯一长句");
        script.Observed(speaker, "嗯。");
        Check(script.Follows(speaker, "再见！", true, true, false) &&
            !script.Follows("另一人", "再见！", true, true, false), "末页保留同一演员限制");
        script.Break();
        Check(!script.AfterReply && !script.InBranch, "取消后答复和分支证据清空");
        Add("Q2_000_000", "如何作答？");
        Add("A2_000_001", "晴天");
        Add("A2_000_002", "雨天");
        Check(answers.Match(["晴天", "雨天"], "", 1, out var ambiguous) < 0 && ambiguous == null,
            "重复题组不能留下授权上下文");
    }

    private static void ReplyMatching()
    {
        const string prompt = "如何作答？";
        const string question = "TEXT_EXAMPLE_00100_Q1_000_010";
        const string first = "TEXT_EXAMPLE_00100_A2_000_011";
        const string last = "TEXT_EXAMPLE_00100_A1_000_012";
        var answers = new QuestAnswers();
        var custom = new QuestAnswers();
        custom.Read(question, "这趟旅途最难忘的景色是什么？");
        custom.Read(first, "看海");
        custom.Read(last, "看山");
        Check(custom.Match(["看山", "看海"], "", 1) == 1 &&
            custom.Match(["看海", "看山"], "这趟旅途最难忘的景色是什么？", 2) == 1 &&
            custom.Match(["看海"], "", 0) < 0, "不依赖固定题头，匹配任务表完整答复");
        var unrelated = new QuestAnswers();
        unrelated.Read(question, "要支付多少金币？");
        unrelated.Read(first, "左边");
        unrelated.Read(last, "右边");
        Check(unrelated.Match(["左边", "右边"], "", 1) < 0 &&
            unrelated.VisibleReply(["甲", "乙"], "这样可以吗？", 1, out _) < 0, "敏感题头和无剧本未知菜单不可代选");
        foreach (var command in new[] { "要买什么？", "要领取哪种服装？", "投票只能进行一次。要为他投票吗？",
            "要移动到别处吗？", "要强化的武器吗？", "要调整装备吗？" })
        {
            var action = new QuestAnswers();
            action.Read(question, command);
            action.Read(first, "左边");
            var second = command == "要调整装备吗？" ? "再考虑一下" : "右边";
            action.Read(last, second);
            Check(action.Match(["左边", second], "", 1) < 0, "不把一次性操作或交通当作普通剧情答复");
        }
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
        Check(OfferQuestion(true, true, true, true, false, 0, 0, 1000, 1380) &&
            !OfferQuestion(true, true, true, true, false, 0, 0, 0, 1380) &&
            !OfferQuestion(true, false, true, true, false, 0, 0, 1000, 1380) &&
            !OfferQuestion(true, true, true, true, true, 0, 0, 1000, 1380) &&
            !OfferQuestion(true, true, false, true, false, 0, 0, 1000, 1380) &&
            !OfferQuestion(true, true, true, false, false, 0, 0, 1000, 1380) &&
            !OfferQuestion(true, true, true, true, false, 1, 0, 1000, 1380) &&
            !OfferQuestion(true, true, true, true, false, 0, 0, 1000, 13001),
            "接取剧情中已核实的对白可衔接无事件编号的选项，拒绝冲突、离开与过期上下文");
        Check(StoryChoice(answers, display, prompt, 1, Proof.AcceptanceStory, -1, true, out var picked) == 1 &&
            picked is { } choice && answers.Reserve(choice) && !answers.Reserve(choice) &&
            StoryChoice(answers, display, prompt, 2, Proof.AcceptanceStory, -1, true, out _) == 0 &&
            StoryChoice(answers, display, prompt, 0, Proof.AcceptanceStory, -1, true, out _) < 0,
            "接取丢失题号时仍按完整题组和偏好作答，只提交一次");
        var fresh = new QuestAnswers();
        Check(StoryChoice(fresh, display, prompt, 2, Proof.AcceptanceStory, -1, true, out _) == 1 &&
            StoryChoice(fresh, display, "", 1, Proof.AcceptanceStory, -1, true, out _) < 0 &&
            StoryChoice(fresh, ["参加", "离开"], prompt, 1, Proof.AcceptanceStory, -1, true, out _) < 0 &&
            StoryChoice(fresh, ["交给他", "看山"], prompt, 1, Proof.AcceptanceStory, -1, true, out _) < 0 &&
            StoryChoice(answers, ["看海", "未知"], prompt, 1, Proof.AcceptanceStory, -1, true, out _) < 0,
            "无剧本只处理明确剧情提问，不猜测残缺、操作和费用菜单");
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
