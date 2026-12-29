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
        // A manual click can dismiss Talk before the framework reads input.
        lifecycle.RegisterListener(AddonEvent.PreHide, "Talk", OnTalkClosed);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "Talk", OnTalkClosed);
        // Other plugins can close the offer before the next framework tick.
        lifecycle.RegisterListener(AddonEvent.PostSetup, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PostShow, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PreHide, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "JournalAccept", OnAcceptWindow);
    }

    private void OnTalkClosed(AddonEvent evt, AddonArgs args)
    {
        if (!disposed) dialog.TalkClosed(Environment.TickCount64);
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
        if (now - offerSeen > 10000 || dialog.ManualMovement())
        { ForgetOffer(); return; }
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
        if (!acceptance.Introduce(intro.Quest.Id, now)) { ForgetOffer(); return; }
        ForgetOffer();
        cutscene.Reset();
        dialog.BindAcceptance(intro.Quest, intro.Issuer, title.Length != 0, now);
        daily.Poll(now, options.CoordinateDaily, options.Diagnostics);
        if (options.Diagnostics)
            log.Information("[WAYFINDER] 接取剧情 {Quest} 在任务登记前开始，标题 {Title}，事件 {Event}，发放人 {Actor}。",
                intro.Quest.Id, title.Length != 0, native != 0, intro.Issuer.ObjectId != 0);
    }

    private void ResetAcceptance()
    {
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
        if (acceptance.PendingStart == 0 || !WayNavigation.InputAvailable) return false;
        if (dialog.ManualMovement())
        {
            acceptance.CancelStart();
            EndAcceptance("玩家移动或停止。");
            return true;
        }
        // Never start the journey in the middle of a reply, even if the
        // quest was registered before its last page was displayed.
        var free = !dialog.InEvent && !dialog.OpenDialogue && !gui.GameUiHidden && dialog.AcceptanceBlocker() == null &&
            Unsafe(false) == null && dialog.ReadInput() == QuestInteraction.InputState.Clear &&
            nav.FreeForInteraction(now);
        if (!free || objects.LocalPlayer is not { } actor || actor.EntityId is 0 or 0xE0000000)
        {
            acceptance.TakeStart(now, false);
            return false;
        }
        var snapshot = reader.ReadJournal();
        if (snapshot.FirstOrDefault(q => q.Id == acceptance.PendingStart) is not { } quest ||
            reader.ReadProgress(quest) == 0)
        {
            acceptance.Unavailable(now);
            return false;
        }
        var id = acceptance.TakeStart(now, true);
        if (id == 0) return false;
        journal = snapshot;
        owner = actor.EntityId;
        zone = area;
        position = actor.Position;
        if (!Matches(quest)) filter = "";
        Select(id);
        StartChecked(RouteMode.Continuous);
        return true;
    }

    private void ObserveAcceptance(long now)
    {
        if (!options.WatchOffers || !client.IsLoggedIn || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType is 0 or > ushort.MaxValue)
        {
            if (acceptance.Watching) ResetAcceptance();
            return;
        }
        if (now < nextAcceptance) return;
        nextAcceptance = now + 60;
        var area = (ushort)client.TerritoryType;
        if (objects.LocalPlayer is not { } player || identity.ContentId == 0)
        {
            if (acceptance.Watching) acceptance.Unavailable(now);
            return;
        }
        if (player.IsDead || player.IsCasting || Unsafe(true, allowMovie: true) != null)
        {
            if (acceptance.Watching) ResetAcceptance();
            return;
        }

        if (dialog.Accepting && options.AdvanceOnAccept && !options.SkipOnAccept)
            acceptance.Reading(InMovie && dialog.InEvent ? now : dialog.LastProgress);
        var visible = dialog.VisibleOffer();
        var fresh = QuestReader.ObserveAcceptance(acceptance, identity.ContentId, area, now,
            options.StartOnAccept && !MapActive && !BatchActive, visible.Length > 0 || offerWindow && now - offerSeen <= 10000);
        if (fresh && stoppedOffer == (identity.ContentId, acceptance.Quest))
        {
            stoppedOffer = default;
            acceptance.CancelStart();
            EndAcceptance();
            return;
        }
        if (fresh && options.Diagnostics)
            log.Information("[WAYFINDER] 新接任务 {Quest} 阶段 {Stage}，登记后自动执行 {Start}，接取剧情 {Mode}。",
                acceptance.Quest, acceptance.Stage, acceptance.PendingStart != 0,
                options.SkipOnAccept ? "按跳过设置" : options.AdvanceOnAccept ? "正常翻页" : "手动");
        if (!options.HandleOffer)
        {
            if (acceptance.Active || dialog.Accepting) EndAcceptance();
            StartAccepted(now, area);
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
        if (!dialog.Accepting || dialog.ManualMovement()) { EndAcceptance("玩家移动或停止。"); return; }
        if (InMovie || gui.GameUiHidden)
        {
            if (!options.AutoHandleScenes) { EndAcceptance(); return; }
            if (!InMovie && !cutscene.Active && !dialog.VisibleDialogue)
            {
                dialog.SuspendDialogue();
                return;
            }
        }
        if (dialog.AcceptanceBlocker() is { } blocked)
        {
            if (blocked == "JournalAccept" && (acceptance.Introducing || acceptance.ClosingOffer(now))) return;
            EndAcceptance(blocked);
            return;
        }
        if (!acceptance.Occupied(dialog.InEvent, now))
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
        if (input == QuestInteraction.InputState.Takeover && !acceptance.ClosingOffer(now))
        { EndAcceptance(); return; }
        if (input != QuestInteraction.InputState.Clear) return;
        var playback = QuestInteraction.Playback(true, options.AdvanceOnAccept, options.SkipOnAccept,
            options.Advance, options.SkipDialogue, options.SkipCutscenes);
        var movie = cutscene.Poll(acceptance.Quest, now, options.Diagnostics, playback.SkipMovie);
        if (movie == CutsceneResult.Waiting) return;
        if (movie == CutsceneResult.Blocked) { EndAcceptance(); return; }
        if (movie == CutsceneResult.Ended)
        {
            dialog.ResumeAfterScene(now);
            nextAcceptance = now + 250;
            return;
        }
        if (movie == CutsceneResult.None) dialog.ResumeDialogue(now);
        var outcome = Talk(now, movie == CutsceneResult.Dialog);
        if (outcome is DialogState.Finished or DialogState.NeedsUser) EndAcceptance(dialog.Status);
    }
}
