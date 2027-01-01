using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LocalToolkit.Styling;

namespace Wayfinder;

public sealed class Settings : IPluginConfiguration
{
    public int Version { get; set; } = 2;
    public bool CrossZones { get; set; } = true;
    public bool Teleport { get; set; } = true;
    public bool AutoPayFares { get; set; } = true;
    public bool FerryFallback { get; set; } = true;
    public bool Mount { get; set; } = true;
    public bool Flight { get; set; } = true;
    public bool PreferFlight { get; set; } = true;
    public int Fare { get; set; } = (int)FareMode.FreeOnly;
    internal FareMode Strategy => Enum.IsDefined((FareMode)Fare) ? (FareMode)Fare : FareMode.FreeOnly;
    public Dictionary<string, uint> UiColors { get; set; } = [];
    internal Settings Copy()
    {
        var result = (Settings)MemberwiseClone();
        result.UiColors = new(UiColors);
        return result;
    }
    public uint MountId { get; set; }
    public bool UseRoulette { get; set; }
    public bool AutoHandleScenes { get; set; } = true;
    public bool KeepRunningWhenHidden { get; set; } = true;
    public bool PluginStopOnly { get; set; }
    public bool AllScroll { get; set; }
    public bool MapScroll { get; set; }
    public bool AllSortById { get; set; }
    public bool MapSortById { get; set; }
    public bool ContinueChain { get; set; } = true;
    public bool SkipWeaponQuests { get; set; } = true;
    public bool CloseTaskWindows { get; set; } = true;
    public bool RecoverHudInput { get; set; } = true;
    public bool FollowManualHandIns { get; set; } = true;
    public bool StartOnAccept { get; set; } = true;
    public bool SkipOnAccept { get; set; }
    public bool AdvanceOnAccept { get; set; } = true;
    internal bool HandleOffer => SkipOnAccept || AdvanceOnAccept;
    internal bool WatchOffers => HandleOffer || StartOnAccept;
    public bool FreeAdvance { get; set; }
    public bool FreeChoices { get; set; }
    public bool AutoUnlockDuties { get; set; }
    public int ReadingSpeed { get; set; } = QuestInteraction.DefaultReadingSpeed;
    internal bool FreeEnabled => FreeAdvance || FreeChoices || AutoUnlockDuties;
    public bool Advance { get; set; } = true;
    public bool SkipDialogue { get; set; }
    public bool SkipCutscenes { get; set; }
    public bool SelectOptions { get; set; } = true;
    public int AnswerStyle { get; set; }
    public int RewardPreference { get; set; }
    internal void Upgrade()
    {
        UiColors ??= [];
        if (Version < 3) SelectOptions = Advance;
        if (Version < 4) AutoUnlockDuties = FreeChoices;
        Version = Math.Max(4, Version);
        if (AnswerStyle is < 0 or > 2) AnswerStyle = 0;
        if (RewardPreference is < 0 or > 4) RewardPreference = 0;
        if (FieldRotationPreference is < 0 or > 2) FieldRotationPreference = 0;
        ReadingSpeed = Math.Clamp(ReadingSpeed, QuestInteraction.MinReadingSpeed, QuestInteraction.MaxReadingSpeed);
        if (MountId != 0) UseRoulette = false;
    }
    public bool AutoEncounter { get; set; } = true;
    public bool AutoFieldCombat { get; set; } = true;
    public int FieldRotationPreference { get; set; } // 0 automatic, 1 WC, 2 RSR
    public bool RestoreRotation { get; set; } = true;
    public bool HandIn { get; set; } = true;
    public bool AutoBuyDelivery { get; set; }
    public bool IncludeOtherDistricts { get; set; } = true;
    public int DeliveryPriceCap { get; set; }
    internal bool CanPurchase => HandIn && AutoBuyDelivery && DeliveryPriceCap is > 0 and <= 999_999_999;
    public bool Diagnostics { get; set; } = true;
}

