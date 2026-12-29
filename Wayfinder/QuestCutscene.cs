using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;

namespace Wayfinder;

internal enum CutsceneResult { None, Waiting, Dialog, Blocked, Ended }
internal enum MovieSource { Unknown, Native, Interaction, Conflict, ActiveRun }

// A skip callback is observed, never created. Its address is only an identity
// token between frames. The live pointer always comes from UIInputModule.
internal readonly record struct MovieKey(uint Quest, short Scene, uint Movie, nint Callback);

internal sealed class CutsceneGate
{
    internal const string Prompt = "要跳过这段过场动画吗？";
    internal MovieKey Key { get; private set; }
    internal bool Requested { get; private set; }
    internal bool Answered { get; private set; }
    internal bool Refused { get; private set; }
    internal bool Pending => Requested && !Answered && !Refused;
    private long since, questionAt;
    private uint dialog;
    private int choice;
    private (uint Quest, short Scene, uint Movie)? manual;

    // A live offer can contain a movie longer than the idle timeout. This
    // affects lifetime only, never Source, TrustedDialog or skip permission.
    internal static bool Expired(bool activeRun, long elapsed, bool liveAcceptance = false) =>
        !activeRun && !liveAcceptance && elapsed > 180000;

    internal static MovieSource Source(uint quest, uint first, uint second, bool interaction, bool activeRun = false)
    {
        static bool Other(uint id, uint expected) => id is > 0x10000 and < 0x20000 && id != expected;
        if (quest is <= 0x10000 or >= 0x20000 || Other(first, quest) || Other(second, quest))
            return MovieSource.Conflict;
        if (quest == first || quest == second) return MovieSource.Native;
        // Explicitly starting the selected quest supplies consent even when
        // both CN event slots are empty. It never supplies a native event ID.
        if (activeRun) return MovieSource.ActiveRun;
        return interaction ? MovieSource.Interaction : MovieSource.Unknown;
    }

    internal static bool Owns(uint quest, uint first, uint second)
        => Source(quest, first, second, false) == MovieSource.Native;

    // A verified interaction can request the game's skip prompt. It is not
    // permission to answer a story question or submit a reward window.
    internal static bool TrustedDialog(MovieSource source, bool reward)
        => !reward && source is MovieSource.Native or MovieSource.ActiveRun;

    internal static bool Permitted(MovieSource source, bool nativeOnly) =>
        source is MovieSource.Native or MovieSource.ActiveRun || !nativeOnly && source == MovieSource.Interaction;

    internal static bool SensitiveQuestion(string title, string first, string second) =>
        title.Contains("金币") || title.Contains("支付") || title.Contains("购买") || title.Contains("消耗") ||
        title.Contains("费用") || title.Contains("交换") || title.Contains("交付") ||
        (first.Trim(), second.Trim()) is ("是", "否") or ("否", "是") or ("确定", "取消") or ("取消", "确定");

    internal static int Yes(string prompt, string first, string second)
    {
        if (prompt.Trim() != Prompt) return -1;
        return (first.Trim(), second.Trim()) switch { ("是", "否") => 0, ("否", "是") => 1, _ => -1 };
    }

    internal bool ManualPrompt(string heading, bool skipEnabled) =>
        heading == "确定要跳过动画吗？" || heading == Prompt && (!Pending || !skipEnabled);

    internal void Reset()
    {
        Key = default;
        manual = null;
        Requested = Answered = Refused = false;
        dialog = 0;
        since = questionAt = 0;
        choice = -1;
    }

    internal bool TryRequest(MovieKey current, bool enabled, long now, bool defer = false)
    {
        if (!enabled || current.Callback == 0 || current.Quest is <= 0x10000 or >= 0x20000) return false;
        if (manual is { } prompt && prompt.Quest == current.Quest && prompt.Scene == current.Scene &&
            (prompt.Movie == 0 || current.Movie == 0 || prompt.Movie == current.Movie)) return false;
        if (Key != current)
        {
            if (Pending) return false;
            Reset();
            Key = current;
            since = now;
            return false;
        }
        if (Requested || now - since < (defer ? 1600 : 350)) return false;
        Requested = true;
        since = now;
        return true;
    }

    internal void Refuse()
    {
        if (Pending) Refused = true;
    }

    // The game can clear the callback while the player is answering. A
    // returning entry must not reopen the prompt if they chose to watch.
    internal void YieldPrompt(uint quest, short scene, uint movie)
    {
        manual = (quest, scene, movie);
        Refused = true;
    }

    internal void PromptClosed()
    {
        // A previously observed confirmation may have been answered manually
        // before our stability timer expired. Never answer a replacement.
        if (dialog != 0) Refuse();
    }

