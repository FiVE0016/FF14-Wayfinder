namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static int checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        ++checks;
    }

    private static void Run(string label, Action action)
    {
        var previous = checks;
        action();
        Console.WriteLine($"通过 {label} {checks - previous:N0} 项");
    }

    private static void StartAfterAcceptance()
    {
        var watch = new AcceptanceWatch();
        AcceptanceWatch.Slot old = new(8, 2), item = new(9, 1);
        bool Observe(long tick, params AcceptanceWatch.Slot[] slots) =>
            watch.Observe(7, 42, slots, tick, autoStart: true);
        Check(!Observe(100, old) && watch.PendingStart == 0, "首次读取现有任务不启动");
        Check(Observe(200, old, item) && watch.PendingStart == 0, "登录后延迟补齐日志不启动");
        Check(!Observe(1100, old, item) && !Observe(2100, old, item with { Stage = 3 }) &&
            watch.PendingStart == 0, "已有任务的阶段变化不启动");
        Check(Observe(2200, old, item, new(10, 1)) && watch.PendingStart == 0x1000a,
            "手动接取或其他插件接取，未捕获窗口仍能从日志自动开始");
        watch.End();
        Check(watch.TakeStart(2250, false) == 0 && watch.TakeStart(2300, true) == 0 &&
            watch.TakeStart(2350, false) == 0, "接取剧情或选择仍占用时不抢操作");
        Check(!Observe(2450, old, item, new(10, 2)) && watch.TakeStart(2450, true) == 0 &&
            watch.TakeStart(2600, true) == 0x1000a && watch.TakeStart(2800, true) == 0,
            "结束接取剧情后续接最新阶段，只启动一次");
        Check(Observe(2900, old, item, new(11, 1)), "可接取另一任务");
        watch.CancelStart();
        Check(!Observe(3100, old, item, new(11, 1)) && watch.PendingStart == 0, "玩家停止后不重启");
        Check(Observe(3300, old, item, new(12, 1)) && !Observe(3400, old, item) &&
            watch.TakeStart(3410, true) == 0, "任务不在日志时不启动");
        watch.Unavailable(3420);
        Check(watch.PendingStart == 0x1000c && watch.TakeStart(3430, true) == 0 &&
            !Observe(3440, old, item, new(12, 1)) && watch.TakeStart(3440, true) == 0 &&
            watch.TakeStart(3590, true) == 0x1000c, "短暂丢失角色与日志后复核原任务再出发");
        Check(Observe(3595, old, item, new(19, 1)), "再次接取后等待交接");
        Check(!Observe(3600, old, item, new(13, 1), new(14, 1)) && watch.PendingStart == 0,
            "同时新增多项不猜测");
        Check(watch.Observe(7, 42, [old, item, new(15, 1)], 3700) && watch.PendingStart == 0,
            "关闭自动开始不影响接取剧情监听");
        Check(Observe(3900, old, item, new(16, 1)) && !watch.Observe(7, 43, [new(16, 1)], 4000, true)
            && watch.PendingStart == 0, "切换区域不把存量任务当作新接");
        Check(watch.Observe(7, 43, [new(16, 1), item], 4100, true, true) && watch.PendingStart == 0x10009,
            "刚进入区域时有接取窗口可直接登记");
        Check(!watch.Observe(8, 43, [item], 4200, true) && watch.PendingStart == 0, "更换角色取消自动开始");
        Check(watch.Observe(8, 43, [item, old], 4300, true, true) &&
            !watch.Observe(8, 43, [item], 4900, true) && !watch.Observe(8, 43, [item], 6400, true) &&
            watch.PendingStart == 0, "原任务持续消失则清除挂起启动");
        watch.Reset();
        Check(!watch.Watching && watch.PendingStart == 0, "重置不遗留接管");
    }

    private static int Main(string[] args)
    {
        if (args is ["--hud-recovery"])
        {
            Run("原生界面残留判定", HudRecoveryChecks);
            Run("界面输入恢复与回滚", HudRepairChecks);
            return 0;
        }
        if (args is ["--offers", var offerPath])
        {
            using var game = new Lumina.GameData(offerPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("国服任务目录、标记与系列续接", () =>
                CatalogCoverage(game, game.Excel.GetSheet<Lumina.Excel.Sheets.Quest>()));
            Run("多任务接取、回执与复核", OfferRecovery);
            Run("发放人现场复核", AutonomousOfferChecks);
            Run("接任务误开服务界面", ServiceWindowChecks);
            return 0;
        }
        if (args is ["--npc-landing"])
        {
            Run("NPC 同层降落与换位", NpcLandingTests);
            return 0;
        }
        if (args is ["--autonomy", var autonomyPath])
        {
            Run("任务现场探索与反馈", AutonomyChecks);
            Run("跨轮复核和飞行恢复", RetryAndFlightChecks);
            Run("阶段语义与顺序", StageInstructionChecks);
            Run("发放人现场复核", AutonomousOfferChecks);
            Run("行程失败换方案", AdaptiveRouteChecks);
            using var game = new Lumina.GameData(autonomyPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("任务表结构抽查", () => AutonomyDataChecks(game));
            Run("战后同阶段对话", () => AfterBattleTalkChecks(game));
            return 0;
        }
        if (args is ["--emote-routing", var actionPath])
        {
            using var game = new Lumina.GameData(actionPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("目标与地点情感动作", () => EmoteRouting(game));
            Run("副本阶段与批次重试", () => DutyShelving(game));
            return 0;
        }
        if (args is ["--purchase-scope"])
        {
            Run("跨服范围与中间阶段交付", PurchaseScope);
            return 0;
        }
        if (args is ["--supply", var supplyPath])
        {
            using var game = new Lumina.GameData(supplyPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("多组野怪掉落与导航停滞恢复", () => HuntRouting(game));
            Run("交付要求与任务回执", () => DeliveryNeeds(game));
            Run("采购、限价与批量暂放", ProcurementChecks);
            return 0;
        }
        if (args is ["--field-recovery", var fieldPath])
        {
            using var game = new Lumina.GameData(fieldPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("多任务接取、回执与复核", OfferRecovery);
            Run("无计数动作和供奉", () => EmotesAndOfferings(game));
            Run("区域搜索和野怪掉落", () => SearchAndDropSites(game));
            Run("任务目标切换后的导航恢复", FieldRouteRecovery);
            return 0;
        }
        if (args is ["--dialogue-compat"])
        {
            Run("跨版本对白参数", ScriptBodyCompatibility);
            return 0;
        }
        if (args is ["--reward-flow", var rewardPath])
        {
            using var game = new Lumina.GameData(rewardPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("可选奖励与交付回执", () => RewardFlow(game));
            Run("交付窗口关闭后接续", InitialNpcMenus);
            return 0;
        }
        if (args is ["--turn-in", var turnInPath])
        {
            using var game = new Lumina.GameData(turnInPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("交付清单与对白衔接", () => TurnInRequests(game));
            return 0;
        }
        if (args is ["--quest-request"])
        {
            Run("任务物品交付格", RequestItems);
            return 0;
        }
        if (args is ["--quest-actions", var dataPath])
        {
            using var game = new Lumina.GameData(dataPath, new Lumina.LuminaOptions
                { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
            Run("道具、分组进度和引怪收集", () => EventItemGroups(game));
            Run("交付清单与对白衔接", () => TurnInRequests(game));
            Run("交付菜单和重试", InitialNpcMenus);
            Run("任务物品交付格", RequestItems);
            return 0;
        }
        if (args is ["--dual-navigation"])
        {
            Run("途中更改目的地与回执归属", PathfinderReceipts);
            Run("任务目标切换后的导航恢复", FieldRouteRecovery);
            Run("探路者、快雀与移动归属", Sparrow);
            Run("抵达和控制权释放", Arrival);
            return 0;
        }
        if(args is ["--task-windows",var gamePath])
        {
            Run("发光武器排除与执行窗口",()=>TaskWindowChecks(gamePath));
            return 0;
        }
        if (args is ["--survey", ..])
        {
            var sqpack = args.ElementAtOrDefault(1) ?? Environment.GetEnvironmentVariable("FFXIV_SQPACK");
            if (args.Length > 3 || !Directory.Exists(sqpack))
            {
                Console.Error.WriteLine("用法 --survey [国服 game/sqpack 目录] [新建 CSV 文件路径]");
                return 2;
            }
            return Survey.Run(sqpack, args.ElementAtOrDefault(2));
        }
        var path = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("FFXIV_SQPACK");
        if (args.Length > 1 || !Directory.Exists(path))
        {
            Console.Error.WriteLine("请指定国服 game/sqpack 目录，或设置 FFXIV_SQPACK。");
            return 2;
        }

        Run("寻路策略", Navigation);
        Run("中断、角色归属、批次复核和明确停止", Autonomy);
        Run("SPARROW 联动与路线归属", Sparrow);
        Run("抵达后交互与自有路线停止回执", Arrival);
        Run("传送点选择", Routes);
        Run("新接任务与对话范围", Acceptance);
        Run("接取后自动执行", StartAfterAcceptance);
        Run("交互守卫", Interaction);
        Run("任务线索与错答重选", QuizDecisions);
        Run("交互与过场衔接", MovieOwnership);
        Run("国服任务表和阶段定位", () => CheckSheets(path));
        Console.WriteLine($"WAYFINDER 离线验证通过，共 {checks:N0} 项。");
        return 0;
    }
}