public sealed partial class Plugin : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly StarterGuide guide;
    private readonly IFramework framework;
    private readonly ICommandManager commands;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICondition flags;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly IGameGui gui;
    private readonly ITextureProvider textures;
    private Settings options;
    private readonly IPlayerState identity;
    private readonly AetheryteTravel crystals;
    private readonly RideController ride;
    private long pendingInteraction;
    private Passage? passage;
    private readonly QuestReader reader;
    private readonly Expedition run = new();
    private readonly WayNavigation nav;
    private readonly QuestInteraction dialog;
    private readonly QuestCutscene cutscene;
    private readonly ScreenWait screen = new();
    private bool InMovie => flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
        flags[ConditionFlag.OccupiedInCutSceneEvent];
    private long resumeUi, nextMoviePage;
    private ulong journeyOwner;
    private long sceneGrace;
    private readonly FerryTransfer ferry;
    private readonly Queue<string> history = new();
    private readonly Dictionary<ushort, string> places = [];
    private QuestEntry[] journal = [];
    private Objective[] goals = [];
    private QuestEntry? selected;
    private uint chosen, owner, initialMount;
    private ushort zone;
    private Vector3 position;
    private long next, warnAt, dialogEnd;
    private bool open, disposed, main, alias, initialized;
    private string context = "等待游戏数据", lastEvent = "", filter = "", saveIssue = "";
    private string? navigationHint;

    public Plugin(IDalamudPluginInterface pi, IFramework framework, ICommandManager commands,
        IClientState client, IObjectTable objects, ICondition flags, IDataManager data, IGameGui gui, IPluginLog log, ITextureProvider textures, IPlayerState identity,
        IAddonLifecycle lifecycle, IPartyList party, IUnlockState unlocks, ITargetManager targets,
        ISeStringEvaluator evaluator)
    {
        this.pi = pi;
        visitEvaluator = evaluator;
        this.framework = framework;
        this.commands = commands;
        this.client = client;
        this.objects = objects;
        this.flags = flags;
        this.data = data;
        this.log = log;
        this.gui = gui;
        this.lifecycle = lifecycle;
        this.textures = textures;
        guide = new StarterGuide(pi, log, "/wf", "从挑选任务到领取奖励。阅读教程不会启动任务。",
            new StarterGuide.Step("找到要做的任务",
                "打开「已接任务」，在左侧列表选中一项，查看「下一步」的目标和地点。窄窗用上方的下拉框选任务。",
                "「全部任务」可查完成情况，「当前地图」按接取地点列出任务。"),
            new StarterGuide.Step("决定何时出发",
                "新接普通任务后，默认会在接取剧情结束后连续执行。想自己决定何时出发，可在「设置」关闭「接取任务后立刻开始做接取的任务」。",
                "跨区前，到「设置」的「传送与换区」查看费用策略。"),
            new StarterGuide.Step("选一种执行方式",
                "在「已接任务」底部点「仅带路」，到达目标附近就停。点「单步执行」，任务进度变化一次就停。点「连续执行」可接着做后续步骤。",
                "第一次可以先试「仅带路」，到达后自己与任务人物对话。"),
            new StarterGuide.Step("选择剧情回答和奖励",
                "在「设置」调整「回复偏好」。开启「自动交付任务并选择奖励」后，可在「奖励偏好」选择「金币优先」或「装备优先」等方式。",
                "想自己挑奖励，可选「手动选择」。你点选奖励后，插件会点「完成」。"),
            new StarterGuide.Step("需要时自动采购交付品",
                "采购默认关闭。在「设置」的「任务物品采购」填每件最高价，开启自动交付，再勾选自动购买。连续执行会按背包缺口比较金币商店和市场含税价格。",
                "可选是否包含其他大区。超限会保留任务，批量执行继续下一项。交通费另计。"),
            new StarterGuide.Step("查看记录或停止",
                "点击左下角「执行记录」或窄窗口顶栏的时钟按钮打开独立小窗。关窗只会隐藏界面。要结束行程，点「停止执行」或输入 /wf stop。",
                "输入 /wf guide 可重看教程。若 /wf 被占用，改用 /wayfinder。"));
        options = pi.GetPluginConfig() as Settings ?? new();
        options.Upgrade();
        tactics.Load(pi.GetPluginConfigDirectory());
#if JOURNAL
        JourneyJournal.Attach("Wayfinder",()=>pi.GetPluginConfigDirectory());
#endif
        this.identity = identity;
        combatTargets = targets;
        run.CrossZones = options.CrossZones;
        crystals = new(data, objects, client, flags, gui, party);
        ride = new(flags, objects, client, data);
        ferry = new(data, objects, client, flags, gui, log);
        reader = new(data, objects);
        dialog = new(gui, objects, log)
        {
            Data = data, Conditions = flags, Diagnostics = () => options.Diagnostics, GroundSight = LandingGeometry.ClearAim,
            RewardPreference = () => (QuestRewards.Policy)options.RewardPreference,
            HandInAlreadySent = () => run.HandInAlreadySent,
            Unlocks = unlocks, Targets = targets,
            ReadingSpeed = () => LiveReadingSpeed,
        };
        cutscene = new(gui, flags, log) { OwnsInteraction = dialog.OwnsMovie };
        nav = new(pi, log) { Territory = () => client.TerritoryType, Diagnostics = () => options.Diagnostics };
        nav.CanMeasureMotion = () => objects.LocalPlayer is { IsCasting: false, IsDead: false } &&
            !ride.Transition && Unsafe(false, true) == null;
        movement = new(pi, client, objects, flags, log);
        try
        {
            const string help = "WAYFINDER · 打开任务列表，help 使用说明，guide 新手教程，records 切换执行记录小窗，settings 设置，hide 隐藏主窗，stop 停止，step 单步，lead 仅带路，start 连续执行所选任务。";
            main = commands.AddHandler("/wayfinder", new CommandInfo(Command) { HelpMessage = help });
            if (!main) throw new InvalidOperationException("/wayfinder 已被占用");
            alias = commands.AddHandler("/wf", new CommandInfo(Command) { HelpMessage = help, ShowInHelp = false });
            WatchDockWindows();

            WatchAcceptance();
            RegisterOptions();
            RegisterFieldCombat();
            framework.Update += Update;
            if (options.Diagnostics) log.Information("[WAYFINDER] 窗口鼠标拦截接口可用 {Supported}。", WindowCapture.Supported);
            pi.UiBuilder.Draw += Draw;
            pi.UiBuilder.OpenConfigUi += OpenSettings;
            pi.UiBuilder.OpenMainUi += Open;
            log.Information("[WAYFINDER] 启动 · /wayfinder 就绪，/wf 可用 {Alias}，仅分析，未发起移动或交互。", alias);
        }
        catch { Dispose(); throw; }
    }

    private void Open() { page = View.Quests; open = true; next = 0; }
    private void OpenSettings() { page = View.Settings; open = true; next = 0; }
    private void OpenManual(int tab = 0)
    {
        page = View.Manual;
        manualTab = tab;
        open = true;
    }
    private void OpenGuide()
    {
        if (guide == null) return;
        OpenManual(1);
        guide.Restart();
    }

    internal static bool IsStopCommand(string command, string text) =>
        (command.Equals("/wayfinder", StringComparison.OrdinalIgnoreCase) ||
         command.Equals("/wf", StringComparison.OrdinalIgnoreCase)) &&
        text.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase);

    private void Command(string command, string text)
    {
        var arg = text.Trim();
        if (disposed) return;
        if (IsStopCommand(command, arg)) { Stop("已按指令停止。"); return; }
        switch (arg.ToLowerInvariant())
        {
            case "guide": case "新手教程": OpenGuide(); return;
            case "manual": case "help": case "使用说明": OpenManual(); return;
            case "records": case "quick": case "记录": case "执行记录": ToggleRecords(); return;
            case "settings": case "config": case "设置": OpenSettings(); return;
            case "hide": case "隐藏": HideWindow(); return;
            case "step": Start(RouteMode.OneStep); return;
            case "lead": Start(RouteMode.Lead); return;
            case "start": Start(RouteMode.Continuous); return;
            default:
                Open();
                if (arg.Length > 0 && !Executing) Filter(arg.Length > 80 ? arg[..80] : arg);
                break;
        }
    }

    private bool Matches(QuestEntry q) =>
        q.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || q.Id.ToString().Contains(filter);

    private void Filter(string term)
    {
        filter = term;
        if (selected != null && !Matches(selected)) Select(0);
    }

    private ulong chosenOwner, journalOwner;
    private void Select(uint id)
    {
        if (run.Active || run.Requested) return;
        hintUntil = 0;
        chosen = id;
        chosenOwner = id == 0 ? 0 : identity.ContentId != 0 ? identity.ContentId : journalOwner;
        navigationHint = null;
        selected = journal.FirstOrDefault(q => q.Id == id);
        goals = [];
        run.Clear();
        next = 0;
    }

    private string? Unsafe(bool interacting, bool travelling = false, bool allowMovie = false)
    {
        if (!client.IsLoggedIn || client.TerritoryType == 0 || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51]) return "等待登录或转场完成。";
        if (client.IsPvP || flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon]) return "仅在非副本 PvE 地图执行。";
        if (flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious]) return "等待战斗结束或角色恢复行动。";
        if (!travelling && (ride.Restricted || ride.Transition))
            return "请等待骑乘切换结束，搭乘或特殊载具不能接续。";
        if (!travelling && (ride.Mounted || ride.Flying))
        {
            if (!RidePolicy.MayCarry(ride.CurrentMount, ride.Stable, run.Active, initialMount))
                return "骑乘状态变化，等待确认坐骑。";
            if (!options.Mount || ride.Flying && !options.Flight)
                return "骑乘启动需要开启长途自动骑乘，空中还需允许飞行。";
        }
        if (!allowMovie && (flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.OccupiedInCutSceneEvent] || (!travelling && gui.GameUiHidden))) return "等待过场结束或游戏界面恢复。";
        if (flags[ConditionFlag.Crafting] || flags[ConditionFlag.Gathering] || flags[ConditionFlag.Fishing] ||
            flags[ConditionFlag.TradeOpen] || flags[ConditionFlag.PlayingMiniGame] || flags[ConditionFlag.CarryingItem] ||
            flags[ConditionFlag.CarryingObject] || flags[ConditionFlag.RolePlaying] || flags[ConditionFlag.Transformed])
            return "等待其他活动结束。";
        if (!travelling && !interacting && (flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]))
            return "等待当前交互或读条结束。";
        return null;
    }

    private bool SkipWeapon(uint id) => options.SkipWeaponQuests && reader.IsWeaponTask(id);
    private const string WeaponHint = "已暂时排除发光武器任务。可仅带路，或在设置中恢复自动执行。";

    private void Start(RouteMode mode)
    {
        Open();
        if (Executing || disposed) return;
        recovery.Clear();
        try { StartChecked(mode); }
        catch (Exception error)
        {
            QueueLaunch(mode, "等待游戏数据恢复。");
            log.Warning("[WAYFINDER] 启动检查异常 {Type}。", error.GetType().Name);
        }
    }

    private void StartChecked(RouteMode mode)
    {
        if (chosen == 0 || chosenOwner == 0 || selected != null && !BatchActive && !Matches(selected))
        { Note("请先选择一项已接任务。"); return; }
        if(mode!=RouteMode.Lead && SkipWeapon(chosen))
        {
            hint=WeaponHint;
            hintUntil=Environment.TickCount64+5000;
            Note(WeaponHint,chosen);
            return;
        }
#if JOURNAL
        WayJournal.Begin("开始任务", $"任务 {chosen} 模式 {mode}");
        WayJournal.Note("核对任务", $"任务 {chosen} 模式 {mode}");
#endif
        if (selected == null || chosenOwner != identity.ContentId)
        { QueueLaunch(mode, "等待原角色及所选任务的记录恢复。"); return; }
        handIns.Ignore(identity.ContentId, chosen);
        EndEmote(Environment.TickCount64);
        dialog.ForgetQuiz();
        run.Clear();
        var defer = options.AutoHandleScenes && (InMovie || gui.GameUiHidden) ||
            mode != RouteMode.Lead && (dialog.OpenDialogue || options.SelectOptions && dialog.OpenConfirmation(chosen)) &&
            !gui.GameUiHidden && !InMovie;
        if (Unsafe(defer, allowMovie: defer) is { } blocked) { QueueLaunch(mode, blocked); return; }
        if (objects.LocalPlayer is not { } player || player.EntityId != owner || zone != client.TerritoryType)
        { QueueLaunch(mode, "等待角色或地图稳定。"); return; }
        journal = reader.ReadJournal();
        run.ObserveJournal(identity.ContentId, journal);
        var current = journal.FirstOrDefault(q => q.Id == chosen);
        if (current == null) { QueueLaunch(mode, "正在复核所选任务。"); return; }
        // Re-read the same quest at launch rather than rejecting a stale preview.
        selected = current;
        var stamp = reader.ReadProgress(current);
        if (identity.ContentId == 0 || stamp == 0 || current.Sequence == 0)
        { QueueLaunch(mode, "等待角色和任务日志恢复。"); return; }
        if (defer)
        {
            var now = Environment.TickCount64;
            ResetAcceptance();
            journeyOwner = identity.ContentId;
            screen.Check(now, true, true, journeyOwner, journeyOwner);
            run.Start(current, stamp, zone, mode, now, waitForUi: true);
            Note(run.Status);
            return;
        }
        goals = RouteObjectives(current, stamp, player.Position);
#if JOURNAL
        WayJournal.Goals(current, goals);
#endif
        var target = run.ForMode(mode, goals, zone, player.Position);
        if (target == null)
        {
            RecordGoals(current);
        }
        PrepareRide();
        ResetAcceptance();
        journeyOwner = identity.ContentId;
        sceneGrace = 0;
        run.Start(current, stamp, zone, mode, Environment.TickCount64);
        next = 0;
        Note(!run.Active ? run.Status : target != null
            ? $"启动{ModeName(mode)}，阶段 {current.Sequence}，候选 {target.DataId}，{target.Evidence}。"
            : $"启动{ModeName(mode)}，阶段 {current.Sequence}，正在从任务栏、地图和现场查找目标。");
    }

    private void PrepareRide()
    {
        var mount = options.Mount && options.MountId != 0 && RideController.Unlocked(options.MountId) &&
            data.GetExcelSheet<Lumina.Excel.Sheets.Mount>().GetRowOrDefault(options.MountId) != null ? options.MountId : 0;
        initialMount = ride.Stable ? ride.CurrentMount : 0;
        nav.MountId = ride.MountId = mount;
        nav.AutoPayFares = options.AutoPayFares;
        nav.Roulette = options.Mount && (options.UseRoulette || mount != options.MountId);
        if (options.Mount && options.Diagnostics)
            log.Information("[WAYFINDER] 本次行程骑乘 · 沿用 {Current}，空中 {Flight}，下次召唤偏好 {Preferred}，已核实坐骑 {Mount}，轮盘 {Roulette}。", initialMount, ride.Flying, options.MountId, mount, nav.Roulette);
    }

    private void RecordGoals(QuestEntry quest)
    {
        if (!options.Diagnostics) return;
        var summary = string.Join("、", goals.Take(8).Select(g =>
            $"{g.Kind} {g.DataId}@{g.Territory} {g.Confidence} {g.Evidence}"));
        log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Stage} 候选 {Count} · {Goals}",
            quest.Id, quest.Sequence, goals.Length, summary);
    }

    private void Note(string note, uint? questId = null)
    {
        if (note == lastEvent) return;
        lastEvent = note;
        while (history.Count >= 100) history.Dequeue();
        history.Enqueue($"{DateTime.Now:HH:mm:ss}   {note}");
        displayedRecords = null;
        if (options.Diagnostics)
        {
            var id = MapActive && !BatchActive ? seeking?.Id ?? following?.Source ?? 0 :
                !run.Active && acceptance.Active ? acceptance.Quest : chosen;
            log.Information("[WAYFINDER] 任务 {Id}，{Note}", questId ?? id, note);
        }
    }

    private void Stop(string reason)
    {
        // Revoke the intent before releasing external controllers. A late
        // callback or a failed cleanup cannot re-arm this execution.
        var stoppedOwner = ExecutionOwner;
        npcLanding = null;
        ClearSearches();
        var stoppedQuest = MapActive && !BatchActive ? seeking?.Id ?? following?.Source ?? 0 : chosen;
        EndEmote(Environment.TickCount64);
        run.Cancel(reason);
        EndProcurement();
        dialog?.ResetWindows();
#if JOURNAL
        WayJournal.Note("收到停止请求", $"任务 {stoppedQuest}", source: reason == "已手动停止。" ? "玩家输入" : "来源未明");
        WayJournal.End("停止执行");
#endif
        checkedCompletion = run.Revision;
        pathfinderRetry = null;
        pendingPathfinder = null;
        recovery.Clear();
        // A late completion or acceptance must not revive a stopped chain.
        if (run.QuestId != 0) handIns.Ignore(journeyOwner, run.QuestId);
        if (seeking != null) handIns.Ignore(ExecutionOwner, seeking.Id);
        if (acceptance.Active) handIns.Ignore(identity.ContentId, acceptance.Quest);
        manualUntil = retryPoll = readBackoff = 0;
        dialog?.Free.Stop();
        dialog?.ForgetQuiz();
        dialog?.CancelUnlocks();
        batch = null;
        if (offerSession is { } offer) stoppedOffer = (stoppedOwner, offer.Quest.Id);
        else if (acceptance.Introducing) stoppedOffer = (identity.ContentId, acceptance.Quest);
        if (MapActive) StopMap();
        ResetCombat();
        ResetAcceptance();
        ResetInputs();
        Note(reason, stoppedQuest);
        next = 0;
    }

    private void ResetInputs(bool keepDive = false)
    {
        liveSearch?.ResetWait();
        investigating = null;
        nav.Stop();
        pathfinderTrip = null;
        passage = null;
        cityTrip = null;
        ticketTrip = null;
        nav.ClearWaterKey();
        initialMount = keepDive && options.Mount && ride.Diving && ride.Stable ? ride.CurrentMount : 0;
        settling = null;
        pendingInteraction = waterWait = 0;
        swimmingRoute = wasDiving = false;
        dockWatch.Reset();
        lastDockInput = 0;
        ferry.Reset();
        ride.Reset();
        dialog.Reset();
        cutscene.Reset();
        screen.Reset();
        sceneGrace = resumeUi = nextMoviePage = dialogEnd = 0;
    }

    private bool ReadyAfterStop(long now)
    {
        if (!nav.Stopping) return true;
        var result = nav.AwaitStop(now);
        if (result == TravelState.Blocked) { Recover(nav.Status); return false; }
        Note(nav.Status);
        return result == TravelState.Arrived;
    }

    private void Interact(QuestEntry quest, Objective goal, long now)
    {
        var input = dialog.ReadInput();
        if (input == QuestInteraction.InputState.Wait) { pendingInteraction = now + 100; return; }
        if (!nav.FreeForInteraction(now))
        {
            pendingInteraction = now + 600;
            Note("等待导航释放，随后自动核对目标。");
        }
        else if (WaitForStillness(now, goal))
        {
            if (run.State == Journey.Verifying) pendingInteraction = now + 100;
            return;
        }
        else if (goal.EventItemId != 0 && (!run.Current(quest, reader.ReadProgress(quest)) ||
            !QuestInteraction.PendingItem(goal, reader.ReadObjectives(quest, zone, position))))
        {
            run.NotSent();
            Recheck(now, "任务道具使用前，进度或现场目标有变化，重新核对。");
        }
        else if (goal.Discovered && !StillDiscoverable(quest, goal))
        {
            DiscoveryMiss(goal, now, AttemptResult.Unavailable);
            run.NotSent();
            Recheck(now, "任务条目或现场实例已变化，重新核对搜索对象。");
        }
        else if (!dialog.Begin(quest, goal, now))
        {
#if JOURNAL
            WayJournal.Note("交互未确认", $"任务 {quest.Id} 阶段 {quest.Sequence} 表号 {goal.DataId} 窗口活动 {dialog.Active}", true);
#endif
            if (!dialog.Active && goal.EventItemId != 0)
            {
                run.ItemUnavailable(now, dialog.Status, BatchActive);
                ResetInputs(keepDive: true);
                Note(run.Status);
                return;
            }
            if (!dialog.Active)
            {
                DiscoveryMiss(goal, now, AttemptResult.Unavailable);
                run.NotSent();
            }
            Recheck(now, dialog.Status);
        }
        else
        {
            run.MarkRequested(now);
            SentDiscovery(quest, goal, now);
            if (goal.EventItemId != 0) run.MarkSubmitted();
#if JOURNAL
            WayJournal.Note("交互已请求", $"任务 {quest.Id} 阶段 {quest.Sequence} {goal.Kind} 表号 {goal.DataId} 道具 {goal.EventItemId != 0}");
#endif
            Note(dialog.Status);
        }
    }

    private DialogState Talk(long now, bool cinematic)
    {
        var playback = QuestInteraction.Playback(dialog.Accepting, options.AdvanceOnAccept, options.SkipOnAccept,
            options.Advance, options.SkipDialogue, options.SkipCutscenes);
        var outcome = dialog.Poll(now, playback.Advance, !dialog.Accepting && options.HandIn, playback.Rapid,
            options.SelectOptions, options.AnswerStyle, cinematic, trustedCinematic: !cinematic || cutscene.TrustedDialog,
            allowHidden: options.AutoHandleScenes, crossZones: options.CrossZones, reading: playback.Reading);
        if (dialog.Observed || dialog.OutcomeObserved) run.ObserveResponse();
        if (dialog.OptionalRewardOpen) run.MarkRewardWindow(dialog.RequestSent);
        if ((dialog.Submitted || dialog.OutcomeSubmitted) && run.State == Journey.Verifying) run.MarkSubmitted();
        if (outcome == DialogState.Waiting && (dialog.ReadingPage || dialog.LastProgress == now))
            run.ReadingPage(now);
#if JOURNAL
        if (outcome is DialogState.Finished or DialogState.NoResponse or DialogState.NeedsUser)
            WayJournal.Note("交互反馈", $"{outcome} 已观察 {dialog.OutcomeObserved} 已提交 {dialog.OutcomeSubmitted}",
                outcome is DialogState.NoResponse or DialogState.NeedsUser);
#endif
        return outcome;
    }

    private void Recheck(long now, string reason, bool retry = false)
    {
        run.Recheck(now, reason, retry);
        ResetInputs(keepDive: true);
        next = now + 250;
        Note(run.Status);
    }

    // An explicitly started quest can already be mid-conversation. Attach
    // without clicking an NPC, and always refresh the actual journal first.
    private void ContinueStory(long now, bool cinematic)
    {
        if (now < nextMoviePage || run.Mode == RouteMode.Lead || chosen != run.QuestId ||
            !QuestCutscene.CurrentQuest(chosen, activeRun: true)) return;
        nextMoviePage = now + 120;
        var entry = reader.ReadJournal().FirstOrDefault(q => q.Id == chosen);
        if (entry == null) return;
        if (selected?.Sequence != entry.Sequence) dialog.Reset();
        selected = entry;
        if (!dialog.BindJourney(entry, run.Locked, now)) return;
        var outcome = Talk(now, cinematic);
        if (outcome == DialogState.NeedsUser) Recover(dialog.Status);
        else
        {
            if (outcome == DialogState.Progress && dialog.LastProgress == now) run.DialogProgress(now);
            Note(dialog.Status);
        }
    }

    private bool Movie(long now)
    {
        var ownedBefore = cutscene.OwnsTransfer(chosen);
        var prior = cutscene.Status;
        var cg = cutscene.Poll(chosen, now, options.Diagnostics, options.SkipCutscenes, activeRun: true);
        if (cg == CutsceneResult.None) return now < resumeUi;
        if (cg == CutsceneResult.Blocked) { Recover(cutscene.Status); return true; }
        if (nav.Running) nav.Stop();
        if (cg == CutsceneResult.Dialog) ContinueStory(now, true);
        else if (cg == CutsceneResult.Ended)
        {
            if (ownedBefore) sceneGrace = now + 3000;
            resumeUi = next = now + 550;
            dialogEnd = 0;
            dialog.ResumeAfterScene(now);
            Note(cutscene.Status);
        }
        else if (cutscene.Status.Length > 0 && cutscene.Status != prior) Note(cutscene.Status);
        return true;
    }

    private bool HandleScreen(long now, bool interaction, bool openStory)
    {
        var queued = run.State == Journey.WaitingForUi;
        var hidden = gui.GameUiHidden;
        var movie = InMovie;
        var unreadable = !WayNavigation.InputAvailable;
        var blocked = hidden || movie || unreadable || openStory || queued && dialog.InEvent;
        if (!blocked && !screen.Active && !cutscene.Active) return now < resumeUi;
        if (Unsafe(true, allowMovie: true) is { } reason) { Recover(reason, failure: false); return true; }
        var state = screen.Check(now, blocked, options.AutoHandleScenes || !movie && !hidden,
            journeyOwner, identity.ContentId, story: run.Mode != RouteMode.Lead &&
                (movie || openStory || interaction && dialog.VisibleDialogue));
        if (state == UiStep.Cancel || chosen != run.QuestId)
        {
            Recover(!options.AutoHandleScenes ? "等待过场或界面恢复。" :
                "等待重新核实角色、界面和任务进度。", failure: false);
            return true;
        }
        if (blocked && nav.Running) nav.Stop();
        if (unreadable)
        {
            if (interaction) dialog.SuspendDialogue();
            Note("等待游戏输入恢复。");
            return true;
        }
        if ((movie || cutscene.Active) && run.Mode != RouteMode.Lead && Movie(now))
            return true;
        if (state == UiStep.Hold)
        {
            // Only a visible, owned dialogue may continue while the HUD is
            // hidden. The normal Tick still checks quest identity and progress.
            if (!movie && hidden && interaction && dialog.VisibleDialogue)
            {
                if (dialog.ResumeDialogue(now)) run.ResumeUi(now);
                return false;
            }
            if (openStory && !movie && now >= resumeUi)
            {
                ContinueStory(now, false);
                return true;
            }
            if (interaction && hidden) dialog.SuspendDialogue();
            Note("等待过场或游戏界面恢复，随后自动核对任务进度。");
            return true;
        }
        if (state != UiStep.Resume) return false;
        if (queued) { Recover("界面已恢复，重新检查行程。", failure: false); return true; }
        run.ResumeUi(now);
        if (interaction) dialog.ResumeDialogue(now);
        else if (dialog.Active) dialog.Reset();
        next = now;
        Note("游戏界面已恢复，重新核对任务和现场对象。");
        return true;
    }

    // A verified quest cutscene may unload the player before the next
    // journal update. Never drive navigation or native UI during this gap.
    private bool FollowSceneLoad(long now)
    {
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType == 0 || objects.LocalPlayer == null;
        if (run.State != Journey.SceneLoad)
        {
            if (!loading && client.TerritoryType == zone) return false;
            if (!run.BeginSceneLoad(run.AtGate || cutscene.OwnsTransfer(chosen) || now < sceneGrace, journeyOwner, now,
                    options.AutoHandleScenes))
                return false;
            nav.Stop();
            cutscene.Reset();
            pendingInteraction = sceneGrace = dialogEnd = 0;
            next = now;
            Note(run.Status);
        }
        if (flags[ConditionFlag.LoggingOut] || !client.IsLoggedIn && !loading || client.IsPvP ||
            flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || nav.ManualMovement)
        {
            Recover("等待转场与当前操作结束。", failure: false);
            return true;
        }
        if (now < next) return true;
        next = now + 160;
        // A story room can start its cutscene before the HUD is shown again.
        // Once the room and journal have settled, let the normal scene handler run.
        var roomMovie = !loading && options.AutoHandleScenes && InMovie &&
            run.Locked is { Kind: GoalKind.Talk, GateTo: > 0 } guide && client.TerritoryType == guide.GateTo;
        bool busy = loading || !client.IsLoggedIn || client.TerritoryType > ushort.MaxValue ||
            !roomMovie && (gui.GameUiHidden || flags[ConditionFlag.WatchingCutscene] ||
                flags[ConditionFlag.WatchingCutscene78] || flags[ConditionFlag.OccupiedInCutSceneEvent]);
        var player = busy ? null : objects.LocalPlayer;
        var area = player == null ? (ushort)0 : (ushort)client.TerritoryType;
        var id = player == null || player.EntityId is 0 or 0xE0000000 || !Expedition.Valid(player.Position)
            ? 0UL : identity.ContentId;
        QuestEntry? quest = null;
        if (id != 0 && id == journeyOwner)
        {
            journal = reader.ReadJournal();
            quest = journal.FirstOrDefault(q => q.Id == chosen);
        }
        var stamp = quest == null ? 0 : reader.ReadProgress(quest);
        var done = id != 0 && id == journeyOwner && quest == null && reader.Completed(chosen);
        var resumed = run.CheckSceneLoad(id, area, quest, stamp, done, now, player?.Position);
        if (run.State == Journey.SceneLoad) return true;
        if (run.RestoreRequest())
        {
            Recover("转场后重新定位。");
            return true;
        }
        if (resumed && player != null)
        {
            owner = player.EntityId;
            zone = area;
            position = player.Position;
            selected = quest;
#if JOURNAL
            WayJournal.Frame(now, zone, position, run.State, run.Locked);
            WayJournal.Note("转场后重新定位", $"区域 {zone} 任务 {chosen} 阶段 {quest?.Sequence ?? 0}");
#endif
            goals = [];
        }
        if (run.State == Journey.Verifying) dialog.ResumeAfterScene(now);
        else ResetInputs();
        if (resumed) sceneGrace = now + 3500;
        next = now + 400;
        Note(run.Status);
        return true;
    }

    private sealed class EmoteAttempt(QuestEntry quest, Objective goal, int step, long now)
    {
        internal readonly uint Quest = quest.Id, Target = goal.DataId;
        internal readonly byte Stage = quest.Sequence;
        internal readonly int Step = step;
        internal readonly EmoteOrder Action = goal.Emote!;
        internal long Next = now + 350, Sent;
        internal int Count;
        internal string Last = "";
    }

    private EmoteAttempt? emoteAttempt;
    private (uint Quest, byte Stage, string? Problem) lastEmoteIssue;

    private void EmoteFeedback(EmoteAttempt attempt, string message, bool fault = false)
    {
        if (attempt.Last == message) return;
        attempt.Last = message;
        var action = attempt.Action;
        var detail = $"阶段 {attempt.Stage} {action.Label} {attempt.Target} 地点 {action.LevelId} " +
            $"「{action.Name}」({action.Id}) · {message}";
        Note(detail, attempt.Quest);
#if JOURNAL
        WayJournal.Note("情感动作反馈", $"任务 {attempt.Quest} {detail}", fault);
#endif
    }

    private void EndEmote(long now, bool progress = false)
    {
        if (emoteAttempt is { Sent: > 0 } pending)
        {
            var elapsed = Math.Max(0, now - pending.Sent);
            EmoteFeedback(pending, progress
                ? $"请求后 {elapsed} 毫秒，任务进度已确认"
                : $"结束本次观察，最后一次请求后 {elapsed} 毫秒内未确认进度", !progress);
        }
        emoteAttempt = null;
        lastEmoteIssue = default;
    }

    private void ObserveEmote(long now, QuestEntry? quest, ulong stamp)
    {
        if (emoteAttempt is { } pending && (run.Steps != pending.Step || run.QuestId != pending.Quest || !run.Active))
            EndEmote(now, run.QuestId == pending.Quest && (run.Steps > pending.Step || run.State == Journey.Complete));
        if (!run.Active || run.Mode == RouteMode.Lead || quest == null || !run.Current(quest, stamp)) return;
        var issue = reader.EmoteIssue;
        if (issue == null) { lastEmoteIssue = default; return; }
        if (lastEmoteIssue == (quest.Id, quest.Sequence, issue)) return;
        lastEmoteIssue = (quest.Id, quest.Sequence, issue);
        Note($"阶段 {quest.Sequence} 未能确定情感动作，{issue}", quest.Id);
#if JOURNAL
        WayJournal.Note("情感动作未匹配", $"任务 {quest.Id} 阶段 {quest.Sequence} {issue}", true);
#endif
    }

    private void PerformEmote(QuestEntry quest, Objective goal, long now)
    {
        if (emoteAttempt == null || emoteAttempt.Quest != quest.Id || emoteAttempt.Stage != quest.Sequence ||
            emoteAttempt.Action != goal.Emote || emoteAttempt.Target != goal.DataId)
        {
            EndEmote(now);
            emoteAttempt = new(quest, goal, run.Steps, now);
            EmoteFeedback(emoteAttempt, "已核实动作和地点，等待站稳");
        }
        var attempt = emoteAttempt;
        if (now < attempt.Next) return;
        attempt.Next = now + 650;
        if (attempt.Sent != 0)
        {
            if (now - attempt.Sent < 7000) return;
            if (attempt.Count >= 2)
            {
                EmoteFeedback(attempt, "两次动作请求后均未确认进度，等待重新核对任务和站位", true);
                if (!BatchActive && now - attempt.Sent >= 30000)
                {
                    EndEmote(now);
                    Recheck(now, "任务还未推进，重新确认动作目标。");
                }
                return;
            }
        }
        var blocked = ride.Mounted || ride.Flying || ride.Transition ? "等待下坐骑和落地" :
            dialog.InEvent ? "等待当前交互结束" :
            nav.ManualMovement || dialog.ReadInput() != QuestInteraction.InputState.Clear ? "等待手动操作结束" :
            !nav.FreeForInteraction(now) ? "等待导航释放控制" :
            dialog.AcceptanceBlocker() ?? Unsafe(false);
        if (blocked != null) { EmoteFeedback(attempt, blocked); return; }
        if (!run.Current(quest, reader.ReadProgress(quest))) return;
        if (!QuestEmote.TrySend(objects, client, flags, data, journeyOwner, identity.ContentId,
                owner, zone, quest, goal, out var reason))
        {
            EmoteFeedback(attempt, reason, true);
            return;
        }
        attempt.Sent = now;
        attempt.Count++;
        EmoteFeedback(attempt, attempt.Count == 1 ? "游戏已受理，等待任务进度确认" :
            "上次请求未见进度，重新核对目标后再次发出，等待任务进度确认");
    }

    private long nextFree;
    private void UpdateFreeDialogue(long now)
    {
        if (!options.FreeEnabled || now < nextFree) return;
        nextFree = now + 60;
        var free = dialog.Free;
        if (!client.IsLoggedIn || flags[ConditionFlag.LoggingOut] || flags[ConditionFlag.BetweenAreas] ||
            flags[ConditionFlag.BetweenAreas51] || objects.LocalPlayer is not { IsDead: false } player)
        { free.Reset(); dialog.CancelUnlocks(); return; }
        var occupied = dialog.InEvent;
        var openDialogue = free.Enter(player.GameObjectId, client.TerritoryType, occupied, now);
        if (!openDialogue && (occupied || !dialog.Unlocking)) return;
        // Do not take over a task or an offer when its own options were disabled,
        // the user just stopped it, or the last quest window is still closing.
        if (Executing || dialog.Active || acceptance.Active || acceptance.PendingStart != 0 ||
            offerWindow && now - offerSeen <= 10000 || dialog.VisibleOffer().Length != 0 ||
            occupied && options.SkipWeaponQuests && SkipWeapon(QuestInteraction.OfferEvent()))
        { free.Stop(); dialog.CancelUnlocks(); return; }
        if (client.IsPvP || flags[ConditionFlag.InCombat] || flags[ConditionFlag.TradeOpen] ||
            flags[ConditionFlag.Unconscious] || flags[ConditionFlag.PlayingMiniGame] ||
            !options.AutoHandleScenes && (InMovie || gui.GameUiHidden) || player.IsCasting ||
            nav.ManualMovement)
        { free.Pause(); dialog.CancelUnlocks(); return; }
        if (options.AutoUnlockDuties && identity.IsLoaded && identity.ContentId != 0 &&
            !InMovie && !flags[ConditionFlag.BoundByDuty] && !flags[ConditionFlag.BoundByDuty56] &&
            !flags[ConditionFlag.BoundByDuty95] && registeredStart == default &&
            dialog.PollUnlock(identity.ContentId, client.TerritoryType, now,
                !nav.Running && !nav.Stopping && !nav.ManualMovement && !ride.Transition && !ride.Mounted))
            return;
        if (openDialogue)
            dialog.PollFree(now, options.FreeAdvance, options.FreeChoices, options.AnswerStyle, InMovie);
    }

    private readonly HandInWatch handIns = new();
    private long nextHandIn;

    private void ObserveHandIns(long now)
    {
        if (!options.ContinueChain || !options.FollowManualHandIns || flags[ConditionFlag.LoggingOut] ||
            !client.IsLoggedIn && !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51])
        {
            handIns.Reset();
            return;
        }
        if (Executing || now < nextHandIn || catalogArea == 0 || catalogOwner == 0 ||
            !identity.IsLoaded || identity.ContentId != catalogOwner || client.IsPvP ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon]) return;
        nextHandIn = now + 250;
        var source = reader.ObserveHandIn(handIns, catalogOwner, now);
        if (source == 0 || registeredStart.Quest != 0 || acceptance.Active) return;
        if (data.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(source) is
            { IsRepeatable: false, RepeatIntervalType: 0, DailyQuestPool: 0 })
            BeginFollow(catalogOwner, source, now);
    }

    private long typingUntil;

    // ImGui is only queried by Draw, even while WAYFINDER itself is hidden.
    private void CaptureTyping(bool typing)
    {
        if (typing) typingUntil = Environment.TickCount64 + 100;
    }

    private readonly LocalToolkit.TravelActivity travelActivity = new("Wayfinder");
    private void Update(IFramework f)
    {
#if JOURNAL
        JourneyJournal.Pulse();
#endif
        if (disposed || f.IsFrameworkUnloading) return;
        var now = Environment.TickCount64;
        UpdateHudRecovery(now);
        if (options.Diagnostics && client.IsLoggedIn && objects.LocalPlayer != null) CheckHotbarInput(now);
        if (!tactics.Flush(now)) log.Warning("[WAYFINDER] 任务策略统计暂时无法保存，稍后重试。");
        if (dialog.WatchingInventory)
        {
            try { dialog.ObserveInventory(now, client.IsLoggedIn && !gui.GameUiHidden && !InMovie &&
                !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] && !flags[ConditionFlag.LoggingOut]); }
            catch (Exception) { dialog.CancelInventoryObservation(); }
        }
        try
        {
            if (client.IsLoggedIn && !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51])
                dialog.ObserveWindowExit(now);
            var owned = !Executing || Expedition.OwnsCharacter(ExecutionOwner, identity.ContentId,
                client.IsLoggedIn, flags[ConditionFlag.LoggingOut]);
            var otherPathfinder = !nav.Pathfinder.Active && (Executing || nav.Running || acceptance.Active ||
                options.FreeEnabled || offerWindow || registeredStart.Quest != 0) && nav.Pathfinder.Busy;
            travelActivity.Set(owned && (Executing || acceptance.Active || nav.Running || recovery.Pending));
            movement.Update(now, owned && (Executing || acceptance.Active || nav.Running || recovery.Pending),
                fight != null || nav.ManualMovement || otherPathfinder);
            fieldRotation?.RetryRelease(now);
            if (now < readBackoff) return;
            nav.ClearWaterKey();
            nav.SampleMovement(now < typingUntil, pluginStopOnly: false, cinematic: InMovie);
            ObserveTransfer(now);
            if (run.RestoreRequest()) Recover("正在重新核实原任务及行程。", failure: false);
            if (procurement != null && !recovery.Pending && passage == null && pathfinderTrip == null &&
                cityTrip == null && ticketTrip == null)
            {
                TickProcurement(now);
                return;
            }
            if (otherPathfinder)
            {
                // An acknowledged release can still hold our dispatch slot for
                // a few frames. Keep the fight and its fallback choice intact.
                if (nav.Pathfinder.Releasing) return;
                if (fight != null) ResetCombat();
                if (Executing && !recovery.Pending && (nav.Running || passage != null || mapRoute ||
                    mapDirect != null || cityTrip != null || ticketTrip != null || pathfinderTrip != null))
                    Recover("探路者正由其他行程控制，已让出移动。", failure: false);
                if (Executing) Note("等待探路者空闲或恢复可读状态。");
                if (recovery.Pending) recovery.Wait();
                return;
            }
            if (YieldControl(now))
            {
                liveSearch?.ResetWait();
                investigating = null;
                ResetCombat(resetRotation: !recovery.Pending);
                return;
            }
            if (pathfinderTrip is { } path) { FollowPathfinder(path, now); return; }
            CheckPartyTravel(now);
            if (owned) ReleaseReachableStand(now);
            if (UpdateCity(now) || UpdateTransport(now) || UpdateCombat(now)) return;
            if (recovery.Pending) return;
            UpdateCatalog(now);
            // All three completion paths (normal, travel and scene change)
            // arrive here. Only a journey started in continuous mode owns a chain.
            if (run.State == Journey.Complete && !Executing && run.Revision != checkedCompletion)
            {
                if (options.ContinueChain && run.Mode == RouteMode.Continuous && chosen == run.QuestId && !SkipWeapon(chosen) &&
                    journeyOwner != 0 && !flags[ConditionFlag.LoggingOut])
                {
                    if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                        client.IsLoggedIn && identity.ContentId == 0) return;
                    if (client.IsLoggedIn && journeyOwner == identity.ContentId &&
                        !BeginFollow(journeyOwner, chosen, now)) return;
                }
                checkedCompletion = run.Revision;
            }
            ObserveHandIns(now);
            if (options.FreeEnabled && (Executing || acceptance.Active))
            {
                dialog.Free.Stop();
                dialog.CancelUnlocks();
            }
            if (MapActive && !BatchActive) { UpdateMap(now); return; }
            if (BatchActive && UpdateBatch(now)) return;
            // Independent of the preview refresh and the visibility of /wf.
            if (!run.Active && (options.WatchOffers || acceptance.Watching))
                ObserveAcceptance(now);
            if (!Executing && options.FreeEnabled) UpdateFreeDialogue(now);
            if (run.Active)
            {
                if (passage != null) { Follow(passage, now); return; }
                if (FollowSceneLoad(now)) return;
                if (objects.LocalPlayer is not { } actor || actor.EntityId != owner || zone != client.TerritoryType)
                { Recover("正在核对角色和新地图。", failure: false); return; }
                if (initialMount != 0 && !ride.Mounted && !ride.Flying && !ride.Transition) initialMount = 0;
                var interaction = run.State == Journey.Verifying && dialog.Active;
                var openStory = !interaction && run.Mode != RouteMode.Lead &&
                    (dialog.OpenDialogue || options.SelectOptions && dialog.OpenConfirmation(chosen));
                if (WayNavigation.InputAvailable && (interaction || openStory || nav.Stopping || pendingInteraction != 0 ||
                    screen.Active || InMovie || gui.GameUiHidden))
                {
                    var input = dialog.ReadInput();
                    if (input == QuestInteraction.InputState.Wait)
                    {
                        if (interaction && dialog.ReadingPage) run.ReadingPage(now);
                        if (Unsafe(true, allowMovie: true) is { } refuse) Recover(refuse, failure: false);
                        return;
                    }
                }
                if (run.AtGate && run.Locked is { GateTo: 896, Territory: 896, DataId: 2010879 } &&
                    FactoryLink.AtFirstArea(actor.Position))
                {
                    Recheck(now, "已回到第一区，重新规划至工厂出口。");
                    return;
                }
                if (HandleScreen(now, interaction, openStory)) return;
                if (run.Mode != RouteMode.Lead && !client.IsPvP && client.IsLoggedIn &&
                    !flags[ConditionFlag.LoggingOut] && !flags[ConditionFlag.Unconscious] &&
                    (flags[ConditionFlag.InCombat] || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] ||
                     ride.Transition || !interaction && dialog.InEvent))
                {
                    if (nav.Running) nav.Stop();
                    Note("正在战斗、读条或切换活动，结束后自动接续当前任务。");
                    return;
                }
                if (run.State == Journey.AwaitProgress && !flags[ConditionFlag.Unconscious] &&
                    client.IsLoggedIn && !flags[ConditionFlag.LoggingOut] && !client.IsPvP &&
                    (flags[ConditionFlag.InCombat] || flags[ConditionFlag.OccupiedInEvent] ||
                     flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.Occupied] ||
                     flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]))
                {
                    if (run.Expired(now)) Recheck(now, "条件已变化，重新读取任务。");
                    return;
                }
                if (Unsafe(run.State == Journey.Verifying, allowMovie: interaction && options.AutoHandleScenes &&
                    gui.GameUiHidden && !InMovie && dialog.VisibleDialogue) is { } blocked) { Recover(blocked, failure: false); return; }
            }
            if (!client.IsLoggedIn || flags[ConditionFlag.LoggingOut])
            {
                if (owner != 0)
                {
                    run.ObserveJournal(0, []);
                    owner = chosen = 0;
                    journalOwner = chosenOwner = 0;
                    goals = []; journal = []; selected = null;
                    history.Clear(); displayedRecords = null; filter = lastEvent = ""; initialized = false; run.Clear();
                }
                context = "等待角色登录。";
                return;
            }
            if (now < next || initialized && !open && !run.Active) return;
            next = now + (run.Active ? 220 : 1100);
            if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                client.TerritoryType == 0 || client.TerritoryType > ushort.MaxValue ||
                objects.LocalPlayer is not { } player) { context = "正在切换地图。"; return; }
            if (owner != player.EntityId)
            {
                if (run.Active) { Recover("正在核对角色与所在区域。", failure: false); return; }
                owner = player.EntityId;
                chosen = 0; selected = null; goals = [];
                run.Clear();
            }
            zone = (ushort)client.TerritoryType;
            position = player.Position;