    internal void LostEntry()
    {
        // Require a fresh stability window, but never resubmit a request.
        if (!Requested && manual == null) Reset();
    }

    internal bool SameMovie(uint movie) => movie == 0 || Key.Movie == 0 || Key.Movie == movie;

    internal bool TimedOut(long now) => Pending && now - since > 3500;

    internal bool Match(uint quest, short scene, nint callback, uint agentId, uint visibleId, int index)
        => Pending && quest == Key.Quest && scene == Key.Scene &&
           callback == Key.Callback && callback != 0 && agentId != 0 && agentId == visibleId &&
           index is 0 or 1 && (dialog == 0 || dialog == agentId && choice == index);

    internal bool TryAnswer(uint quest, short scene, nint callback, uint agentId, uint visibleId, int index, long now)
    {
        if (TimedOut(now) || !Match(quest, scene, callback, agentId, visibleId, index)) return false;
        if (dialog == 0)
        {
            dialog = agentId;
            choice = index;
            questionAt = now;
            return false;
        }
        if (now - questionAt < 350) return false;
        Answered = true;
        return true;
    }
}

// Poll only for an active task interaction or a just-confirmed acceptance.
// The game alone decides if a callback is available and opens the dialog.
// Never send Escape, confirm SelectYesno or replace an existing selection.
internal sealed unsafe class QuestCutscene(IGameGui gui, ICondition flags, IPluginLog log)
{
    private readonly CutsceneGate gate = new();
    private readonly DailyDialogGate daily = new();
    private bool defer;
    internal Func<string, bool>? DailyEnabled { get; set; }
    internal Func<uint, long, bool>? OwnsInteraction { get; init; }
    internal bool TrustedDialog { get; private set; }
    internal bool Active => task != 0;
    private uint task;
    internal bool OwnsTransfer(uint quest) => task != 0 && task == quest &&
        reported is { } prior && CutsceneGate.Permitted(prior.Source, nativeOnly: false);
    private long started, next, answeredAt;
    private (MovieSource Source, bool Entry)? reported;
    private bool diagnostics;
    internal string Status { get; private set; } = "";

    internal void Reset()
    {
        gate.Reset();
        daily.Reset();
        defer = false;
        task = 0;
        started = next = answeredAt = 0;
        TrustedDialog = false;
        reported = null;
        Status = "";
    }

    private CutsceneResult Report(string reason, CutsceneResult state = CutsceneResult.Waiting)
    {
        if (Status != reason && diagnostics)
            log.Information("[WAYFINDER] 任务 {Quest} 过场 · {Status}", task, reason);
        Status = reason;
        return state;
    }

    private CutsceneResult Block(string reason) => Report(reason, CutsceneResult.Blocked);

    private CutsceneResult Dialog(MovieSource source, bool reward = false)
    {
        gate.LostEntry();
        TrustedDialog = CutsceneGate.TrustedDialog(source, reward);
        return CutsceneResult.Dialog;
    }

    internal static bool CurrentQuest(uint id, bool activeRun = false)
    {
        var fw = EventFramework.Instance();
        var source = CutsceneGate.Source(id, fw == null ? 0 : fw->EventState1.EventId.Id,
            fw == null ? 0 : fw->EventState2.EventId.Id, false, activeRun);
        return CutsceneGate.TrustedDialog(source, false);
    }

    private static uint MovieId()
    {
        var scheduler = ScheduleManagement.StaticAddressPointers.ppInstance != null ? ScheduleManagement.Instance() : null;
        return scheduler == null || scheduler->CutSceneController == null ? 0 : scheduler->CutSceneController->CutsceneId;
    }

    private AtkUnitBase* Find(string name)
    {
        var ui = gui.GetAddonByName(name);
        return ui.IsNull || !ui.IsVisible || ui.Name != name ? null : (AtkUnitBase*)ui.Address;
    }

    private static string Heading(AtkUnitBase* box)
    {
        var node = box->GetTextNodeById(2);
        if (node == null) return "";
        var text = node->NodeText.AsSpan();
        return text.Length is > 0 and <= 512 ? new ReadOnlySeStringSpan(text).ToString().Trim() : "";
    }

