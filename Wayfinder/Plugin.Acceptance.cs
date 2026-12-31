using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly AcceptanceWatch acceptance = new();
    private long nextAcceptance, offerSeen;
    private uint offerEvent;
    // Retain only a confirmed journal addition, never a title or an open offer.
    private (ulong Owner, uint Quest) registeredStart;
    private long startMissing, startReady;
    private (ulong Owner, uint Quest) stoppedOffer;
    private bool offerWindow;
    private ICallGateProvider<int>? optionsApi;
    private ICallGateProvider<string, bool, bool>? optionApi;

    // This bridge is optional. Only record successfully registered functions
    // so a collision cannot unregister somebody else's provider.
    private void RegisterOptions()
    {
        try
        {
            var read = pi.GetIpcProvider<int>("Wayfinder.Options.v1");
            read.RegisterFunc(ReadOptions);
            optionsApi = read;
            var write = pi.GetIpcProvider<string, bool, bool>("Wayfinder.Option.v1");
            write.RegisterFunc(SetOption);
            optionApi = write;
        }
        catch (Exception error)
        {
            UnregisterOptions();
            log.Warning("[WAYFINDER] 设置联动未启用 {Type}。", error.GetType().Name);
        }
    }

    private void UnregisterOptions()
    {
        try { optionApi?.UnregisterFunc(); optionApi = null; }
        catch (Exception error) { log.Warning("[WAYFINDER] 注销设置写入接口失败 {Type}。", error.GetType().Name); }
        try { optionsApi?.UnregisterFunc(); optionsApi = null; }
        catch (Exception error) { log.Warning("[WAYFINDER] 注销设置读取接口失败 {Type}。", error.GetType().Name); }
    }

    private bool OptionsBusy => disposed || framework.IsFrameworkUnloading || run.Active || BatchActive || MapActive || acceptance.Active;

    private int ReadOptions()
    {
        var current = options;
        return (current.Advance ? 1 : 0) | (current.SkipDialogue ? 2 : 0) |
            (current.SkipCutscenes ? 4 : 0) | (current.SkipOnAccept ? 8 : 0) | (OptionsBusy ? 16 : 0);
    }

    private bool SetOption(string key, bool desired)
    {
        if (OptionsBusy || !framework.IsInFrameworkUpdateThread) return false;
        var updated = options.Copy();
        int mask;
        switch (key)
        {
            case nameof(Settings.Advance): updated.Advance = desired; mask = 1; break;
            case nameof(Settings.SkipDialogue): updated.SkipDialogue = desired; mask = 2; break;
            case nameof(Settings.SkipCutscenes): updated.SkipCutscenes = desired; mask = 4; break;
            case nameof(Settings.SkipOnAccept): updated.SkipOnAccept = desired; mask = 8; break;
            default: return false;
        }
        if (((ReadOptions() & mask) != 0) == desired) return true;
        Save(updated);
        // Save retains the previous object on failure. A changed acceptance
        // switch must also discard the previous journal baseline immediately.
        if (!ReferenceEquals(options, updated) || ((ReadOptions() & mask) != 0) != desired) return false;
        if (mask == 8 && !options.WatchOffers) ResetAcceptance();
        return true;
    }

    private void WatchAcceptance()
    {
        // Other plugins can close the offer before the next framework tick.
        lifecycle.RegisterListener(AddonEvent.PostSetup, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PostShow, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PreHide, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "JournalAccept", OnAcceptWindow);
    }

    private void OnAcceptWindow(AddonEvent evt, AddonArgs args)
    {
        if (disposed || run.Active || !options.WatchOffers || !acceptance.Watching) return;
        // Daily can close the window before a framework tick or before the
        // global addon lookup returns it. Copy values inside the callback.
        var now = Environment.TickCount64;
        if (evt == AddonEvent.PostSetup)
        {
            stoppedOffer = default;
            ForgetOffer();
            acceptance.ClearOffer();
        }
        CaptureOffer(QuestInteraction.OfferTitle(args.Addon.Address), now);
    }

    private void CaptureOffer(string title, long now)
    {
        if (!offerWindow || now - offerSeen > 10000) offerEvent = 0;
        offerWindow = true;
        offerSeen = now;
        var id = QuestInteraction.OfferEvent();
        if (id != 0) offerEvent = id;
        acceptance.Offer(title, now);
    }

    private void ForgetOffer()
    {
        offerWindow = false;
        offerSeen = 0;
        offerEvent = 0;
    }

    private void ObserveIntroduction(ushort area, System.Numerics.Vector3 position, long now)
    {
        if (!acceptance.Watching || acceptance.Active || !offerWindow) return;
        if (nav.ManualMovement) return;
        if (now - offerSeen > 10000) { ForgetOffer(); return; }
        if (!dialog.InEvent)
        {
            if (now - offerSeen > 1200) ForgetOffer();
            return;
        }
        if (dialog.AcceptanceBlocker() != null) return;
        var current = QuestInteraction.OfferEvent();
        if (current == uint.MaxValue || offerEvent == uint.MaxValue ||
            current != 0 && offerEvent != 0 && current != offerEvent)
        { ForgetOffer(); return; }
        var title = acceptance.RecentTitle(now);
        var native = current != 0 ? current : offerEvent;
        if (!InMovie && !dialog.OpenDialogue) return;
        var speaker = dialog.OfferSpeaker();
        if (native == 0 && title.Length == 0 && speaker.Length == 0) return;
        var live = reader.Introduction(native, title, area, position, speaker);
        if (live is not {} intro) { nextAcceptance = now + 200; return; }
        if (SkipWeapon(intro.Quest.Id)) { ForgetOffer(); return; }
        if (offerSession is { } session && session.Quest.Id != intro.Quest.Id)
        {
            session.Yield();
            ForgetOffer();
            return;
        }
        if (!acceptance.Introduce(intro.Quest.Id, now)) { ForgetOffer(); return; }
        ForgetOffer();
        cutscene.Reset();
        dialog.BindAcceptance(intro.Quest, intro.Issuer, title.Length != 0, now);
        daily.Poll(now, options.CoordinateDaily, options.Diagnostics);
        if (options.Diagnostics)
            log.Information("[WAYFINDER] 接取剧情 {Quest} 在任务登记前开始，标题 {Title}，事件 {Event}，发放人 {Actor}。",
                intro.Quest.Id, title.Length != 0, native != 0, intro.Issuer.ObjectId != 0);
    }

    private void HoldAcceptance(long now)
    {
        // Temporary input, loading or a lost player pointer cannot authorize a
        // click. Keep the registered task, but require fresh identity and UI.
        startReady = startMissing = 0;
        acceptance.TakeStart(now, false);
        if (dialog.Accepting) dialog.SuspendDialogue();
    }

    private void ResetAcceptance()
    {
        registeredStart = default;
        startReady = startMissing = 0;
        if (dialog.Accepting)
        {
            dialog.Reset();
            cutscene.Reset();
        }
        acceptance.Reset();
        ForgetOffer();
        nextAcceptance = 0;
    }

    private void EndAcceptance(string? reason = null)
    {
        if (options.Diagnostics && acceptance.Active && reason != null)
            log.Information("[WAYFINDER] 接取剧情 {Quest} 结束，{Reason}", acceptance.Quest, reason);
        ForgetOffer();
        acceptance.End();
        dialog.Reset();
        cutscene.Reset();
    }

    private bool StartAccepted(long now, ushort area)
    {
        if (registeredStart.Quest == 0) return false;
        if (!options.StartOnAccept || BatchActive || MapActive || registeredStart.Owner != identity.ContentId ||
            SkipWeapon(registeredStart.Quest))
        {
            registeredStart = default;
            acceptance.CancelStart();
            return false;
        }
        if (nav.ManualMovement || !WayNavigation.InputAvailable) { HoldAcceptance(now); return true; }
        if(!acceptance.Active && CloseTaskWindows(now,registered:true)) return true;
        // Never start the journey in the middle of a reply, even if the
        // quest was registered before its last page was displayed.
        var free = !dialog.InEvent && !dialog.RecoveryWindow && !gui.GameUiHidden &&
            Unsafe(false) == null && dialog.ReadInput() == QuestInteraction.InputState.Clear &&
            nav.FreeForInteraction(now);
        if (!free || objects.LocalPlayer is not { } actor || actor.EntityId is 0 or 0xE0000000)
        {
            startReady = startMissing = 0;
            acceptance.TakeStart(now, false);
            return false;
        }
        var snapshot = reader.ReadJournal();
        if (snapshot.FirstOrDefault(q => q.Id == registeredStart.Quest) is not { } quest ||
            reader.ReadProgress(quest) == 0)
        {
            startReady = 0;
            acceptance.TakeStart(now, false);
            if (startMissing == 0) startMissing = now;
            if (now - startMissing >= 4000 && reader.Completed(registeredStart.Quest))
            {
                var completed = registeredStart;
                ResetAcceptance();
                return BeginFollow(completed.Owner, completed.Quest, now);
            }
            return false;
        }
        startMissing = 0;
        if (startReady == 0) startReady = now;
        // The watcher may have rebuilt its baseline during a loading screen.
        // The same character still has to own this exact registered ID.
        var id = acceptance.PendingStart == quest.Id ? acceptance.TakeStart(now, true) :
            now - startReady >= 150 ? quest.Id : 0;
        if (id == 0) return false;
        journal = snapshot;
        owner = actor.EntityId;
        zone = area;
        position = actor.Position;
        if (!Matches(quest)) filter = "";
        Select(id);
        StartChecked(RouteMode.Continuous);
        registeredStart = default;
        return true;
    }

    private void ObserveAcceptance(long now, bool observeOnly = false)
    {
        if (!options.WatchOffers || flags[ConditionFlag.LoggingOut] ||
            !client.IsLoggedIn && !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] ||
            registeredStart.Owner != 0 && identity.ContentId != 0 && identity.ContentId != registeredStart.Owner)
        {
            ResetAcceptance();
            return;
        }
        if (!options.StartOnAccept) registeredStart = default;
        if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType is 0 or > ushort.MaxValue)
        {
            HoldAcceptance(now);
            return;
        }
        if (now < nextAcceptance) return;
        nextAcceptance = now + 60;
        var area = (ushort)client.TerritoryType;
        if (objects.LocalPlayer is not { } player || identity.ContentId == 0 || player.IsDead ||
            player.IsCasting || Unsafe(true, allowMovie: true) != null)
        {
            HoldAcceptance(now);
            return;
        }

        // An unskippable (or deliberately watched) introduction is activity,
        // even before the game registers the quest. Do not grant skip rights.
        bool LiveMovie() => options.AutoHandleScenes && InMovie && acceptance.Active &&
            dialog.AcceptingQuest == acceptance.Quest &&
            (offerSession == null || !offerSession.Yielded && offerSession.Quest.Id == acceptance.Quest);
        var playback = QuestInteraction.Playback(true, options.AdvanceOnAccept, options.SkipOnAccept,
            options.Advance, options.SkipDialogue, options.SkipCutscenes);
        if (LiveMovie()) acceptance.Reading(now);
        else if (dialog.Accepting && playback.Reading)
            acceptance.Reading(dialog.LastProgress);
        var visible = dialog.VisibleOffer();
        var fresh = QuestReader.ObserveAcceptance(acceptance, identity.ContentId, area, now,
            options.StartOnAccept && !MapActive && !BatchActive, visible.Length > 0 || offerWindow && now - offerSeen <= 10000);
        if (fresh && offerSession is { } session && session.Quest.Id != acceptance.Quest)
        {
            session.Yield();
            EndAcceptance();
            return;
        }
        if (fresh && SkipWeapon(acceptance.Quest))
        {
            registeredStart=default;
            acceptance.CancelStart();
            EndAcceptance("已暂时排除发光武器任务。");
            return;
        }
        if (fresh && stoppedOffer == (identity.ContentId, acceptance.Quest))
        {
            stoppedOffer = default;
            acceptance.CancelStart();
            EndAcceptance();
            return;
        }
        if (fresh)
        {
#if JOURNAL
            WayJournal.Note("接取已确认", $"任务 {acceptance.Quest} 阶段 {acceptance.Stage}");
#endif
            startMissing = startReady = 0;
            registeredStart = acceptance.PendingStart == 0 ? default : (identity.ContentId, acceptance.PendingStart);
        }
        if (fresh && options.Diagnostics)
            log.Information("[WAYFINDER] 新接任务 {Quest} 阶段 {Stage}，登记后自动执行 {Start}，接取剧情 {Mode}。",
                acceptance.Quest, acceptance.Stage, acceptance.PendingStart != 0,
                options.SkipOnAccept ? "按跳过设置" : options.AdvanceOnAccept ? "正常翻页" : "手动");
        if (!options.HandleOffer)
        {
            if (acceptance.Active || dialog.Accepting) EndAcceptance();
            if (!observeOnly) StartAccepted(now, area);
            return;
        }
        if (fresh)
        {
            if (reader.Accepted(acceptance, area, player.Position) is not { } live)
            { EndAcceptance(); return; }
            var continued = dialog.CommitAcceptance(live.Quest);
            var matched = continued || acceptance.Matched(live.Quest.Name, now);
            ForgetOffer();
            if (!continued)
            {
                cutscene.Reset();
                dialog.BindAcceptance(live.Quest, live.Issuer, matched, now);
            }
            daily.Poll(now, options.CoordinateDaily, options.Diagnostics);
            if (options.Diagnostics)
                log.Information("[WAYFINDER] 接取剧情 {Quest}，接取窗匹配 {Offer}，现场对象 {Issuer}。",
                    live.Quest.Id, matched, live.Issuer.ObjectId != 0);
        }
        if (observeOnly || nav.ManualMovement) { HoldAcceptance(now); return; }
        if (!acceptance.Active && dialog.Accepting)
        {
            dialog.Reset();
            cutscene.Reset();
        }
        if (visible.Length != 0)
        {
            if (acceptance.Active && !acceptance.Introducing && !acceptance.ClosingOffer(now))
                EndAcceptance("已切换到下一次接取。");
            CaptureOffer(visible, now);
            return;
        }
        if (StartAccepted(now, area)) return;
        if (!acceptance.Active) ObserveIntroduction(area, player.Position, now);
        if (!acceptance.Active) return;
        if (!WayNavigation.InputAvailable) return;
        if (!dialog.Accepting) { EndAcceptance(); return; }
        if (InMovie || gui.GameUiHidden)
        {
            if (!options.AutoHandleScenes) { EndAcceptance(); return; }
            if (!InMovie && !cutscene.Active && !dialog.VisibleDialogue)
            {
                dialog.SuspendDialogue();
                return;
            }
        }
        if (dialog.AcceptanceBlocker() is { } blocked &&
            !(blocked == "SelectYesno" && options.SelectOptions && !InMovie && dialog.Accepting))
        {
            if (blocked == "JournalAccept" && (acceptance.Introducing || acceptance.ClosingOffer(now))) return;
            EndAcceptance(blocked);
            return;
        }
        // The final movie frame can also clear all event flags. Let Poll
        // report that exit and reset dialogue timers before the idle check.
        if (!(cutscene.Active && !InMovie) && !acceptance.Occupied(dialog.InEvent, now))
        {
            if (!acceptance.Active)
            {
                dialog.Reset();
                cutscene.Reset();
            }
            return;
        }
        // Allow the initial click to be released and settings to be changed.
        var input = dialog.ReadInput();
        if (input != QuestInteraction.InputState.Clear) return;
        var wasPlaying = cutscene.Active;
        var previousStatus = cutscene.Status;
        var movie = cutscene.Poll(acceptance.Quest, now, options.Diagnostics, playback.SkipMovie,
            liveAcceptance: LiveMovie());
        if (movie is CutsceneResult.Waiting or CutsceneResult.Dialog)
        {
            if (!wasPlaying)
                Note(playback.SkipMovie ? "接取剧情播放中，等待可跳过的片段或剧情结束。" :
                    "接取剧情按设置正常播放，结束后自动继续。");
            if (offerSession is { } offer && (!wasPlaying || previousStatus != cutscene.Status))
                mapStatus = $"接取剧情 · {offer.Quest.Name} · {cutscene.Status}";
        }
        if (movie == CutsceneResult.Waiting) return;
        if (movie == CutsceneResult.Blocked) { EndAcceptance(cutscene.Status); return; }
        if (movie == CutsceneResult.Ended)
        {
            dialog.ResumeAfterScene(now);
            if (offerSession is { } offer) mapStatus = $"核对接取进度 · {offer.Quest.Name}";
            Note("接取剧情已结束，正在核对对白和任务日志。");
            nextAcceptance = now + 250;
            return;
        }
        if (movie == CutsceneResult.None) dialog.ResumeDialogue(now);
        var outcome = Talk(now, movie == CutsceneResult.Dialog);
        if (outcome is DialogState.Finished or DialogState.NeedsUser) EndAcceptance(dialog.Status);
    }
}