#if JOURNAL
            if (owned && run.Active) WayJournal.Frame(now, zone, position, run.State, run.Locked);
#endif
            journal = reader.ReadJournal();
            journalOwner = identity.ContentId;
            run.ObserveJournal(identity.ContentId, journal);
            if (!initialized)
            {
                initialized = true;
                if (options.Diagnostics && !client.IsPvP)
                {
                    var sample = journal.Take(3).Select(q => reader.ReadObjectives(q, zone, position)).ToArray();
                    log.Information("[WAYFINDER] 只读核验 · 已接 {Count}，抽查 {Sample}，有地点 {Mapped}，本区可规划 {Local}。未启动执行。",
                        journal.Length, sample.Length, sample.Count(a => a.Length != 0),
                        sample.Count(a => Expedition.Choose(a, zone, position) != null));
                    try
                    {
                        var idle = nav.Inspect(now, out var mtr, out var ground, out var available);
                        log.Information("[WAYFINDER] 行程自检 · 导航空闲且兼容 {Idle}，SPARROW 与原生交通 {Sparrow}，MTR 行程 {Mtr}，地面寻路 {Ground}，自动换区 {Zones}，费用 {Fare}。未请求路线。",
                            idle, available.CanSubmit(LocalToolkit.NavigationEngine.Sparrow), mtr, ground, options.CrossZones, FareName(options.Strategy));
                    }
                    finally { nav.Stop(); }
                }
            }
            context = options.AutoHandleScenes && (InMovie || gui.GameUiHidden)
                ? Unsafe(true, allowMovie: true) ?? "过场或界面隐藏中，启动后将自动处理并复核任务。"
                : Unsafe(run.State == Journey.Verifying) ?? "";
            selected = journal.FirstOrDefault(q => q.Id == chosen);
            var stamp = selected == null || client.IsPvP ? 0 : reader.ReadProgress(selected);
            goals = selected != null && stamp != 0
                ? RouteObjectives(selected, stamp, position) : [];
            navigationHint = null;
            if (!run.Active)
            {
                if (open && page == View.Quests && run.State == Journey.Idle && context == "" &&
                    run.ForMode(RouteMode.Lead, goals, zone, position) is { } preview)
                    navigationHint = nav.PluginHint(now, NavigationGuide.Need(preview, zone, position,
                        options.Teleport && !PartyTravel, ride.Stable, ride.Flying, ride.InWater));
                return;
            }