    private static int ReadChoice(AtkUnitBase* box, string heading)
    {
        var menu = &((AddonSelectString*)box)->PopupMenu.PopupMenu;
        if (menu->EntryCount != 2 || menu->List == null || menu->List->GetItemCount() != 2 ||
            menu->EntryNames == null || menu->EntryNames[0].Value == null || menu->EntryNames[1].Value == null) return -1;
        var index = CutsceneGate.Yes(heading,
            MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[0].Value).TextValue,
            MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[1].Value).TextValue);
        return index >= 0 && !menu->List->GetItemDisabledState(0) && !menu->List->GetItemDisabledState(1)
            ? index : -1;
    }

    private static bool SensitiveMenu(AtkUnitBase* box, string heading)
    {
        var menu = &((AddonSelectString*)box)->PopupMenu.PopupMenu;
        if (menu->EntryCount != 2) return CutsceneGate.SensitiveQuestion(heading, "", "");
        if (menu->List == null || menu->List->GetItemCount() != 2 || menu->EntryNames == null ||
            menu->EntryNames[0].Value == null || menu->EntryNames[1].Value == null) return true;
        return CutsceneGate.SensitiveQuestion(heading,
            MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[0].Value).TextValue,
            MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[1].Value).TextValue);
    }

    internal CutsceneResult Poll(uint quest, long now, bool diagnosticLog, bool skipEnabled = true,
        bool nativeOnly = false, bool activeRun = false, bool liveAcceptance = false)
    {
        diagnostics = diagnosticLog;
        if (!flags[ConditionFlag.WatchingCutscene] && !flags[ConditionFlag.WatchingCutscene78] &&
            !flags[ConditionFlag.OccupiedInCutSceneEvent])
        {
            if (task == 0) return CutsceneResult.None;
            Report("游戏已退出过场，等待任务界面恢复。");
            Reset();
            Status = "已退出过场，重新核对任务进度。";
            return CutsceneResult.Ended;
        }
        if (task == 0) { task = quest; started = now; }
        if (task != quest || quest is <= 0x10000 or >= 0x20000 ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] || flags[ConditionFlag.LoggingOut])
            return Block("过场期间角色或任务状态改变，已交还操作。");
        if (CutsceneGate.Expired(activeRun, now - started, liveAcceptance)) return Block("过场等待超时，已交还操作。");
        if (now < next) return CutsceneResult.Waiting;
        next = now + 100;

        var fw = EventFramework.Instance();
        uint first = fw == null ? 0 : fw->EventState1.EventId.Id;
        uint second = fw == null ? 0 : fw->EventState2.EventId.Id;
        // Observe the hand-off even while the native event slots are still
        // populated. The slots can clear before the skip entry becomes ready.
        var scene = fw == null ? (short)-1 : fw->Scene;
        var source = CutsceneGate.Source(quest, first, second,
            fw != null && OwnsInteraction?.Invoke(quest, now) == true, activeRun);
        var agent = AgentCutscene.Instance();
        var ui = UIModule.Instance();
        var input = ui == null ? null : ui->GetUIInputModule();
        var entry = input == null ? null : input->CutsceneSkipCallback;
        var canRequest = agent != null && AgentCutscene.MemberFunctionPointers.OpenSkipDialog != null && entry != null;
        var changed = reported != (source, canRequest);
        reported = (source, canRequest);
        if (diagnostics && changed)
        {
            log.Information("[WAYFINDER] 任务 {Quest} 过场归属 {Source}，事件 {First}/{Second}，场景 {Scene}，片段 {Movie}，原生跳过入口 {Entry}，自动跳过 {Enabled}。",
                quest, source, first, second, scene, MovieId(), canRequest, skipEnabled);
        }
        if (source == MovieSource.Conflict) return Block("检测到其他任务事件，未操作当前过场。");
        if (nativeOnly && !CutsceneGate.Permitted(source, nativeOnly))
            return Report("等待游戏核实所选任务的过场，未接管其他事件。");
        if (Find("SelectYesno") != null || Find("SelectOk") != null || Find("SelectYesNo") != null ||
            activeRun && (Find("Shop") != null || Find("Trade") != null || Find("InputNumeric") != null ||
                Find("SelectString2") != null || Find("SelectIconString2") != null))
        {
            gate.Refuse();
            return Report("等待当前确认窗口关闭，随后继续剧情。");
        }
        var modal = Find("Request") != null ? "Request" : Find("RequestItem") != null ? "RequestItem" :
            Find("JournalAccept") != null ? "JournalAccept" : null;
        if (modal != null)
        {
            gate.Refuse();
            return daily.Wait(modal, 0, now, DailyEnabled) ? Report("等待 Daily Routines 处理任务窗口。") :
                Report("等待当前任务窗口关闭，随后继续剧情。");
        }

        var box = Find("SelectString");
        var options = Find("CutSceneSelectString") != null || Find("SelectIconString") != null;
        var reward = Find("JournalResult") != null;
        if (box == null) gate.PromptClosed();
        if (!skipEnabled) gate.Refuse();
        CutsceneResult WaitPrompt()
        {
            gate.YieldPrompt(quest, scene, MovieId());
            return Report("等待手动处理过场提示，随后继续任务。");
        }
        if (gate.TimedOut(now))
        {
            if (box != null || agent != null && agent->SkipDialogAddonId != 0)
                return WaitPrompt();
            gate.Refuse();
            Report("未出现跳过提示，保留对白并等待自然播放。");
        }
        var pending = gate.Pending;
        if (reward)
        {
            if (box != null || options || pending || agent != null && agent->SkipDialogAddonId != 0)
                return Report("等待重叠窗口关闭，未提交任务结算。");
            return Dialog(source, true);
        }
        if (box != null)
        {
            if (!box->IsReady || box->RootNode == null || box->Alpha == 0 || box->UiFlagsHideCount != 0)
                return CutsceneResult.Waiting;
            var heading = Heading(box);
            if (gate.Answered && heading == CutsceneGate.Prompt && now - answeredAt < 1500)
                return CutsceneResult.Waiting;
            if (gate.ManualPrompt(heading, skipEnabled))
            {
                gate.YieldPrompt(quest, scene, MovieId());
                return daily.Wait("SkipPrompt", box->Id, now, DailyEnabled)
                    ? Report("已有跳过提示，等待 Daily Routines 处理，WAYFINDER 不代为确认。")
                    : Report("等待手动处理过场提示，随后继续任务。");
            }
            if (heading != CutsceneGate.Prompt && !pending && (agent == null || agent->SkipDialogAddonId == 0))
            {
                if (activeRun && (options || SensitiveMenu(box, heading)))
                    return Report("等待手动处理确认、消费或重叠窗口，随后继续任务。");
                return CutsceneGate.TrustedDialog(source, false) ? Dialog(source) : Report("等待手动选择未核实归属的剧情选项。");
            }
            if (!skipEnabled || !pending || agent == null || options ||
                !CutsceneGate.Permitted(source, nativeOnly) || !gate.SameMovie(MovieId()))
                return WaitPrompt();
            var callback = (nint)agent->SkipCallback;
            var index = ReadChoice(box, heading);
            if (!gate.Match(quest, scene, callback, agent->SkipDialogAddonId, box->Id, index))
            {
                if (diagnostics)
                    log.Information("[WAYFINDER] 任务 {Quest} 跳过核验未通过，场景一致 {Scene}，入口一致 {Entry}，原生窗口 {Expected}，当前窗口 {Visible}，标题一致 {Heading}，确认项 {Index}。",
                        quest, scene == gate.Key.Scene, callback == gate.Key.Callback, agent->SkipDialogAddonId,
                        box->Id, heading == CutsceneGate.Prompt, index);
                return WaitPrompt();
            }
            if (!gate.TryAnswer(quest, scene, callback, agent->SkipDialogAddonId, box->Id, index, now))
                return Report("已核实跳过提示，等待窗口稳定。");
            answeredAt = now;
            AtkValue value = new() { Type = AtkValueType.Int, Int = index };
            box->FireCallback(1, &value, true);
            return Report("已请求确认跳过一次，等待游戏退出过场。");
        }
        if (pending) return Report("已请求游戏显示跳过提示，等待确认窗口。");
        if (agent != null && agent->SkipDialogAddonId != 0) return Report("游戏正在处理过场窗口。");
        if (gate.Answered && now - answeredAt < 800) return CutsceneResult.Waiting;
        if (options)
            return CutsceneGate.TrustedDialog(source, false) ? Dialog(source) : Report("等待手动选择未核实归属的剧情选项。");
        if (skipEnabled && canRequest && CutsceneGate.Permitted(source, nativeOnly))
        {
            var key = new MovieKey(quest, scene, MovieId(), (nint)entry);
            if (gate.Key != key) defer = DailyEnabled?.Invoke("AutoCutsceneSkip") == true;
            if (gate.TryRequest(key, true, now, defer))
            {
                if (!agent->OpenSkipDialog(entry))
                {
                    gate.Refuse();
                    return Report("游戏未接受跳过请求，保留剧情对白，等待自然播放。");
                }
                return Report("已请求游戏显示跳过提示，等待确认窗口。");
            }
            if (!gate.Answered && !gate.Refused) return Report(defer ?
                "等待 Daily Routines 跳过当前过场，未推进时将复核游戏入口。" : "已发现游戏提供的跳过入口，等待过场稳定。");
        }
        else gate.LostEntry();
        // Cutscene subtitles share the ordinary Talk addon. Let the game
        // time them, even when rapid dialogue is enabled outside the movie.
        if (Find("Talk") != null) return Report("过场对白由游戏自动播放，等待剧情选项或过场结束。");
        if (source == MovieSource.Unknown) return Report("等待核实过场归属，保留任务对白和结算检查。");
        return Report(skipEnabled ? "等待可跳过片段或剧情自然结束。" : "已关闭自动跳过，等待剧情对白或过场结束。");
    }
}
