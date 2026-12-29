using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly AcceptanceWatch acceptance = new();
    private long nextAcceptance;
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

    private bool OptionsBusy => disposed || framework.IsFrameworkUnloading || run.Active || acceptance.Active;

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
        if (mask == 8) ResetAcceptance();
        return true;
    }

    private void WatchAcceptance()
    {
        // Other plugins can close the offer before the next framework tick.
        lifecycle.RegisterListener(AddonEvent.PostSetup, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PostShow, "JournalAccept", OnAcceptWindow);
        lifecycle.RegisterListener(AddonEvent.PreHide, "JournalAccept", OnAcceptWindow);
    }

    private void OnAcceptWindow(AddonEvent evt, AddonArgs args)
    {
        if (disposed || run.Active || !options.SkipOnAccept || !acceptance.Watching) return;
        // Observe the displayed title only. Never inspect or press a button.
        var live = gui.GetAddonByName("JournalAccept");
        if (!live.IsNull && live.Address == args.Addon.Address)
            acceptance.Offer(QuestInteraction.OfferTitle(live.Address), Environment.TickCount64);
    }

    private void ResetAcceptance()
    {
        if (dialog.Accepting)
        {
            dialog.Reset();
            cutscene.Reset();
        }
        acceptance.Reset();
        nextAcceptance = 0;
    }

    private void EndAcceptance()
    {
        acceptance.End();
        dialog.Reset();
        cutscene.Reset();
    }

    private void ObserveAcceptance(long now)
    {
        if (!options.SkipOnAccept || !client.IsLoggedIn || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType is 0 or > ushort.MaxValue)
        {
            if (acceptance.Watching) ResetAcceptance();
            return;
        }
        if (now < nextAcceptance) return;
        nextAcceptance = now + 60;
        var area = (ushort)client.TerritoryType;
        if (objects.LocalPlayer is not { IsDead: false } player || player.IsCasting ||
            Unsafe(true, allowMovie: true) != null)
        {
            if (acceptance.Watching) ResetAcceptance();
            return;
        }

        if (QuestReader.ObserveAcceptance(acceptance, identity.ContentId, area, now))
        {
            if (reader.Accepted(acceptance, area, player.Position) is not { } live)
            { EndAcceptance(); return; }
            var matched = acceptance.Matched(live.Quest.Name, now);
            cutscene.Reset();
            dialog.BindAcceptance(live.Quest, live.Issuer, matched, now);
            daily.Poll(now, options.CoordinateDaily, options.Diagnostics);
            if (options.Diagnostics)
                log.Information("[WAYFINDER] 新接任务 {Quest} 阶段 {Stage}，接取窗匹配 {Offer}，现场对象 {Issuer}。仅核对本次剧情。",
                    live.Quest.Id, live.Quest.Sequence, matched, live.Issuer.ObjectId != 0);
        }
        if (!acceptance.Active)
        {
            if (dialog.Accepting) EndAcceptance();
            return;
        }
        if (!WayNavigation.InputAvailable) return;
        if (!dialog.Accepting || WayNavigation.ManualMovement()) { EndAcceptance(); return; }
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
            if (blocked == "JournalAccept" && acceptance.ClosingOffer(now)) return;
            EndAcceptance();
            return;
        }
        if (!acceptance.Occupied(dialog.InEvent, now))
        {
            if (!acceptance.Active) EndAcceptance();
            return;
        }
        // Allow the initial click to be released and settings to be changed.
        var input = dialog.ReadInput();
        if (input == QuestInteraction.InputState.Takeover && !acceptance.ClosingOffer(now))
        { EndAcceptance(); return; }
        if (input != QuestInteraction.InputState.Clear) return;
        var movie = cutscene.Poll(acceptance.Quest, now, options.Diagnostics, options.SkipCutscenes);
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
        if (outcome is DialogState.Finished or DialogState.NeedsUser) EndAcceptance();
    }
}