#if JOURNAL
            if (selected != null && stamp != 0) WayJournal.Goals(selected, goals);
#endif
            if (!ReadyAfterStop(now)) return;
            var completed = selected == null && reader.Completed(chosen);
            if (BatchJournalGap(now, stamp, completed)) return;
            if (selected != null && stamp != 0 && CheckDelivery(selected, stamp, now)) return;
            if (options.ContinueChain && run.WaitingForCompletion(selected == null && !completed, now))
            {
                if (nav.Running) nav.Stop();
                Note("等待游戏确认任务完成。");
                return;
            }
            var revision = run.Revision;
            var step = run.Tick(selected, stamp,
                completed, zone, position, goals, now,
                requireLanding: initialMount != 0 && !ride.InWater, awaitingReply: dialog.AwaitingReply,
                reachable: dialog.CanReach, onHuntGround: (options.AutoFieldCombat || goals is [{ Kind: GoalKind.Unknown }]) &&
                    !ride.Flying && !ride.Mounted && !ride.InWater && !ride.Transition);
            ObserveEmote(now, selected, stamp);
            ReadDiscoveryResult(now, revision);
#if JOURNAL
            WayJournal.Choice(chosen, step);
#endif
            if (revision != run.Revision)
            {
                if (run.RestoreRequest())
                {
                    Recover("等待原任务日志和位置恢复。");
                    return;
                }
                if (selected != null)
                {
                    goals = run.Remaining(selected, stamp, goals);
                    if (run.State == Journey.Paused) RecordGoals(selected);
                }
                ResetInputs(keepDive: run.Active);
                Note(run.Status);
                return;
            }
            if (step.Intent != Intent.Travel && run.State == Journey.Travelling)
            {
                if (!nav.CanReleaseAtGoal(position, now)) { Recover("等待其他导航释放。"); return; }
                nav.StopForInteraction(now);
                if (!ReadyAfterStop(now)) return;
            }
            if (run.State == Journey.AwaitProgress && step is { Intent: Intent.Wait, Goal.Kind: GoalKind.Unknown } &&
                AdvanceSearch(now, failedRoute: false)) return;
            if (DeferBatchStep(now, step, stamp)) return;
            if (run.State == Journey.AwaitProgress && run.Mode != RouteMode.Lead && selected != null &&
                step.Intent == Intent.Wait && step.Goal is { Kind: GoalKind.Emote, Emote: not null } actionTarget &&
                run.Current(selected, stamp))
            {
                PerformEmote(selected, actionTarget, now);
                return;
            }
            switch (step.Intent)
            {
                case Intent.Travel when step.Goal is { } goal:
                    if (step.Adjust && !ride.InWater && !ride.Mounted && !ride.Flying && !ride.Transition)
                    {
                        var site = run.NeedsSidestep(goal, position)
                            ? WayNavigation.StandSite.RetryActor : WayNavigation.StandSite.TaskActor;
                        if (nav.Move(position, goal, now, adjust: true, site: site) == TravelState.Blocked)
                            RouteFailure(now, nav.Status, nav.Exhausted);
                        else Note(nav.Status);
                    }
                    else Travel(goal, now);
                    break;
                case Intent.Use when step.Goal is { } live && selected != null:
                    Interact(selected, live, now);
                    break;
                case Intent.Watch:
                    if (pendingInteraction != 0)
                    {
                        if (now < pendingInteraction) break;
                        pendingInteraction = 0;
                        if (selected == null || step.Goal is not { } waiting || !run.Current(selected, reader.ReadProgress(selected)))
                            Recheck(now, "任务已更新，重新读取当前目标。");
                        else Interact(selected, waiting, now);
                        break;
                    }
                    if (dialogEnd != 0)
                    {
                        if (now - dialogEnd >= 3500 && !dialog.InEvent && !dialog.RecoveryWindow &&
                            selected != null && run.Current(selected, reader.ReadProgress(selected)))
                        {
                            var recipient = run.Locked?.Kind == GoalKind.Talk
                                ? DeliveryRequirements.Read(data, selected, objects.LocalPlayer?.ClassJob.RowId ?? 0)?.Recipient
                                : null;
                            if (!run.ReceiptPending) DiscoveryMiss(run.Locked, now, AttemptResult.NoReply);
                            run.AfterDialogue(now, BatchActive, recipient ?? 0);
                            ResetInputs(keepDive: true);
                            Note(run.Status);
                        }
                        break;
                    }
                    var outcome = Talk(now, false);
                    if (outcome == DialogState.NoResponse)
                    {
                        DiscoveryMiss(run.Locked, now, AttemptResult.NoReply);
                        run.NoResponse(now, position);
                        ResetInputs(keepDive: run.Active);
                        Note(run.Status);
                    }
                    else if (outcome == DialogState.NeedsUser) Recover(dialog.Status);
                    else
                    {
                        if (outcome == DialogState.Progress && dialog.LastProgress == now) run.DialogProgress(now);
                        if (outcome == DialogState.Finished) dialogEnd = now;
                        Note(dialog.Status);
                    }
                    break;
                default: Note(step.Reason); break;
            }
        }
        catch (Exception error)
        {
#if JOURNAL
            WayJournal.Note("任务状态读取异常", fault: true);
#endif
            ResetCombat();
            readBackoff = now + 1500;
            if (Executing) Recover("数据读取异常，稍后重试。");
            else { dialog.Free.Stop(); dialog.CancelUnlocks(); HoldAcceptance(now); nextAcceptance = now + 1500; }
            context = "暂时无法核对游戏数据。";
            next = now + 5000;
            if (now >= warnAt)
            {
                warnAt = now + 20000;
                log.Warning("[WAYFINDER] 游戏状态读取失败 {Type}。", error.GetType().Name);
            }
        }
#if JOURNAL
        finally
        {
            WayJournal.Phase(run.State, MapActive && !BatchActive ? MapPhase : null);
            // A completed quest may still start a follow-up on the next tick.
            if (!Executing && !recovery.Pending && (run.State != Journey.Complete || checkedCompletion == run.Revision))
                WayJournal.End(run.State == Journey.Complete ? "任务完成" : "执行结束");
        }
#endif
    }

    public void Dispose()
    {
        if (disposed) return;
        CommitReadingSpeed();
        disposed = true;
        ResetHudRecovery();
        tactics.Flush(long.MaxValue);
        EndEmote(Environment.TickCount64);
        EndProcurement();
        vendor?.Dispose();
        quoteClient?.Dispose();
#if JOURNAL
        WayJournal.End("插件卸载");
#endif
        ResetCombat();
        UnregisterFieldCombat();
        UnregisterOptions();
        framework.Update -= Update;
#if JOURNAL
        JourneyJournal.Close();
#endif
        try { movement.Dispose(); }
        finally { LocalToolkit.ReloadBridge.Detach(); }
        travelActivity.Dispose();
        lifecycle.UnregisterListener(OnDockWindow);
        lifecycle.UnregisterListener(OnAcceptWindow);
        ResetAcceptance();
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        if (main) commands.RemoveHandler("/wayfinder");
        if (alias) commands.RemoveHandler("/wf");
        dialog.Reset();
        nav.ClearWaterKey();
        nav.Dispose();
    }
}
