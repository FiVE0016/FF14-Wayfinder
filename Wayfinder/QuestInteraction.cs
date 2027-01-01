using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Memory;
using Lumina.Excel;
using Lumina.Text.Expressions;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using QuestRow = Lumina.Excel.Sheets.Quest;

namespace Wayfinder;

// A short-lived lease on one interaction. All native objects and UI nodes are
// resolved again on the game thread. A passive introduction binds only
// the originating offer and never grants ordinary quest execution.
internal sealed unsafe partial class QuestInteraction(IGameGui gui, IObjectTable objects, IPluginLog log)
{
    private static readonly string[] Protected =
    [
        "SelectYesno", "SelectOk", "SelectYesNo", "Request", "RequestItem", "InputString", "InputNumeric",
        "JournalAccept", "Shop", "SelectString2", "SelectIconString2",
        "ShopExchangeCurrency", "ShopExchangeItem", "InclusionShop", "CurrencyExchange",
        "ContentsFinderConfirm", "HousingSelectBlock", "RetainerList", "TripleTriad", "Trade",
    ];

    private QuestEntry? active;
    private Objective? selected;
    private long started, changed, submitted, closed;
    private int pages;
    private long unverified, npcRequestAt, nextMenuBack;
    private (string Name, int Hash)? openedTitle;
    private Proof verified;
    private HashSet<string>? script;
    private bool seen, completeSent, requestSent, gateSent, responded;
    private float confirmedRange;
    internal bool Submitted => requestSent || completeSent || gateSent;
    internal bool Observed => responded || seen || pages != 0 || completeSent || requestSent || gateSent;
    // Poll can release the session before the caller writes its diagnostic.
    // These snapshots are not submission guards for the next interaction.
    internal bool OutcomeObserved { get; private set; }
    internal bool OutcomeSubmitted { get; private set; }
    private bool deliveryMenu;
    private (uint Player, uint Quest, byte Stage, uint Npc, ushort Area, long At)? retryDelivery;
    private long lastProblemAt;
    private int? lastProblem;
    private RewardPage? rewardChoice;
    internal Func<QuestRewards.Policy>? RewardPreference { get; init; }
    internal Func<bool>? HandInAlreadySent { get; init; }
    internal bool OptionalRewardOpen { get; private set; }
    internal bool RequestSent => requestSent;
    private readonly HashSet<int> menus = [];
    private QuestAnswers? answers;
    private (uint Player, uint Quest, byte Sequence, ushort Area, uint Target, ulong Object, QuestAnswers.Rejection Answer)? wrong;
    internal void ForgetQuiz()
    {
        wrong = null;
        answers?.ClearAttempt();
    }

    private void ObserveAnswer(QuestEntry quest, Objective goal, AddonTalk* box, Proof proof, long now)
    {
        if (answers is not { AwaitingFeedback: true } || box == null) return;
        var first = NodeText(box->AtkTextNode220);
        var second = NodeText(box->AtkTextNode228);
        if (proof == Proof.Journey && (goal.Name.Length == 0 ||
            first != goal.Name.Trim() && second != goal.Name.Trim())) return;
        answers.Feedback(first, second, now);
        if (answers.Rejected is not { } rejection) { wrong = null; return; }
        if (!Accepting && goal.DataId != 0 && goal.ObjectId != 0 && objects.LocalPlayer is { EntityId: > 0 } me)
            wrong = (me.EntityId, quest.Id, quest.Sequence, goal.Territory, goal.DataId, goal.ObjectId, rejection);
    }
    private int questionRow = -1;
    private bool changedQuestioner;
    private QuestDialogue? dialogue;
    private MovieLink? movie;
    private bool resumed;
    internal bool Accepting { get; private set; }
    internal uint AcceptingQuest => Accepting ? active?.Id ?? 0 : 0;
    private bool introduction;
    private (int Hash, string First, string Second)? observedTalk;
    private long observedAt, storyAt, storyPageAt;
    private (string Name, int Hash)? candidate, last;
    internal Func<bool>? Diagnostics { get; init; }
    internal Func<int>? ReadingSpeed { get; init; }
    internal bool ReadingPage { get; private set; }
    private (int Hash, int Characters)? measuredPage;
    private OfferReading offerReading;
    internal IDataManager? Data { get; init; }
    internal ICondition? Conditions { get; init; }
    internal long LastSubmit => submitted;
    internal long LastProgress => Math.Max(submitted, observedAt);
    internal string Status { get; private set; } = "等待任务交互。";

    internal void Reset()
    {
        OutcomeObserved = OutcomeSubmitted = deliveryMenu = false;
        ReadingPage = false;
        measuredPage = null;
        offerReading = default;
        waitingForDialogue = false;
        active = null;
        selected = null;
        started = changed = submitted = closed = 0;
        candidate = last = null;
        seen = completeSent = requestSent = gateSent = responded = false;
        confirmedRange = 0;
        rewardChoice = null;
        OptionalRewardOpen = false;
        fill = default;
        fillSince = 0;
        cancellingEmpty = false;
        requestSnapshot = null;
        filledAfterReturn = false;
        menus.Clear();
        questionRow = -1;
        changedQuestioner = false;
        answers = null;
        dialogue = null;
        movie = null;
        resumed = Accepting = introduction = false;
        observedTalk = null;
        observedAt = storyAt = storyPageAt = 0;
        pages = 0;
        verified = Proof.None;
        unverified = npcRequestAt = nextMenuBack = 0;
        openedTitle = null;
        script = null;
        Status = "等待任务交互。";
    }

    private bool Refuse(string reason)
    {
        var observed = Observed;
        var sent = Submitted;
        Reset();
        OutcomeObserved = observed;
        OutcomeSubmitted = sent;
        Status = reason;
        return false;
    }

    private void Problem(QuestEntry quest, Objective goal, string reason, long now)
    {
        var key = HashCode.Combine(quest.Id, quest.Sequence, goal.DataId, reason);
        if (lastProblem == key && now - lastProblemAt is >= 0 and < 10000) return;
        lastProblem = key;
        lastProblemAt = now;
        var fw = EventFramework.Instance();
        var events = fw != null ? $"{fw->EventState1.EventId.Id}/{fw->EventState2.EventId.Id}" : "未就绪";
        var detail = $"任务 {quest.Id} 阶段 {quest.Sequence} 目标 {goal.DataId} 类别 {goal.Kind} " +
            $"交互距离 {confirmedRange:F2} 事件 {events} " +
            $"窗口 {last?.Name ?? candidate?.Name ?? "无"} 依据 {verified} 事件占用 {InEvent} " +
            $"已观察 {Observed} 页 {pages} 物品提交 {requestSent} 奖励提交 {completeSent} " +
            $"交互耗时 {(started > 0 ? Math.Max(0, now - started) : 0)} 毫秒 · {reason}";
        if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 交互未推进 {Detail}", detail);
#if JOURNAL
        WayJournal.Note("交互未推进", detail, true);
#endif
    }

    private DialogState End(string reason, bool blocked)
    {
        if (blocked && active is { } quest && selected is { } goal)
            Problem(quest, goal, reason, Environment.TickCount64);
        Refuse(reason);
        return blocked ? DialogState.NeedsUser : DialogState.Finished;
    }

    // Keep the binding and one-shot submission guards while the player or
    // another plugin handles this window. A fresh window still needs proof.
    private DialogState WaitForWindow(long now, string reason, bool preserveCandidate = false)
    {
        if (!Accepting) observedAt = now;
        return WaitForEvidence(reason, preserveCandidate);
    }

    internal DialogState WaitForEvidence(string reason, bool preserveCandidate = false)
    {
        seen = responded = true;
        closed = 0;
        if (!preserveCandidate) candidate = null;
        Status = reason;
        return DialogState.Waiting;
    }

    internal enum InputState { Clear, Wait }

    private const MouseButtonFlags Clicks = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
    private readonly InputGate inputGate = new();

    internal sealed class InputGate
    {
        private uint? frame, capture;
        private MouseButtonFlags capturedButtons;
        internal bool CapturedClick { get; private set; }
        internal InputState State { get; private set; }
        internal bool Sampled(uint number) => frame == number;
        internal InputState Unavailable()
        {
            frame = capture = null;
            capturedButtons = 0;
            CapturedClick = false;
            return State = InputState.Wait;
        }
        internal void Capture(uint number, bool claimed) => capture = claimed ? number : null;

        internal InputState Read(uint number, bool command, bool available, MouseButtonFlags down,
            MouseButtonFlags pressed, MouseButtonFlags released)
        {
            if (Sampled(number)) return State;
            if (frame is not { } previous || unchecked(number - previous) != 1) capturedButtons = 0;
            frame = number;
            CapturedClick = false;
            // The raw and filtered cursors can disagree on the release frame.
            // A release cancels a stale hold, but not a fresh down event.
            down = ((down & ~released) | pressed) & Clicks;
            // Preserve the origin of a press when its ImGui window disappears
            // underneath the mouse. A fresh press must establish its own origin.
            capturedButtons &= down & ~pressed;
            // A click or confirm is never a request to stop the task. Wait
            // for release and inspect the resulting page before acting again.
            if (!available || command) return State = InputState.Wait;
            if (down == 0)
                return State = (released & Clicks) != 0 ? InputState.Wait : InputState.Clear;
            // Framework updates and rendering may be a frame apart.
            if (capture is { } at && unchecked(number - at) <= 1) capturedButtons |= down;
            CapturedClick = (down & ~capturedButtons) == 0;
            return State = InputState.Wait;
        }
    }

    internal void CaptureMouse(bool claimed)
    {
        if (!claimed) { inputGate.Capture(0, false); return; }
        var game = ClientFramework.Instance();
        if (game != null) inputGate.Capture(game->FrameCounter, true);
    }

    internal bool CapturedClick => ReadInput() == InputState.Wait && inputGate.CapturedClick;

    internal InputState ReadInput()
    {
        var game = ClientFramework.Instance();
        if (game == null) return inputGate.Unavailable();
        var frame = game->FrameCounter;
        if (inputGate.Sampled(frame)) return inputGate.State;
        var input = UIInputData.Instance();
        if (input == null) return inputGate.Read(frame, false, false, 0, 0, 0);
        var command = input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_OK) ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.OK) ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_CANCEL) ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.CANCEL);
        var escape = input->IsInputIdDownIgnoreGamepadModifier(InputId.ESC);
        var jump = input->IsInputIdDownIgnoreGamepadModifier(InputId.JUMP);
        var cursor = input->CursorInputs;
        var filtered = input->UIFilteredCursorInputs;
        var raw = game->CursorInputs;
        var held = cursor.MouseButtonHeldFlags | filtered.MouseButtonHeldFlags | raw.MouseButtonHeldFlags;
        var pressed = cursor.MouseButtonPressedFlags | filtered.MouseButtonPressedFlags | raw.MouseButtonPressedFlags;
        var released = cursor.MouseButtonReleasedFlags | filtered.MouseButtonReleasedFlags | raw.MouseButtonReleasedFlags;
        if (rewardChoice is { } page && (command || ((pressed | released) & MouseButtonFlags.LBUTTON) != 0))
            page.InputAt = Environment.TickCount64;
        return inputGate.Read(frame, command || escape || jump, true, held, pressed, released);
    }

    // Ferry transfers retain their existing, broader manual-payment guard.
    internal static bool ManualInput()
    {
        var input = UIInputData.Instance();
        if (input == null) return true;
        const MouseButtonFlags mouse = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        return (input->CursorInputs.MouseButtonHeldFlags & mouse) != 0 ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_OK);
    }

    private bool UnsafeScene(bool cinematic = false, bool allowHidden = false) =>
        (!cinematic && gui.GameUiHidden && !(allowHidden && VisibleDialogue)) || Conditions is { } c &&
        (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51] || c[ConditionFlag.LoggingOut] ||
         !cinematic && (c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78] ||
         c[ConditionFlag.OccupiedInCutSceneEvent]) || c[ConditionFlag.InCombat]);

    private AtkUnitBase* Find(string name)
    {
        var ui = gui.GetAddonByName(name);
        return ui.IsNull || !ui.IsVisible || ui.Name != name ? null : (AtkUnitBase*)ui.Address;
    }

    private static bool ReadyDialogue(AtkUnitBase* unit) =>
        unit != null && unit->IsReady && unit->UiFlagsHideCount == 0 && unit->Alpha != 0 &&
        unit->RootNode != null && unit->RootNode->IsVisible();

    // The HUD may be hidden while the game still displays a quest dialogue.
    // This exception is never a grant to start an interaction or submit items.
    internal bool VisibleDialogue => Active && InEvent && Find("JournalResult") == null &&
        Find("CutSceneSelectString") == null && (StoryWindow || Blocker() == null &&
        (ReadyDialogue(Find("Talk")) || ReadyDialogue(Find("SelectString")) || ReadyDialogue(Find("SelectIconString"))));

    private bool StoryWindow => ReadyDialogue(Find("SelectYesno")) &&
        Find("JournalResult") == null && Find("SelectString") == null && Find("SelectIconString") == null &&
        Find("CutSceneSelectString") == null && Find("Talk") == null &&
        !Protected.Any(name => name != "SelectYesno" && Find(name) != null);

    // Reattach only when the game names the same quest. The active dialogue
    // path below can additionally follow verified lines when both IDs are zero.
    internal bool OpenConfirmation(uint quest) => InEvent && quest is > 0x10000 and <= 0x1FFFF &&
        StoryWindow && (active?.Id == quest || OfferEvent() == quest);

    internal bool OpenDialogue => InEvent && Blocker(skipRequest: true) == null &&
        (ReadyDialogue(Find("Talk")) || ReadyDialogue(Find("SelectString")) ||
         ReadyDialogue(Find("SelectIconString")) || ReadyDialogue(Find("CutSceneSelectString")) ||
         ReadyDialogue(Find("JournalResult")) || ReadyDialogue(Find("Request")));

    // A visible addon can still own input while fading or between event
    // flags. Recovery must not redispatch the underlying NPC interaction.
    internal bool RecoveryWindow => Find("Talk") != null || NonTalkWindow;

    // Talk is also used for movie subtitles and can outlive the menu above
    // it. Only a ready ordinary page can be rebound by the journey owner.
    internal bool ResumeTalk => ReadyDialogue(Find("Talk")) && !NonTalkWindow &&
        Conditions is { } c && !c[ConditionFlag.WatchingCutscene] && !c[ConditionFlag.WatchingCutscene78] &&
        !c[ConditionFlag.OccupiedInCutSceneEvent];

    private bool NonTalkWindow => Blocker() != null ||
        Find("SelectString") != null || Find("SelectIconString") != null ||
        Find("CutSceneSelectString") != null || Find("JournalResult") != null;

    private string? Blocker(bool skipRequest = false)
    {
        foreach (var name in Protected)
            if ((!skipRequest || name != "Request") && Find(name) != null) return name;
        return null;
    }

    private static bool Current(QuestEntry quest)
    {
        if (quest.Id is <= 0x10000 or > 0x1FFFF || quest.Sequence == 0) return false;
        var journal = QuestManager.Instance();
        if (journal == null) return false;
        foreach (ref readonly var item in journal->NormalQuests)
            if (item.QuestId == (ushort)quest.Id) return item.Sequence == quest.Sequence;
        return false;
    }

    internal static bool Eligible(GoalKind kind, int confidence, ObjectKind type, float range, bool? native = null) =>
        confidence is >= 80 and <= 100 && float.IsFinite(range) && range >= 0 && (native ?? range <= 3.5f) &&
        ((kind is GoalKind.Talk or GoalKind.TurnIn && type == ObjectKind.EventNpc) ||
         (kind == GoalKind.Interact && type == ObjectKind.EventObj));

    internal static bool Eligible(Objective goal, ObjectKind type, float distance, bool? native = null)
    {
        if (goal.EventItemId == 0) return Eligible(goal.Kind, goal.Confidence, type, distance, native);
        if (goal.EventItemId is < 2000000 or >= 3000000) return false;
        // A task item targets the live actor directly. A normal scenery click
        // must never be substituted for using an item on a quest NPC.
        return goal.Kind == GoalKind.Interact && goal.Confidence is >= 80 and <= 100 &&
            distance is >= 0 and <= 3.5f && (Objective.UsesNpc(goal.DataId, goal.EventItemId)
                ? type == ObjectKind.EventNpc
                : goal.DataId is >= 2000000 and < 3000000 && type == ObjectKind.EventObj);
    }

    internal Func<Vector3,Vector3,bool>? GroundSight { get; init; }

    internal bool CanReach(Objective goal) => goal.GroundTarget
        ? objects.LocalPlayer is { IsDead: false } player && GroundRange(goal, player.Position, GroundSight)
        : ResolveTarget(goal, out _, out _);
    internal bool ReachDistance(Objective goal, out float distance) => ResolveTarget(goal, out _, out distance);

    // Resolve on the framework thread on every check, including immediately
    // before interaction. The silent type-1 query never clicks or selects.
    private bool ResolveTarget(Objective goal, out GameObject* target, out float distance)
    {
        target = null;
        distance = 0;
        if (goal.Territory == 0 || goal.ObjectId is 0 or 0xE0000000 or ulong.MaxValue || goal.DataId == 0 ||
            objects.LocalPlayer is not { } me || me.Address == 0 || me.IsDead || me.IsCasting ||
            objects.SearchById(goal.ObjectId) is not { } obj || obj.Address == 0 ||
            obj.GameObjectId != goal.ObjectId || obj.BaseId != goal.DataId || !obj.IsTargetable ||
            !Eligible(goal, obj.ObjectKind, 0)) return false;
        var native = (GameObject*)obj.Address;
        distance = Vector3.Distance(me.Position, obj.Position);
        if (!float.IsFinite(distance) || native->GetGameObjectId().Id != goal.ObjectId ||
            !native->GetIsTargetable()) return false;
        var events = EventFramework.Instance();
        bool? allowed = goal.EventItemId == 0 && events != null && EventFramework.MemberFunctionPointers.CheckInteractRange != null
            ? events->CheckInteractRange((GameObject*)me.Address, native, 1, false) : null;
        // Key items have their own action range. Type-1 checks test plain
        // right-click interaction and can reject a location intended for an item.
        if (!Eligible(goal, obj.ObjectKind, distance, allowed)) return false;
        target = native;
        return true;
    }

    internal static bool JournalHasRoom()
    {
        var manager = QuestManager.Instance();
        if (manager == null) return false;
        foreach (ref readonly var slot in manager->NormalQuests)
            if (slot.QuestId == 0) return true;
        return false;
    }

    // Used by map batches and verified quest continuations.
    // An ordinary acceptance watcher never requests a quest on its own.
    internal bool RequestOffer(CatalogQuest entry, Objective issuer)
    {
        if (Active || InEvent || OpenDialogue || UnsafeScene() || Blocker() != null || OtherQuest(entry.Id) ||
            ReadInput() != InputState.Clear || entry.Issuer != issuer.DataId || !JournalHasRoom() ||
            !ResolveTarget(issuer, out var native, out _)) return false;
        var target = TargetSystem.Instance();
        if (target == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null) return false;
        target->InteractWithObject(native, false);
        return true;
    }

    // An issuer may open a Talk page long after the interaction request.
    // Count only time on this page and retain its start when the speed changes.
    internal struct OfferReading
    {
        private OfferSession? session;
        private int hash;
        private long since;

        internal bool Ready(OfferSession step, int page, long now, int delay)
        {
            if (session != step || hash != page)
            {
                session = step;
                hash = page;
                since = now;
            }
            return now - since >= delay;
        }
    }

    internal OfferAction OfferStep(OfferSession step, long now, bool advance, bool rapid)
    {
        if (UnsafeScene() || ReadInput() != InputState.Clear || step.Submitted) return step.Wait("等待输入释放");
        var quest = step.Quest;
        var native = OfferEvent();
        if (native != 0 && native != quest.Id) return step.Wait("事件任务已变化", conflict: true);
        if (objects.LocalPlayer is not { } actor || Vector3.DistanceSquared(actor.Position, step.Issuer.Position) > 64 ||
            objects.SearchById(step.Issuer.ObjectId) is { } obj && obj.BaseId != quest.Issuer)
            return step.Wait("发放人或距离变化", conflict: true);
        var block = AcceptanceBlocker();
        if (block is not (null or "JournalAccept")) return step.Wait("其他交互窗口", block, conflict: true);
        var window = Find("JournalAccept");
        if (window != null)
        {
            const string kind = "JournalAccept";
            if (!ReadyDialogue(window)) return step.Wait("接取窗口未就绪", kind);
            var offer = (AddonJournalAccept*)window;
            var title = NodeText(offer->QuestTitleText);
            if (title.Length == 0) return step.Wait("标题未就绪", kind);
            if (!step.Matches(title, native)) return step.Wait("接取标题不符", kind, conflict: true);
            var key = HashCode.Combine(window->Id, title);
            if (!JournalHasRoom()) return step.Wait("任务日志已满", kind);
            if (!step.Ready("offer", key, now)) return step.Wait("等待接取窗稳定", kind);
            if (!PressButton(window, offer->AcceptButton)) return step.Wait("接受按钮未就绪", kind);
            step.Wait("已提交，等待登记", kind);
            return step.Sent(OfferAction.Accepted, key, now);
        }
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        if (icon != null || text != null)
        {
            if (icon != null && text != null || Find("CutSceneSelectString") != null)
                return step.Wait("多个选择窗口重叠", "SelectString", conflict: true);
            return ChooseOffer(step, now, icon != null ? icon : text, icon != null);
        }
        if (!InEvent) return step.Wait("未出现接取窗口");
        var box = Find("Talk");
        if (!ReadyDialogue(box)) return step.Wait("等待对话或菜单", box == null ? "无" : "Talk");
        if (!AutoPage(false, rapid, advance)) return step.Wait("按设置保留对白", "Talk", reading: true);
        var talk = (AddonTalk*)box;
        var speaker = NodeText(talk->AtkTextNode220);
        var body = NodeText(talk->AtkTextNode228);
        if (step.Issuer.Name.Length == 0 || speaker != step.Issuer.Name && body != step.Issuer.Name)
            return step.Wait("说话人与发放人不符", "Talk");
        var page = PageHash(talk);
        if (page == 0) return step.Wait("等待对白内容", "Talk");
        var stable = step.Ready("talk", page, now);
        if (!rapid && !offerReading.Ready(step, page, now,
            PageDelay(page, speaker == step.Issuer.Name ? talk->AtkTextNode228 : talk->AtkTextNode220)))
            return step.Wait("阅读对白", "Talk", reading: true);
        if (!stable) return step.Wait("等待对白更新", "Talk");
        step.Wait("推进发放人对白", "Talk");
        return Advance(box, page) ? step.Sent(OfferAction.Advanced, page, now) : OfferAction.Waiting;
    }

    internal static bool VerifiedItemTarget(Objective goal, byte sequence, int count) =>
        sequence is > 0 and < 255 && count > 0 && goal.Kind == GoalKind.Interact && goal.Confidence is >= 80 and <= 100 &&
        (!goal.AllRequired || goal.ProgressVerified) &&
        goal.EventItemId is >= 2000000 and < 3000000 && goal.DataId is >= 1000000 and < 3000000 &&
        (goal.GroundTarget ? goal.GroundUse!.Stage == sequence :
            goal.GroundUse == null && goal.ObjectId is not (0 or 0xE0000000 or ulong.MaxValue)) && goal.GateTo == 0;

    // A delayed request must still refer to one live, uncompleted instance in
    // the fresh task list. Neither a respawn nor a same-name actor may replace it.
    internal static bool PendingItem(Objective requested, Objective[] current) =>
        requested.EventItemId != 0 && (requested.GroundTarget ||
            requested.GroundUse == null && requested.ObjectId is not (0 or 0xE0000000 or ulong.MaxValue)) &&
        current.Count(g => g.DataId == requested.DataId) == 1 &&
        current.Any(g => Expedition.Same(requested, g) && g.ObjectId == requested.ObjectId &&
            (requested.GroundUse == null || g.GroundTarget && g.Marker == requested.Marker) &&
            g.RewardItemId == requested.RewardItemId && g.AllRequired == requested.AllRequired &&
            (!g.AllRequired || g.ProgressVerified) &&
            g.Confidence is >= 80 and <= 100 && g.GateTo == 0);

    internal static bool GroundRange(Objective goal, Vector3 player, Func<Vector3,Vector3,bool>? sight = null)
    {
        if (!goal.GroundTarget || !Expedition.Valid(player) || Math.Abs(player.Y - goal.Position.Y) > 2)
            return false;
        float distance = Vector3.Distance(player, goal.Position);
        float range = goal.GroundUse!.Range;
        // Keep the existing close-range path. For a cast from farther out
        // allow a little motion before the navigator releases control.
        return distance <= range && (distance <= 3.5f ||
            distance <= range - .4f && sight?.Invoke(player, goal.Position) == true);
    }

    private bool UseQuestItem(QuestEntry quest, Objective goal)
    {
        var bag = InventoryManager.Instance();
        var actions = ActionManager.Instance();
        if (bag == null || actions == null || ActionManager.MemberFunctionPointers.GetActionStatus == null ||
            ActionManager.MemberFunctionPointers.UseAction == null || actions->ActionQueued ||
            actions->AreaTargetingActionId != 0 || actions->AnimationLock > 0)
            return Refuse("等待已有动作结束，再核对任务道具。");
        if (!VerifiedItemTarget(goal, quest.Sequence, bag->GetItemCountInContainer(goal.EventItemId, InventoryType.KeyItems)))
            return Refuse("未在任务道具栏确认当前步骤所需的道具，稍后复核。");
        if (goal.GroundUse is { } area)
        {
            if (ActionManager.MemberFunctionPointers.UseActionLocation == null ||
                area.Quest != quest.Id || area.Stage != quest.Sequence || !Current(quest) ||
                objects.LocalPlayer is not { IsDead: false, IsCasting: false } player ||
                !GroundRange(goal, player.Position, GroundSight)) return Refuse("任务道具的落点或阶段变化，重新核对。");
            var status = actions->GetActionStatus(ActionType.EventItem, goal.EventItemId);
            if (status != 0) return Refuse($"对地任务道具暂不可用，游戏状态码 {status}。");
            var point = area.Point;
#if JOURNAL
            using var scope = PluginActionScope.Enter((uint)ActionType.EventItem, goal.EventItemId);
#endif
            if (!actions->UseActionLocation(ActionType.EventItem, goal.EventItemId, location: &point))
                return Refuse("游戏未接受对地任务道具请求，将复核站位和进度。");
            Status = $"已向物件 {goal.DataId} 所在位置使用任务道具 {goal.EventItemId}，等待游戏确认进度。";
            return true;
        }
        var code = actions->GetActionStatus(ActionType.EventItem, goal.EventItemId, goal.ObjectId);
        if (code != 0) return Refuse($"任务道具暂不可用，游戏状态码 {code}。");
        // Never fall through to a generic interaction, ordinary inventory item
        // or current target when the original object has disappeared.
        if (!Current(quest) || !ResolveTarget(goal, out _, out _) ||
            !SendQuestItem(actions, goal.EventItemId, goal.ObjectId))
            return Refuse("游戏未接受本次任务道具请求，稍后重新核实。");
        Status = $"已请求使用任务道具 {goal.EventItemId}，等待游戏确认进度。";
        return true;
    }

    private static bool SendQuestItem(ActionManager* actions, uint item, ulong target)
    {
#if JOURNAL
        using var scope = PluginActionScope.Enter((uint)ActionType.EventItem, item);
#endif
        return actions->UseAction(ActionType.EventItem, item, target, 0xFFFF);
    }

    internal bool Begin(QuestEntry quest, Objective goal, long now)
    {
        if (active != null) return false;
        bool Decline(string reason)
        {
            Problem(quest, goal, reason, now);
            return Refuse(reason);
        }
        if (ReadInput() != InputState.Clear) return Refuse("检测到操作输入，未发起交互。");
        if (UnsafeScene() || !Current(quest)) return Refuse("任务阶段或场景已变化，请重新核对。");
        if (Blocker() != null || Find("CutSceneSelectString") != null || Find("Talk") != null || Find("JournalResult") != null ||
            Find("SelectString") != null || Find("SelectIconString") != null)
            return Decline("已有对话或选择窗口，未接管。");
        var npc = goal is { Kind: GoalKind.Talk or GoalKind.TurnIn, GateTo: 0, EventItemId: 0 };
        var delivery = npc && Data != null ? DeliveryRequirements.Read(Data, quest, objects.LocalPlayer?.ClassJob.RowId ?? 0) : null;
        var ordinary = delivery != null && delivery.Recipient == goal.DataId;
        if (ordinary && HandInAlreadySent?.Invoke() != true && delivery is { } needs && (needs.JobKnown && !needs.JobAllowed ||
                needs.Reliable && needs.Items.Any(l => l.Missing > 0)))
            return Decline($"交付前核对 · {needs.Reason}");
        GameObject* native = null;
        float distance;
        if (goal.GroundTarget)
        {
            if (objects.LocalPlayer is not { } player || !GroundRange(goal, player.Position, GroundSight))
                return Decline("尚未到达已核实的任务道具施放位置。");
            distance = Vector3.Distance(goal.Position, player.Position);
        }
        else if (!ResolveTarget(goal, out native, out distance))
            return Decline("目标变化或暂时无法交互，重新核对站位。");
        var target = TargetSystem.Instance();
        if (!goal.GroundTarget && (goal.EventItemId == 0 && (target == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null) ||
            native == null || native->GetGameObjectId().Id != goal.ObjectId || !native->GetIsTargetable()))
            return Decline("原生交互入口或目标不可用。");

        OutcomeObserved = OutcomeSubmitted = false;
        deliveryMenu = npc && (ordinary || goal.Kind == GoalKind.TurnIn && quest.Sequence == byte.MaxValue);
        active = quest;
        selected = goal.GroundTarget ? goal : goal with { Position = native->Position };
        confirmedRange = distance;
        movie = new(now, !InEvent);
        started = changed = submitted = now;
        Status = "已请求交互，等待游戏界面或任务进度变化。";
        if (goal.EventItemId != 0)
        {
            if (!UseQuestItem(quest, goal))
            {
                Problem(quest, goal, Status, now);
                return false;
            }
            if (Diagnostics?.Invoke() != false)
                log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Seq} 对象 {Base} 已请求使用任务道具 {Item}。",
                    quest.Id, quest.Sequence, goal.DataId, goal.EventItemId);
            return true;
        }
        // The return value is not a quest acknowledgement.
        var nativeResult = target->InteractWithObject(native, false);
        if (goal is { Kind: GoalKind.Talk or GoalKind.TurnIn, GateTo: 0 }) npcRequestAt = now;
        if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 交互请求 任务 {Quest} 阶段 {Seq} 目标表号 {Base} 距离 {Distance:F2} 原生返回非零 {Returned}。",
            quest.Id, quest.Sequence, goal.DataId, distance, nativeResult != 0);
        return true;
    }

    internal static bool OwnsScene(uint quest, ulong target, uint eventId, ulong owner, ulong scene) =>
        quest != 0 && quest == eventId && target is not (0 or 0xE0000000 or ulong.MaxValue) &&
        (owner == target || (owner is 0 or 0xE0000000 && scene == target));

    internal enum Proof { None, Native, Handler, Menu, Script, Cinematic, Continuation, AdjacentQuestion, Journey, Result, AcceptanceStory, RequestedTitle }

    private static bool OtherQuest(uint id)
    {
        var fw = EventFramework.Instance();
        return fw != null && (DifferentQuest(id, fw->EventState1.EventId.Id) ||
            DifferentQuest(id, fw->EventState2.EventId.Id));
    }

    internal static bool AllowJourney(bool accepting, bool current, bool conflict, bool occupied,
        bool dialogue, bool menu) => !accepting && current && !conflict && occupied && (dialogue || menu);

    internal static bool DifferentQuest(uint quest, uint id) =>
        (id >> 16) == 1 && (id & 0xffff) != 0 && id != quest;

    internal static Proof Verify(bool conflict, bool handler, bool menu,
        bool target, bool talkOnly, bool close, bool occupied, bool speaker, bool exactText)
    {
        if (conflict) return Proof.None;
        if (handler && close) return Proof.Handler;
        if (menu && target && close) return Proof.Menu;
        // Lack of event metadata can only be compensated for on Talk. Never
        // select an option or submit a quest just because a sentence matches.
        return talkOnly && !menu && close && occupied && exactText && (target || speaker)
            ? Proof.Script : Proof.None;
    }

    internal static string Normalize(string value) => value.Replace("\n", "").Replace("\r", "").Trim();

    // The CN quest sheet uses <string(gstr1)> for the current character.
    // ToString() drops that token, although the name is present in Talk.
    // Substitute only the actual local name, never a wildcard.
    internal static string ScriptBody(ReadOnlySeStringSpan text, string player)
    {
        StringBuilder? expanded = null;
        var offset = 0;
        var start = 0;
        foreach (var token in text)
        {
            if (token.MacroCode == MacroCode.String)
            {
                // Lumina 7 and 8 disagree on the parameter-reader signature.
                // Decode one global-string operand and require the entire payload.
                var body = token.Body;
                if (player.Length == 0 || body.Length < 2 || body[0] != (byte)ExpressionType.GlobalString ||
                    !Lumina.Text.SeExpressionUtilities.TryDecodeUInt(body[1..], out var index, out var consumed) ||
                    index != 1 || consumed != body.Length - 1) return "";
                expanded ??= new();
                expanded.Append(new ReadOnlySeStringSpan(text.Data[start..offset]).ToString()).Append(player);
                start = offset + token.EnvelopeByteLength;
            }
            offset += token.EnvelopeByteLength;
        }
        return Normalize(expanded == null ? text.ToString() :
            expanded.Append(new ReadOnlySeStringSpan(text.Data[start..]).ToString()).ToString());
    }

    internal static bool ScriptLine(string key, string text) =>
        key.StartsWith("TEXT_", StringComparison.Ordinal) &&
        !key.Contains("_SEQ_", StringComparison.Ordinal) && !key.Contains("_TODO_", StringComparison.Ordinal) &&
        text.Length is >= 8 and <= 2048;

    private bool MatchesText(QuestEntry quest, string text)
    {
        if (text.Length is < 8 or > 2048) return false;
        LoadText(quest);
        return script?.Contains(text) == true;
    }

    private QuestRow? ReadScript(uint questId, QuestAnswers answers, QuestDialogue? dialogue, HashSet<string>? script)
    {
        if (Data == null) return null;
        if (Data.GetExcelSheet<QuestRow>().GetRowOrDefault(questId) is not { } row) return null;
        var name = $"quest/{(ushort)questId / 100:000}/{row.Id}";
        var lines = Data.GetExcelSheet<RawRow>(null, name);
        if (lines.Count > 2000) return null;
        var player = objects.LocalPlayer?.Name.TextValue ?? "";
        foreach (var line in lines)
        {
            var key = line.ReadStringColumn(0).ToString();
            var raw = line.ReadStringColumn(1).AsSpan();
            var body = ScriptBody(raw, player);
            answers.Read(key, body, raw);
            dialogue?.Read(key, body);
            if (script != null && ScriptLine(key, body)) script.Add(body);
        }
        answers.LoadQuizScript = () => Data.GetFile($"game_script/{name}.luab".ToLowerInvariant())?.Data;
        return row;
    }

    private void LoadText(QuestEntry quest)
    {
        if (Data == null) return;
        if (script == null)
        {
            script = new(StringComparer.Ordinal);
            answers = new();
            dialogue = new();
            try
            {
                if (ReadScript(quest.Id, answers, dialogue, script) is not { } row) return;
                if (!Accepting && wrong is { } retry && selected is { } target &&
                    retry.Player == objects.LocalPlayer?.EntityId && retry.Quest == quest.Id &&
                    retry.Sequence == quest.Sequence && retry.Area == target.Territory &&
                    retry.Target == target.DataId && retry.Object == target.ObjectId)
                    answers.Restore(retry.Answer, started);
                wrong = null;
                try
                {
                    var levels = Data.GetExcelSheet<Lumina.Excel.Sheets.Level>();
                    var npcs = Data.GetExcelSheet<Lumina.Excel.Sheets.ENpcResident>();
                    dialogue.ReadCast(row, id => levels.GetRowOrDefault(id)?.Object.RowId ?? 0,
                        id => npcs.GetRowOrDefault(id)?.Singular.ToString());
                }
                catch (Exception)
                {
                    // Missing optional cast metadata must not discard the dialogue index.
                    dialogue.ClearCast();
                }
            }
            catch (Exception e)
            {
                script.Clear();
                answers = null;
                dialogue = null;
                if (Diagnostics?.Invoke() != false)
                    log.Information("[WAYFINDER] 任务 {Quest} 文本不可用 {Type}，仅使用原生事件核验。", quest.Id, e.GetType().Name);
            }
        }
    }

    private static string NodeText(AtkTextNode* node)
    {
        if (node == null) return "";
        var span = node->NodeText.AsSpan();
        if (span.Length is < 1 or > 4096) return "";
        return Normalize(new ReadOnlySeStringSpan(span).ToString());
    }

    // Read-only. The addon's title is a hint, never an acceptance signal.
    internal static string OfferTitle(nint addon)
    {
        var window = (AddonJournalAccept*)addon;
        return window == null || window->NameString != "JournalAccept" ? "" : NodeText(window->QuestTitleText);
    }

    internal static uint OfferEvent()
    {
        var fw = EventFramework.Instance();
        if (fw == null) return 0;
        return AcceptanceWatch.EventQuest(fw->EventState1.EventId.Id, fw->EventState2.EventId.Id);
    }

    internal string VisibleOffer()
    {
        var window = Find("JournalAccept");
        return window == null ? "" : OfferTitle((nint)window);
    }

    internal string OfferSpeaker()
    {
        var talk = (AddonTalk*)Find("Talk");
        return ReadyDialogue((AtkUnitBase*)talk) ? NodeText(talk->AtkTextNode220) : "";
    }

    internal string? AcceptanceBlocker() => Find("JournalResult") != null ? "JournalResult" : Blocker();

    private bool OtherActor(ulong id, ulong target)
    {
        if (id is 0 or 0xE0000000 or ulong.MaxValue || id == target) return false;
        return objects.SearchById(id)?.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj;
    }

    internal bool InEvent => Conditions is { } c && (c[ConditionFlag.OccupiedInQuestEvent] ||
        c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.Occupied] || c[ConditionFlag.WatchingCutscene] ||
        c[ConditionFlag.WatchingCutscene78] || c[ConditionFlag.OccupiedInCutSceneEvent]);

    // A direct transition requires our own Begin or a freshly confirmed
    // acceptance and matching offer. Otherwise require actor or Talk evidence.
    internal sealed class MovieLink(long start, bool idle)
    {
        private short? scene;
        private bool revoked;
        private long lastTalk;
        internal void ObserveTalk(long now) => lastTalk = now;
        internal void Exit() { scene = null; lastTalk = 0; idle = false; }
        internal bool Bound(short id) => !revoked && scene == id;
        internal bool Check(long now, short id, bool conflict, bool close, bool linked)
        {
            if (conflict || now - start is < 0 or > 180000) revoked = true;
            if (revoked) return false;
            if (Bound(id)) return true;
            // The first cutscene flag can precede a usable native scene ID.
            // Allow that initial transition, never a later unrelated scene.
            var direct = now - start <= 1500 && (idle && scene == null || scene is <= 0 && id > 0);
            var continuation = lastTalk != 0 && now - lastTalk is >= 0 and <= 1500;
            scene = null;
            if (!close || !(linked || direct || continuation)) return false;
            scene = id;
            idle = false;
            lastTalk = 0;
            return true;
        }
    }

    private bool Nearby(Objective goal, bool hiddenAllowed, out nint address, out bool replaced)
    {
        address = 0;
        replaced = false;
        if (objects.LocalPlayer is not { IsDead: false } player) return false;
        var actor = goal.ObjectId == 0 ? null : objects.SearchById(goal.ObjectId);
        var radius = Math.Max(3.5f, confirmedRange);
        if (actor == null || actor.Address == 0)
            return hiddenAllowed && Vector3.DistanceSquared(player.Position, goal.Position) <= radius * radius;
        replaced = actor.GameObjectId != goal.ObjectId || actor.BaseId != goal.DataId;
        var distance = Vector3.Distance(player.Position, actor.Position);
        if (replaced || !Eligible(goal, actor.ObjectKind, distance, distance <= radius))
            return false;
        address = actor.Address;
        return true;
    }

    private bool Handler(EventFramework* fw, uint quest, nint address, bool targetMatch)
    {
        if (address == 0 || EventFramework.MemberFunctionPointers.GetEventHandlerById == null) return false;
        // Compare live pointers without dereferencing a stale event object.
        var handler = fw->GetEventHandlerById(quest);
        var live = (GameObject*)address;
        return handler != null && handler->Info.EventId.Id == quest &&
            (handler->SceneGameObject == live || handler->EventGameObject == live) &&
            (targetMatch || fw->EventState1.EventId.Id == quest || fw->EventState2.EventId.Id == quest ||
                InEvent && handler->SceneGameObject == live && handler->Scene == fw->Scene);
    }

    internal bool OwnsMovie(uint questId, long now)
    {
        if (movie == null || active is not { } quest || selected is not { } goal ||
            quest.Id != questId || !CurrentDialogue(quest) || !InEvent) return false;
        var fw = EventFramework.Instance();
        if (fw == null) return false;
        var a = fw->EventState1;
        var b = fw->EventState2;
        var target = goal.ObjectId;
        var scene = fw->SceneGameObjectId.Id;
        var close = Nearby(goal, true, out var address, out var replaced);
        var conflict = replaced || DifferentQuest(quest.Id, a.EventId.Id) || DifferentQuest(quest.Id, b.EventId.Id) ||
            OtherActor(scene, target) || OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target);
        var wasBound = movie.Bound(fw->Scene);
        var targetMatch = target != 0 && (a.ObjectId.Id == target || b.ObjectId.Id == target || scene == target);
        var linked = targetMatch || !conflict && !wasBound && Handler(fw, questId, address, false);
        var bound = movie.Check(now, fw->Scene, conflict, close, linked);
        if (bound != wasBound && Diagnostics?.Invoke() != false)
            log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Seq} 交互过场关联 {Bound}，场景 {Scene}，距交互 {Age} 毫秒，目标关联 {Link}，现场对象 {Live}，冲突 {Conflict}。",
                quest.Id, quest.Sequence, bound, fw->Scene, now - started, linked, address != 0, conflict);
        return bound;
    }

    // This admits a candidate only. FindChoice must independently match the
    // entire enabled answer set to exactly this question in the quest sheet.
    internal static bool AdjacentQuestion(int row, long elapsed, bool occupied, bool close,
        bool conflict, uint first, uint second) =>
        row >= 0 && elapsed is >= 0 and <= 4500 && occupied && close && !conflict && first == 0 && second == 0;

    // A verified offer can show a regular reply list without ever exposing
    // event IDs. This only authorizes reading the list, never clicking by index.
    internal static bool CanAnchor(bool accepting, GoalKind kind, ulong objectId) =>
        kind == GoalKind.Talk || accepting && objectId == 0 && kind == GoalKind.Unknown;

    internal static bool OfferQuestion(bool accepting, bool plain, bool occupied, bool close, bool conflict,
        uint first, uint second, long lastTalk, long now) =>
        accepting && plain && occupied && close && !conflict && first == 0 && second == 0 &&
        lastTalk != 0 && now - lastTalk is >= 0 and <= 12000;

    private Proof Scene(QuestEntry quest, Objective goal, bool menu, AddonTalk* box, out string evidence,
        bool plainQuestion, long now, out bool menuConflict)
    {
        menuConflict = menu;
        evidence = "原生事件未就绪";
        var fw = EventFramework.Instance();
        if (fw == null) return Proof.None;
        var a = fw->EventState1;
        var b = fw->EventState2;
        var scene = fw->SceneGameObjectId.Id;
        var target = goal.ObjectId;
        if (DifferentQuest(quest.Id, a.EventId.Id) || DifferentQuest(quest.Id, b.EventId.Id))
        {
            evidence = $"其他任务事件 {a.EventId.Id}/{b.EventId.Id}";
            return Proof.None;
        }
        if (Accepting)
        {
            if (!InEvent || target != 0 && (OtherActor(scene, target) || OtherActor(a.ObjectId.Id, target) ||
                OtherActor(b.ObjectId.Id, target))) return Proof.None;
            if (a.EventId.Id == quest.Id || b.EventId.Id == quest.Id) return Proof.Native;
            // A verified offer can keep talking before the journal has a row.
            // Pronouns, item macros and very short lines need not match raw text.
            if (introduction && !menu && box != null && goal.Name.Length > 0 &&
                Nearby(goal, true, out _, out var replaced) && !replaced &&
                (NodeText(box->AtkTextNode220) == goal.Name || NodeText(box->AtkTextNode228) == goal.Name))
                return Proof.Script;
        }
        menuConflict = menu && npcRequestAt != 0 && (pages == 0 || openedTitle != null) && target != 0 && (OtherActor(scene, target) ||
            OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target));
        if (menuConflict)
        {
            evidence = "菜单事件指向其他对象";
            return Proof.None;
        }
        if (OwnsScene(quest.Id, target, a.EventId.Id, a.ObjectId.Id, scene) ||
            OwnsScene(quest.Id, target, b.EventId.Id, b.ObjectId.Id, scene)) return Proof.Native;

        var conflict = OtherActor(scene, target) || a.EventId.Id == quest.Id && OtherActor(a.ObjectId.Id, target) ||
            b.EventId.Id == quest.Id && OtherActor(b.ObjectId.Id, target);
        if (Accepting || dialogue?.InBranch == true)
            conflict |= OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target);
        var linkedMovie = box != null && movie?.Bound(fw->Scene) == true;
        var close = Nearby(goal, linkedMovie || Accepting, out var address, out _);
        var targetMatch = target != 0 && (a.ObjectId.Id == target || b.ObjectId.Id == target || scene == target);
        var occupied = InEvent;
        var bound = !conflict && close && Handler(fw, quest.Id, address, targetMatch);
        var speaker = false;
        var exact = false;
        if (!conflict && !bound && box != null && occupied && close)
        {
            var first = NodeText(box->AtkTextNode220);
            var second = NodeText(box->AtkTextNode228);
            if (dialogue?.Follows(first, second, close, occupied, conflict) == true)
                return Proof.Continuation;
            if (dialogue?.InBranch == true)
            {
                evidence = "回答后的说话人或正文不属于已核实的同一段任务对白";
                return Proof.None;
            }
            var npc = goal.Name.Trim();
            speaker = npc.Length > 0 && (first == npc || second == npc);
            if (Accepting)
            {
                // CN may report 0/0 for the entire exchange. A unique long
                // line in this exact quest can survive a hidden NPC.
                LoadText(quest);
                if (dialogue?.UniqueLine(first, second) == true) return Proof.Script;
            }
            else if (targetMatch || speaker)
                exact = first != npc && MatchesText(quest, first) || second != npc && MatchesText(quest, second);
        }
        var proof = Verify(conflict, bound, menu, targetMatch, box != null, close, occupied, speaker, exact);
        if (proof is Proof.None or Proof.Menu && OfferQuestion(Accepting, plainQuestion, occupied, close,
                conflict, a.EventId.Id, b.EventId.Id, storyAt, now))
            return Proof.AcceptanceStory;
        if (proof == Proof.None && plainQuestion && AdjacentQuestion(questionRow, now - submitted,
                occupied, close, conflict || OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target),
                a.EventId.Id, b.EventId.Id))
            return Proof.AdjacentQuestion;
        if (proof == Proof.None && Diagnostics?.Invoke() != false)
            evidence = $"事件 {a.EventId.Id}/{b.EventId.Id}，冲突 {conflict}，对象 {targetMatch}，近距 {close}，事件占用 {occupied}，演员 {speaker}，正文 {exact}";
        return proof;
    }

    internal bool Active => active != null;
    internal bool AwaitingReply => Active && (dialogue?.AfterReply == true ||
        dialogue?.InBranch == true && InEvent);
    // A user-started journey may attach to a conversation that is already
    // open. The optional objective is evidence, never an interaction request.
    internal bool BindJourney(QuestEntry quest, Objective? goal, long now)
    {
        if (Accepting || !Current(quest) || OtherQuest(quest.Id)) return false;
        if (active != null) return active.Id == quest.Id && active.Sequence == quest.Sequence;
        BindMovie(quest, goal ?? new(0, 0, "", 0, default, GoalKind.Unknown, 0, "主动接续"), now);
        return true;
    }

    // Used for an existing quest conversation or a movie at a marked spot.
    internal void BindMovie(QuestEntry quest, Objective visit, long now)
    {
        Reset();
        active = quest;
        selected = visit;
        started = changed = submitted = now;
    }

    // Unlike Begin, never interact with an object or invoke JournalAccept.
    internal void BindAcceptance(QuestEntry quest, Objective issuer, bool matchedOffer, long now)
    {
        BindMovie(quest, issuer, now);
        Accepting = true;
        introduction = quest.Sequence == 0;
        movie = new(now, matchedOffer && issuer.ObjectId != 0);
    }

    private bool waitingForDialogue;

    internal void SuspendDialogue() => waitingForDialogue = Active;

    internal bool ResumeDialogue(long now)
    {
        if (!waitingForDialogue || !Active) return false;
        waitingForDialogue = false;
        ResumeAfterHidden(now);
        return true;
    }

    internal void ResumeAfterHidden(long now)
    {
        if (!Active) return;
        answers?.ClearAttempt();
        // Reverify the current window after a hidden interval. Keep committed
        // page/menu fingerprints and the script branch, never renew a question.
        questionRow = -1;
        changedQuestioner = false;
        candidate = null;
        observedTalk = null;
        observedAt = storyAt = closed = unverified = npcRequestAt = nextMenuBack = 0;
        started = changed = submitted = now;
        Status = "界面已恢复，重新核实当前对白和任务进度。";
    }

    internal void ResumeAfterScene(long now)
    {
        if (!Active) return;
        answers?.ClearAttempt();
        waitingForDialogue = false;
        movie?.Exit();
        questionRow = -1;
        resumed = true;
        // The last movie line can remain visible as the cutscene flags drop.
        // Preserve its fingerprint and the verified adjacent script line.
        candidate = null;
        if (last is not { Name: "Talk" }) dialogue?.Break();
        observedTalk = null;
        storyAt = closed = unverified = npcRequestAt = nextMenuBack = 0;
        if (Accepting) started = now;
        changed = submitted = now;
        seen = true;
        Status = "过场已结束，等待对话或任务进度。";
    }

    // A stage-zero interaction comes only from the temporary offer watcher.
    // It may advance dialogue, never authorize navigation, items or completion.
    private bool CurrentDialogue(QuestEntry quest) =>
        Accepting && quest.Sequence == 0 ? InEvent && !OtherQuest(quest.Id) : Current(quest);

    internal bool CommitAcceptance(QuestEntry quest)
    {
        if (!Accepting || active is not { Sequence: 0 } intro || intro.Id != quest.Id ||
            quest.Sequence == 0) return false;
        active = quest;
        return true;
    }

    internal static bool MayRecheck(Objective goal, bool accepting, bool cinematic, bool received, bool sent) =>
        Expedition.Repeatable(goal) && !accepting && !cinematic && !received && !sent;

    internal static bool Stalled(bool accepting, int pages, long elapsed, long inactive) =>
        accepting ? pages >= 360 || elapsed > 180000 : inactive > 180000;

    internal static bool AutoPage(bool cinematic, bool skip, bool advance) =>
        !cinematic && (skip || advance);

    internal static bool Enabled(bool talk, bool menu, bool skip, bool advance, bool choose, bool handIn,
        bool cinematic = false) => menu ? choose : talk ? AutoPage(cinematic, skip, advance) : handIn;

    internal static (bool Advance, bool Rapid, bool SkipMovie, bool Reading) Playback(bool accepting,
        bool autoOffer, bool skipOffer, bool advance, bool rapid, bool skipMovie)
    {
        if (!accepting || skipOffer) return (advance, rapid, skipMovie, advance && !rapid);
        return (autoOffer, false, false, autoOffer);
    }

    internal const int DefaultReadingSpeed = 8, MinReadingSpeed = 2, MaxReadingSpeed = 30;
    private const int MinReadingMs = 500;

    internal static int ReadingCharacters(string body)
    {
        var count = 0;
        for (var i = 0; i < body.Length; i += StringInfo.GetNextTextElementLength(body.AsSpan(i)))
        {
            if (!char.IsWhiteSpace(body[i]) && !char.IsControl(body[i]) &&
                CharUnicodeInfo.GetUnicodeCategory(body, i) != UnicodeCategory.Format) count++;
        }
        return count;
    }

    internal static int ReadingTime(int length, int speed = DefaultReadingSpeed)
    {
        speed = Math.Clamp(speed, MinReadingSpeed, MaxReadingSpeed);
        return (int)Math.Clamp((length * 1000L + speed - 1) / speed, MinReadingMs, 120000L);
    }

    // Keep the measured size, never a native pointer or a fixed deadline.
    // Only the visible body contributes, excluding names and formatting codes.
    private int PageDelay(int fingerprint, AtkTextNode* body)
    {
        if (measuredPage is not { } page || page.Hash != fingerprint)
        {
            var text = body == null ? default : body->NodeText.AsSpan();
            var length = text.Length is > 0 and <= 4096
                ? ReadingCharacters(new ReadOnlySeStringSpan(text).ToString()) : 0;
            measuredPage = page = (fingerprint, length);
        }
        return ReadingTime(page.Characters, ReadingSpeed?.Invoke() ?? DefaultReadingSpeed);
    }

    internal static bool Stable(bool rapid, long stable, long cooldown, bool reading = false) =>
        rapid ? stable >= 110 && cooldown >= 180 :
        reading ? stable >= MinReadingMs && cooldown >= MinReadingMs : stable >= 850 && cooldown >= 1000;

    // Only Begin records a direct interaction. A passive rebind, proximity
    // alone or an old menu may never supply evidence for a title click.
    internal static bool RecentNpcMenu(long requested, long now, bool sameNpc, bool conflict) =>
        requested != 0 && now - requested is >= 0 and <= 12000 && sameNpc && !conflict;

    internal static int RequestedTitle(string title, string question, string[] names, uint disabled)
    {
        if (question.Length != 0 || names.Length is < 1 or > 32) return -1;
        var index = UniqueChoice(title, names);
        return index >= 0 && (disabled & (1u << index)) == 0 ? index : -1;
    }

    internal static bool RetryTurnInMenu(Objective goal, byte sequence, bool sent, int pages, long waiting,
        bool unchangedTitle = false) =>
        goal is { Kind: GoalKind.TurnIn, GateTo: 0, EventItemId: 0 } && sequence == byte.MaxValue &&
        !sent && (pages == 0 || pages == 1 && unchangedTitle) && waiting >= 12000;

    // The same unreadable menu does not advance the journey clock. Back out
    // from our own initial turn-in menu and wait for actual disappearance.
    // AfterDialogue re-reads the journal before reopening or deferring.
    private DialogState PendingMenu(QuestEntry quest, Objective goal, AtkUnitBase* unit,
        bool initial, long now, string reason, bool unchangedTitle = false)
    {
        if (unverified == 0) unverified = now;
        var waiting = now - unverified;
        if (initial && (RetryTurnInMenu(goal, quest.Sequence, Submitted, pages, waiting, unchangedTitle) ||
            deliveryMenu && !Submitted && (pages == 0 || pages == 1 && unchangedTitle) && waiting >= 12000))
        {
            Problem(quest, goal, reason, now);
            reason = "交付菜单未推进，正在退出菜单并复核任务进度。";
            if (now >= nextMenuBack && ReadyDialogue(unit) && Find(unit->NameString) == unit &&
                ReadInput() == InputState.Clear && Dismiss(unit, WindowExit.Back))
            {
                nextMenuBack = now + 2000;
#if JOURNAL
                WayJournal.Note("交付菜单超时退回", $"任务 {quest.Id} 阶段 {quest.Sequence} 已等待 {now - unverified} 毫秒", true);
#endif
            }
            if (ExitWait is { } wait) reason = wait;
        }
        return WaitForEvidence(reason);
    }

    internal DialogState Poll(long now, bool advance, bool handIn, bool skip, bool choose, int preference,
        bool cinematic, bool trustedCinematic = false, bool allowHidden = false, bool crossZones = false, bool reading = false)
    {
        ReadingPage = false;
        if (active is not { } quest || selected is not { } goal) return DialogState.Finished;
        var input = ReadInput();
        if (input == InputState.Wait) return DialogState.Waiting;
        if (UnsafeScene(cinematic, allowHidden)) return End("进入剧情、转场或战斗，停止自动交互。", true);
        var trusted = cinematic && trustedCinematic;
        if (OtherQuest(quest.Id)) return End("出现其他任务事件，交还当前操作。", true);
        var currentQuest = CurrentDialogue(quest);
        if (!trusted && !currentQuest) return End("任务阶段已变化，重新核对任务日志。", cinematic);
        if (cinematic || !InEvent) questionRow = -1;
        if (!choose || preference == 0) ForgetQuiz();
        else if (!InEvent && !trusted) answers?.ClearAttempt();
        if (!InEvent) storyAt = storyPageAt = 0;
        // A scenery cast can briefly occupy the player and then be cancelled
        // by movement. Occupancy alone is not a window or acknowledgement.
        responded |= InEvent && goal.Kind != GoalKind.Interact;
        if (Blocker() is { } name)
        {
            if (openedTitle != null && name == "Request")
            {
                openedTitle = null;
                retryDelivery = null;
            }
            npcRequestAt = nextMenuBack = unverified = 0;
            ForgetQuiz();
            // Preserve the verified speaker/row until the confirmation is
            // resolved. The dedicated gate and hand-in handlers stay separate.
            if (name == "SelectYesno" && goal.GateTo == 0 && !cinematic && choose &&
                (!gui.GameUiHidden || allowHidden))
                return ConfirmStory(quest, goal, now, choose);
            responded = true;
            storyAt = storyPageAt = 0;
            observedTalk = null;
            questionRow = -1;
            if (dialogue is { AfterReply: true } or { InBranch: true }) dialogue.Break();
            if (name == "SelectYesno" && goal.GateTo != 0 && !Accepting && !cinematic && choose &&
                !gui.GameUiHidden && (goal.Kind == GoalKind.Interact || crossZones && InEvent && !resumed))
                return ConfirmGate(goal, now);
            if (name == "Request" && !Accepting && !cinematic && handIn && !gui.GameUiHidden)
                return HandOver(quest, goal, now);
            return WaitForWindow(now, $"等待当前窗口（{name}）处理完毕，随后继续任务。");
        }
        fill = default;
        fillSince = 0;
        cancellingEmpty = false;
        requestSnapshot = null;
        filledAfterReturn = false;
        var results = Find("JournalResult");
        var sceneList = Find("CutSceneSelectString");
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        var talk = Find("Talk");
        if (results == null && icon == null && text == null && talk == null && sceneList == null)
        {
            if (candidate is { Name: "SelectString" }) questionRow = -1;
            candidate = null;
            unverified = nextMenuBack = 0;
            if (seen && openedTitle == null) npcRequestAt = 0;
            var afterTalk = resumed || (last is { Name: "Talk" } || observedTalk != null) && verified != Proof.None;
            var afterReply = dialogue?.AfterReply == true;
            var afterDeliveryTitle = deliveryMenu && openedTitle != null && !Submitted;
            if (closed == 0)
            {
                closed = now;
                if (afterDeliveryTitle) Status = "交付菜单已收起，等待物品窗口、对白或任务进度变化。";
                if (afterTalk || afterReply)
                {
                    Status = afterReply ? "已提交剧情回复，等待角色动作及后续对白。" :
                        "对白暂时收起，等待动作结束和下一页，继续核对任务进度。";
                    if (Diagnostics?.Invoke() != false)
                        log.Information("[WAYFINDER] 任务 {Quest} 对白暂时收起，答复后 {Reply}，事件占用 {Occupied}，本轮已提交 {Count} 次。", quest.Id, afterReply, InEvent, pages);
                }
            }
            if (seen && !QuestDialogue.AwaitNext(afterTalk, InEvent, now - closed, afterReply, afterDeliveryTitle))
            {
                if (afterDeliveryTitle)
                {
                    const string reason = "选中任务后未出现交付窗口或对白，尚未提交物品，重新核对任务和库存。";
                    Problem(quest, goal, reason, now);
                    return End(reason, false);
                }
                return End("交互窗口已关闭，等待核对任务进度。", false);
            }
            if (seen || now - started <= 12000) return DialogState.Waiting;
            Problem(quest, goal, "原生交互后未收到窗口反馈。", now);
            if (!Accepting && !cinematic && InEvent) return DialogState.Waiting;
            if (MayRecheck(goal, Accepting, cinematic, Observed, Submitted))
            {
                Refuse("交互尚无反馈，调整站位后再核实。");
                return DialogState.NoResponse;
            }
            if (!Accepting && !cinematic)
            {
                return End("正在复核刚才的交互和任务进度，未重复提交。", false);
            }
            return End("未收到交互反馈，未重复提交。", true);
        }

        if (closed != 0 && (last is { Name: "Talk" } || observedTalk != null || dialogue?.AfterReply == true) &&
            Diagnostics?.Invoke() != false)
            log.Information("[WAYFINDER] 任务 {Quest} 经过 {Gap} 毫秒再次出现交互窗口，重新核验归属。", quest.Id, now - closed);
        closed = 0;
        resumed = false;
        seen = true;
        if (icon != null && text != null || sceneList != null && (icon != null || text != null) ||
            results != null && (icon != null || text != null || sceneList != null || trusted))
            return WaitForWindow(now, "等待重叠的任务窗口关闭，随后重新核实。");
        var menu = icon != null || text != null || sceneList != null;
        if (openedTitle != null && (results != null || talk != null && !menu))
        {
            retryDelivery = null;
            openedTitle = null;
        }
        if (!menu || sceneList != null || cinematic) npcRequestAt = nextMenuBack = 0;
        if (results != null || icon != null) ForgetQuiz();
        // Talk can linger under SelectString during the transition. Only the
        // option list is considered and no click is ever sent to the old page.
        var plainQuestion = !cinematic && text != null && (talk == null || Accepting);
        if (!plainQuestion && (menu || results != null)) questionRow = -1;
        if (cinematic && !trusted && menu && Accepting) return WaitForWindow(now, "正在复核过场选项所属任务。");
        var unit = results != null ? results : sceneList != null ? sceneList : icon != null ? icon : text != null ? text : talk;
        if (!unit->IsReady || unit->RootNode == null || unit->UiFlagsHideCount != 0 || unit->Alpha == 0)
            return DialogState.Waiting;
        if (!cinematic && gui.GameUiHidden && (results != null || sceneList != null || !ReadyDialogue(unit)))
            return End("界面隐藏时仅处理可见的任务对白和剧情选项。", true);
        if (Accepting && results != null) return End("接取后不处理任务交付。", true);
        if (!Enabled(results == null, menu, skip, advance, choose, handIn, cinematic))
        {
            // Respect manual page turns while still recording the result
            // of our own selection, under the same ownership checks.
            if (!menu && results == null && choose && answers is { AwaitingFeedback: true })
            {
                var owner = trusted ? Proof.Cinematic :
                    Scene(quest, goal, false, (AddonTalk*)talk, out _, false, now, out _);
                if (owner != Proof.None || currentQuest && InEvent)
                    ObserveAnswer(quest, goal, (AddonTalk*)talk, owner == Proof.None ? Proof.Journey : owner, now);
            }
            // A manually advanced page may be followed by an enabled category.
            // Re-read the settings and verify the new page from scratch.
            if (!plainQuestion) questionRow = -1;
            observedTalk = null;
            dialogue?.Break();
            if (menu) return WaitForWindow(now, "等待手动选择选项，随后继续任务。");
            if (results != null) return WaitForWindow(now, "等待手动确认交付，随后核对任务进度。");
            observedAt = now;
            return WaitForWindow(now, cinematic ? "等待过场对白自然播放。" : "等待手动翻页，随后继续任务。");
        }
        var changedExternally = false;
        if (menu || results != null)
        {
            observedTalk = null;
            // A submitted menu can linger for another frame. Its old pixels
            // cannot erase the pending reply or authorize another submission.
            if (results != null || dialogue?.AfterReply != true) dialogue?.Break();
        }
        else if (observedTalk is { } old && PageHash((AddonTalk*)talk) is not 0 and var currentHash &&
            currentHash != old.Hash)
        {
            // The old page changed before our click. Do not attribute this to
            // a particular plugin, and do not dispatch an event for the old page.
            dialogue?.Observed(old.First, old.Second);
            observedTalk = null;
            changedExternally = true;
#if JOURNAL
            WayJournal.Note("本次点击前对白已变化", "重新核对当前页面", source: "来源未明");
#endif
        }
        var evidence = "";
        var menuConflict = false;
        // Prefer native, actor and script evidence. The active fallback may
        // advance Talk, but a menu still requires an independent match below.
        var proof = trusted ? Proof.Cinematic :
            Scene(quest, goal, menu, !menu && results == null ? (AddonTalk*)talk : null,
                out evidence, plainQuestion, now, out menuConflict);
        if (proof == Proof.None && AllowJourney(Accepting, currentQuest, menuConflict, InEvent || cinematic,
                talk != null && results == null, menu)) proof = Proof.Journey;
        if (proof == Proof.None && results != null && !Accepting && !cinematic &&
            ResultEvidence((AddonJournalResult*)results, quest, goal)) proof = Proof.Result;
        int choice = -1, fingerprint = 0;
        var initial = menu && npcRequestAt != 0 && pages == 0 && !Submitted && !Accepting && !cinematic &&
            sceneList == null && talk == null && !gui.GameUiHidden &&
            (text == null || !QuestAnswers.ScriptPrompt(NodeText(text->GetTextNodeById(2))));
        // A title click can leave the exact same list on screen. It is not a
        // hand-in. Never click twice; retire only that unchanged, owned menu.
        if (openedTitle is { } opened)
        {
            if (menu && !Submitted && npcRequestAt != 0 && pages == 1 && talk == null && sceneList == null &&
                !cinematic && !gui.GameUiHidden && unit->NameString == opened.Name)
            {
                if (menuConflict || ReadOfferList(unit, icon != null, out _) is not { } currentList)
                    return WaitForEvidence("复核交付菜单及交付人，未重复选择。");
                if (currentList.Hash == opened.Hash ||
                    currentList.Labels.Any(label => OfferMenu.Title(label) == OfferMenu.Title(quest.Name)))
                    return PendingMenu(quest, goal, unit, true, now, "等待任务菜单响应。", unchangedTitle: true);
            }
            openedTitle = null;
        }
        if (initial && nextMenuBack != 0)
            return PendingMenu(quest, goal, unit, true, now, "等待交付菜单关闭。");
        if (initial && deliveryMenu && DeliveryHeading(text))
        {
            var list = ReadOfferList(unit, icon != null, out var reason);
            if (list == null) return PendingMenu(quest, goal, unit, true, now, reason);
            choice = DeliveryRow(list, quest.Name);
            // A verified plain story question can be the first window too.
            // Only claim a title list here; leave other dialogue to FindChoice.
            if (choice >= 0)
            {
                if (!RecentNpcMenu(npcRequestAt, now, Nearby(goal, false, out _, out _), menuConflict))
                    return PendingMenu(quest, goal, unit, true, now, "交付人或当前事件不匹配。");
                fingerprint = list.Hash;
                proof = Proof.RequestedTitle;
            }
            else if (icon != null || proof == Proof.None ||
                list.Labels.Any(label => OfferMenu.Title(label) == OfferMenu.Title(quest.Name)))
            {
                if (list.Match(quest.Name, out reason) >= 0) reason = "存在同名任务行";
                return PendingMenu(quest, goal, unit, true, now,
                    $"复核交付菜单 · {reason} · {list.Source} 禁用 {list.Disabled:X}");
            }
        }
        else if (proof == Proof.None && initial &&
            RecentNpcMenu(npcRequestAt, now, Nearby(goal, false, out _, out _), menuConflict) &&
            ReadMenu(icon, text, null, out var labels, out var heading, out fingerprint, out var disabled) > 0 &&
            RequestedTitle(quest.Name, heading, labels, disabled) is >= 0 and var match)
        {
            choice = match;
            proof = Proof.RequestedTitle;
        }
        if (proof == Proof.None)
        {
            questionRow = -1;
            candidate = null;
            if (unverified == 0) unverified = now;
            if (now - unverified < 3500) return DialogState.Waiting;
            const string waiting = "当前窗口归属尚不明确，正在复核任务事件。";
#if JOURNAL
            if (menu) WayJournal.MenuWait(now, quest, proof, sceneList != null);
#endif
            if (Status != waiting && Diagnostics?.Invoke() != false)
                log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Seq} 对话归属拒绝 {Window} · {Evidence}，接取 {Accepting}，近期对白 {Talk}，对白同屏 {Overlap}。",
                    quest.Id, quest.Sequence, unit->NameString, evidence, Accepting, storyAt != 0, talk != null);
            if (Submitted) return WaitForWindow(now, waiting);
            return menu ? PendingMenu(quest, goal, unit, initial, now, waiting) : WaitForEvidence(waiting);
        }
        // A verified choice can appear late in a movie, before the exit flags.
        var elapsed = Accepting && cinematic ? 0 : reading ? now - LastProgress : now - started;
        if (Stalled(Accepting, pages, elapsed, now - LastProgress))
            return End("当前交互长时间未推进，已停止重复操作。", true);

        QuestAnswers.Reply? reply = null;
        var title = unit->NameString;
        if (menu)
        {
            if (proof != Proof.RequestedTitle)
                choice = FindChoice(quest, icon, text, sceneList, proof, preference, now, out fingerprint, out reply);
            if (choice < 0)
            {
                if (choice == -2 && now - submitted <= 4000) return DialogState.Waiting;
#if JOURNAL
                WayJournal.MenuWait(now, quest, proof, sceneList != null);
#endif
                const string reason = "正在复核本任务的题目、可选回答和自动选择范围。";
                return initial ? PendingMenu(quest, goal, unit, true, now, reason) : WaitForWindow(now, reason);
            }
        }
        else if (results == null)
        {
            var box = (AddonTalk*)talk;
            fingerprint = PageHash(box);
            if (last != (title, fingerprint)) questionRow = -1;
            if (fingerprint == 0)
                return now - submitted > 6500 ? WaitForWindow(now, "正在重新读取对白。") : DialogState.Waiting;
        }
        else fingerprint = 1;

        unverified = 0;
        if (verified != proof && Diagnostics?.Invoke() != false)
            log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Seq} 界面 {Window} 归属核验通过 {Proof}。",
                quest.Id, quest.Sequence, unit->NameString, proof);
        verified = proof;
        var current = (title, fingerprint);
        if (!menu && results == null) ObserveAnswer(quest, goal, (AddonTalk*)talk, proof, now);
        if (candidate != current)
        {
            candidate = current;
            changed = now;
            if (changedExternally)
            {
                observedAt = now;
                movie?.ObserveTalk(now);
                if (Diagnostics?.Invoke() != false)
                    log.Information("[WAYFINDER] 任务 {Quest} 让行时对白已切换，新页已核实，未重复提交旧页。", quest.Id);
            }
            // The player may advance before our timer expires, with or
            // without a second dialogue plugin. Remember the verified line.
            if (!menu && results == null)
            {
                LoadText(quest);
                var box = (AddonTalk*)talk;
                observedTalk = (fingerprint, NodeText(box->AtkTextNode220), NodeText(box->AtkTextNode228));
            }
            Status = "等待当前界面稳定，优先让出其他插件和手动操作。";
            return DialogState.Progress;
        }
        var normalTalk = reading && !skip && !menu && results == null;
        if (normalTalk && last != current && now - changed < PageDelay(fingerprint, ((AddonTalk*)talk)->AtkTextNode228))
        {
            ReadingPage = true;
            Status = "正在按正文字数留出阅读时间。";
            return DialogState.Waiting;
        }
        if (!Stable(skip && !menu && results == null, now - changed, now - submitted, normalTalk))
            return DialogState.Waiting;
        // A rejected reward submission leaves the very same JournalResult on screen.
        // Re-read it before the generic one-shot dialogue guard can mask that feedback.
        if (results != null && PrepareReward((AddonJournalResult*)results, quest, goal, now) is { } reward)
            return reward;
        if (reply is not { Attempt: > 0 } && (last == current || menu && menus.Contains(fingerprint)) ||
            results != null && completeSent ||
            reply is { } answer && answers?.Reserve(answer) != true)
            return now - submitted > 4500
                ? WaitForWindow(now, "等待已提交的窗口变化，未重复点击。", preserveCandidate: true)
                : DialogState.Waiting;

        if (menu)
        {
            var anchor = questionRow;
            storyAt = 0;
            questionRow = -1;
            var isDelivery = deliveryMenu && initial && proof == Proof.RequestedTitle;
            var clicked = isDelivery ? SubmitDeliveryRow(quest, goal, unit, icon != null, choice, fingerprint, now) :
                (proof != Proof.RequestedTitle || Find(title) == unit &&
                    ReadMenu(icon, text, null, out _, out _, out var check, out _) >= 0 && check == fingerprint) &&
                SubmitMenu(unit, sceneList, choice);
            if (!clicked)
            {
                if (reply is { } unsent) answers?.Release(unsent);
#if JOURNAL
                WayJournal.Note("选项已变化未提交", $"任务 {quest.Id} 阶段 {quest.Sequence} 选项 {choice + 1}");
#endif
                return WaitForWindow(now, "剧情选项已变化，等待重新核实。");
            }
            if (isDelivery) openedTitle = current;
            menus.Add(fingerprint);
            wrong = null;
            answers?.TaskSent(reply, now);
            dialogue?.Answered(reply, anchor, goal.Name.Trim(), anchor >= 0 && changedQuestioner);
#if JOURNAL
            WayJournal.Note("选项已提交", $"任务 {quest.Id} 阶段 {quest.Sequence} 界面选项 {choice + 1} 依据 {proof} " +
                $"线索 {reply?.FromClue == true} 重答 {reply?.Attempt ?? 0}");
#endif
            Status = reply switch
            {
                { Attempt: > 0 } => $"本题再次出现，改选未尝试的第 {choice + 1} 项，等待游戏反馈。",
                { FromClue: true } => $"已按任务线索选择第 {choice + 1} 项，等待游戏反馈。",
                _ => $"已提交核实过的第 {choice + 1} 项，等待游戏反馈。",
            };
        }
        else if (results != null)
        {
            completeSent = true;
            if (!Complete((AddonJournalResult*)results, quest, goal))
            {
                completeSent = false;
                return WaitForWindow(now, "交付对象或确认按钮已变化，正在重新核实。");
            }
            Status = "已请求提交任务，等待游戏确认。";
#if JOURNAL
            WayJournal.Note("任务交付已请求", $"任务 {quest.Id} 阶段 {quest.Sequence}");
#endif
        }
        else
        {
            // ReceiveEvent can immediately retire the addon. Capture the two
            // visible nodes now and mark this line only after dispatch succeeds.
            var box = (AddonTalk*)talk;
            var first = NodeText(box->AtkTextNode220);
            var second = NodeText(box->AtkTextNode228);
            if (!Advance(talk, fingerprint))
            {
                // A page that changed just before dispatch is not our click.
                candidate = null;
                Status = "对白已变化，等待下一页或任务进度。";
                return DialogState.Waiting;
            }
            if (Accepting) storyAt = now;
            answers?.TaskPage(now);
            storyPageAt = now;
            LoadText(quest);
            dialogue?.Observed(first, second);
            // A verified adjacent page can pass the question to another
            // participant. The whole menu must still match that precise row.
            var speaker = goal.Name.Trim();
            changedQuestioner = !Accepting && proof == Proof.Continuation &&
                first != speaker && second != speaker && dialogue?.ChangedQuestioner(first, second) == true;
            questionRow = !cinematic && CanAnchor(Accepting, goal.Kind, goal.ObjectId) && speaker.Length > 0 &&
                (first == speaker || second == speaker || changedQuestioner) ? dialogue?.NextQuestionRow ?? -1 : -1;
            movie?.ObserveTalk(now);
            Status = skip ? "正在快速跳过当前任务对白。" : "已请求推进一页对话。";
#if JOURNAL
            WayJournal.Note("对白翻页已请求", $"任务 {quest.Id} 阶段 {quest.Sequence} 依据 {proof} 快速 {skip}");
#endif
        }
        last = current;
        observedTalk = null;
        submitted = now;
        pages++;
        if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 任务 {Quest} 界面 {Window} 第 {Page} 次提交，归属 {Proof}，等待反馈。", quest.Id, title, pages, proof);
        return DialogState.Progress;
    }

    // Level-sync icons are present in Quest.Name but can be omitted by an addon.
    // Keep the original sheet title on the quest, including for reward validation.
    internal static string DisplayTitle(string text) => Normalize(text).TrimStart('\uE0BE').TrimStart();

    internal static bool SameTitle(string a, string b) =>
        DisplayTitle(a) is { Length: > 0 } title && title == DisplayTitle(b);

    internal static int UniqueChoice(string title, string[] labels)
    {
        if (string.IsNullOrWhiteSpace(title)) return -1;
        var match = -1;
        for (var i = 0; i < labels.Length; ++i)
        {
            if (!SameTitle(labels[i], title)) continue;
            if (match >= 0) return -1;
            match = i;
        }
        return match;
    }

    internal static bool CanReply(bool disabled, Proof proof) =>
        !disabled && proof is Proof.Native or Proof.Handler or Proof.Cinematic;

    private static int ReadMenu(AtkUnitBase* icon, AtkUnitBase* text, AtkUnitBase* scene,
        out string[] names, out string question, out int fingerprint, out uint disabled)
    {
        names = [];
        question = "";
        fingerprint = 0;
        disabled = 0;
        var popup = scene != null ? null : icon != null ? &((AddonSelectIconString*)icon)->PopupMenu.PopupMenu :
            &((AddonSelectString*)text)->PopupMenu.PopupMenu;
        var list = scene != null ? ((AddonCutSceneSelectString*)scene)->OptionList : popup->List;
        if (list == null || popup != null && popup->EntryNames == null) return -2;
        var count = list->GetItemCount();
        if (count is < 1 or > 32 || popup != null && popup->EntryCount != count) return -2;
        if (scene != null && ((AddonCutSceneSelectString*)scene)->TextLabel != null)
            question = NodeText(((AddonCutSceneSelectString*)scene)->TextLabel->AtkTextNode);
        if (text != null)
        {
            var heading = NodeText(text->GetTextNodeById(2));
            if (QuestAnswers.Sensitive(heading) || QuestAnswers.Operation(heading)) return -1;
            if (QuestAnswers.ScriptPrompt(heading)) question = heading;
        }
        names = new string[count];
        var hash = new HashCode();
        hash.Add(question);
        for (var i = 0; i < names.Length; ++i)
        {
            var value = popup != null ? popup->EntryNames[i] : list->GetItemLabel(i);
            if (value.Value == null) return -2;
            names[i] = Normalize(MemoryHelper.ReadSeStringNullTerminated((nint)value.Value).TextValue);
            if (names[i].Length == 0) return -2;
            hash.Add(names[i]);
            if (list->GetItemDisabledState(i)) disabled |= 1u << i;
        }
        hash.Add(disabled);
        fingerprint = hash.ToHashCode();
        return count;
    }

    private static bool SubmitMenu(AtkUnitBase* unit, AtkUnitBase* sceneList, int choice)
    {
        if (sceneList != null)
        {
            var list = ((AddonCutSceneSelectString*)sceneList)->OptionList;
            if (list == null || choice >= list->GetItemCount() || list->GetItemDisabledState(choice))
                return false;
            list->DispatchItemEvent(choice, AtkEventType.ListItemClick);
        }
        else
        {
            AtkValue value = new() { Type = AtkValueType.Int, Int = choice };
            unit->FireCallback(1, &value, true);
        }
        return true;
    }

    // A separate state machine for conversations opened by the player. It
    // keeps no addon pointers and never starts a quest or interacts with an NPC.
    internal sealed class FreeDialogue
    {
        private (ulong Owner, uint Area) scope;
        private (string Name, int Hash)? candidate, last;
        private long since, submitted, left;
        private readonly HashSet<(int Question, int Attempt)> replies = [];
        private bool stopped;
        internal uint Quest { get; set; }
        internal QuestAnswers Sheet { get; set; } = new();

        internal void Reset()
        {
            scope = default;
            candidate = last = null;
            since = submitted = left = Quest = 0;
            stopped = false;
            replies.Clear();
            Sheet = new();
        }

        internal void Pause() => candidate = null;
        internal void Stop() { Pause(); stopped = true; }

        internal bool Enter(ulong player, uint area, bool occupied, long now)
        {
            if (scope != default && (player == 0 || area == 0 || scope != (player, area))) Reset();
            if (player == 0 || area == 0) return false;
            scope = (player, area);
            if (!occupied)
            {
                Pause();
                if (left == 0) left = now;
                if (now - left >= 600 && (stopped || submitted != 0 || Quest != 0)) Reset();
                return false;
            }
            left = 0;
            return !stopped;
        }

        internal bool Ready(string name, int hash, long now, int delay, QuestAnswers.Reply? reply)
        {
            var key = (name, hash);
            if (candidate != key) { candidate = key; since = now; return false; }
            if (last == key && reply is not { Attempt: > 0 } || now - since < delay ||
                !Stable(false, now - since, now - submitted, reading: name == "Talk"))
                return false;
            if (reply is { } answer && !replies.Add((answer.Question, answer.Attempt))) return false;
            submitted = now;
            last = key;
            return true;
        }
    }

    internal FreeDialogue Free { get; } = new();

    internal static int FreeChoice(QuestAnswers sheet, string[] labels, string question, int preference,
        bool cinematic, bool disabled, out QuestAnswers.Reply? reply)
    {
        reply = null;
        if (disabled || QuestAnswers.Sensitive(question) || QuestAnswers.Operation(question) ||
            labels.Any(QuestAnswers.Operation)) return -1;
        var exact = sheet.Match(labels, question, preference, out reply);
        if (exact >= 0) return exact;
        // A plain option list can be a shop, destination or activity menu.
        // Only the dedicated cutscene answer window can omit its heading.
        return sheet.VisibleReply(labels, question, preference, out reply, cinematic);
    }

    internal void PollFree(long now, bool advance, bool choose, int preference, bool movie)
    {
        if (!choose || preference == 0) Free.Sheet.ClearAttempt();
        if (Active || !InEvent || AcceptanceBlocker() != null)
        { Free.Sheet.ClearAttempt(); Free.Pause(); return; }
        // Dragging the reading-speed slider must not restart the current page.
        // If a manual click changed pages, Ready will see the new fingerprint.
        if (ReadInput() != InputState.Clear) return;
        var scene = Find("CutSceneSelectString");
        var text = Find("SelectString");
        var icon = Find("SelectIconString");
        if (scene != null || text != null || icon != null)
        {
            // Never advance a Talk window still showing underneath the menu.
            var unit = scene != null ? scene : text != null ? text : icon;
            if (!choose || !ReadyDialogue(unit) || scene != null && (!movie || text != null || icon != null) ||
                text != null && icon != null)
            { Free.Pause(); return; }
            var quest = OfferEvent();
            if (quest == uint.MaxValue) { Free.Pause(); return; }
            if (quest != Free.Quest)
            {
                Free.Pause();
                Free.Quest = quest;
                Free.Sheet = new();
                if (quest != 0 && Data != null)
                {
                    try { ReadScript(quest, Free.Sheet, null, null); }
                    catch (Exception) { Free.Sheet = new(); }
                }
            }
            if (ReadMenu(icon, text, scene, out var names, out var question, out var hash, out var disabled) < 0)
            { Free.Pause(); return; }
            QuestAnswers.Reply? reply = null;
            var index = quest != 0 && icon == null
                ? Free.Sheet.Retry(names, question, preference, -1, now, disabled, out reply) : -1;
            if (index < 0 && !Free.Sheet.IsReopened(names, question))
                index = FreeChoice(Free.Sheet, names, question, preference, scene != null, disabled != 0, out reply);
            if (index < 0 || reply == null) { Free.Pause(); return; }
            if (!Free.Ready(unit->NameString, hash, now, 850, reply)) return;
            if (OfferEvent() != quest || Find(unit->NameString) != unit ||
                ReadMenu(icon, text, scene, out _, out _, out var check, out disabled) < 0 ||
                (disabled & (1u << index)) != 0 || check != hash ||
                !SubmitMenu(unit, scene, index))
            { Free.Stop(); return; }
            Free.Sheet.Sent(reply, now);
            if (Diagnostics?.Invoke() == true)
                log.Information("[WAYFINDER] 日常对话已选择第 {Index} 项。", index + 1);
            return;
        }

        var talk = Find("Talk");
        if (!ReadyDialogue(talk)) { Free.Pause(); return; }
        var box = (AddonTalk*)talk;
        var page = PageHash(box);
        if (page == 0) { Free.Pause(); return; }
        if (choose && Free.Sheet.AwaitingFeedback && Free.Quest != 0 && OfferEvent() == Free.Quest)
            Free.Sheet.Feedback(NodeText(box->AtkTextNode220), NodeText(box->AtkTextNode228), now);
        if (!AutoPage(movie, false, advance)) { Free.Pause(); return; }
        if (!Free.Ready("Talk", page, now, PageDelay(page, box->AtkTextNode228), null)) return;
        if (!Advance(talk, page)) { Free.Pause(); return; }
        if (Diagnostics?.Invoke() == true) log.Information("[WAYFINDER] 日常对话已翻页。");
    }

    private int FindChoice(QuestEntry quest, AtkUnitBase* icon, AtkUnitBase* text, AtkUnitBase* scene,
        Proof proof, int preference, long now, out int fingerprint, out QuestAnswers.Reply? reply)
    {
        reply = null;
        var state = ReadMenu(icon, text, scene, out var names, out var question, out fingerprint, out var disabled);
        if (state < 0) return state;
        if (!Accepting && scene == null && question.Length == 0 && UniqueChoice(quest.Name, names) is >= 0 and var title)
        {
            var popup = icon != null ? &((AddonSelectIconString*)icon)->PopupMenu.PopupMenu :
                &((AddonSelectString*)text)->PopupMenu.PopupMenu;
            return popup->List->GetItemDisabledState(title) ? -1 : title;
        }
        if (proof == Proof.AdjacentQuestion && (text == null || scene != null || icon != null || questionRow < 0))
            return -1;
        if (proof == Proof.AcceptanceStory && (!Accepting || text == null || scene != null || icon != null)) return -1;
        if (Accepting && proof is not (Proof.AdjacentQuestion or Proof.AcceptanceStory) &&
            !CanReply(false, proof)) return -1;
        LoadText(quest);
        answers ??= new();
        return StoryChoice(answers, names, question, preference, proof, questionRow, icon == null,
            out reply, disabled, now);
    }

    internal static int StoryChoice(QuestAnswers sheet, string[] names, string question, int preference,
        Proof proof, int row, bool allowVisible, out QuestAnswers.Reply? reply, uint disabled = 0, long now = 0) =>
        sheet.TaskChoice(names, question, preference, disabled, proof, row, allowVisible, now, out reply);

    private static int PageHash(AddonTalk* talk)
    {
        var hash = new HashCode();
        var length = 0;
        if (talk->AtkTextNode220 != null)
        {
            var speaker = talk->AtkTextNode220->NodeText.AsSpan();
            if (speaker.Length <= 4096) { hash.AddBytes(speaker); length += speaker.Length; }
        }
        if (talk->AtkTextNode228 != null)
        {
            var text = talk->AtkTextNode228->NodeText.AsSpan();
            if (text.Length <= 4096) { hash.AddBytes(text); length += text.Length; }
        }
        return length > 0 ? hash.ToHashCode() : 0;
    }

    private bool SameTalk(AtkUnitBase* box, int expected) =>
        Find("Talk") == box && box->IsReady && box->RootNode != null && box->UiFlagsHideCount == 0 &&
        box->Alpha != 0 && PageHash((AddonTalk*)box) == expected;

    private bool Advance(AtkUnitBase* box, int expected)
    {
        if (Conditions is { } c && (c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78] ||
            c[ConditionFlag.OccupiedInCutSceneEvent])) return false;
        var stage = AtkStage.Instance();
        if (stage == null || !SameTalk(box, expected)) return false;
        AtkEvent click = new()
        {
            Listener = (AtkEventListener*)box, Target = &stage->AtkEventTarget,
            // The host's Talk click sequence uses flags 0x84. Dispatch directly
            // through ReceiveEvent only; this stack event must never be enqueued.
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)0x84 },
        };
        AtkEventData data = default;
        box->ReceiveEvent(AtkEventType.MouseDown, 0, &click, &data);
        // An addon can be reused for another page synchronously inside a
        // callback. Never send the rest of the old click to the new page.
        if (SameTalk(box, expected)) box->ReceiveEvent(AtkEventType.MouseClick, 0, &click, &data);
        if (SameTalk(box, expected)) box->ReceiveEvent(AtkEventType.MouseUp, 0, &click, &data);
        return true;
    }

    private bool ResultEvidence(AddonJournalResult* result, QuestEntry quest, Objective goal)
    {
        if (Accepting || quest.Sequence != byte.MaxValue || !Current(quest) || OtherQuest(quest.Id) ||
            !InEvent || Find("JournalResult") != (AtkUnitBase*)result || string.IsNullOrWhiteSpace(quest.Name)) return false;
        var fw = EventFramework.Instance();
        if (fw != null && (fw->EventState1.EventId.Id == quest.Id || fw->EventState2.EventId.Id == quest.Id))
            return true;
        if (SameTitle(quest.Name, NodeText(result->AtkTextNode250)) ||
            SameTitle(quest.Name, NodeText(result->AtkTextNode258))) return true;
        return goal.Kind == GoalKind.TurnIn && goal.DataId != 0 &&
            Data?.GetExcelSheet<QuestRow>().GetRowOrDefault(quest.Id) is { } row &&
            row.TargetEnd.RowId == goal.DataId && Scene(quest, goal, false, null, out _, false, 0, out _) != Proof.None;
    }

    private bool Complete(AddonJournalResult* result, QuestEntry quest, Objective goal)
    {
        if (!ResultEvidence(result, quest, goal) || Data == null ||
            Data.GetExcelSheet<QuestRow>().GetRowOrDefault(quest.Id) is not { } row ||
            row.Name.ToString() != quest.Name) return false;
        if (Optional(row) && (rewardChoice is not { Confirmed: true } page ||
            !page.Matches(quest.Id, result->AtkUnitBase.Id, objects.LocalPlayer?.ClassJob.RowId ?? 0,
                RewardPreference?.Invoke() ?? QuestRewards.Policy.Smart) ||
            !QuestRewards.SameList(result, page.Options))) return false;
        return PressButton((AtkUnitBase*)result, result->CompleteButton);
    }

    internal static bool RequiredItems(uint quest, uint first, uint second, int count, bool ready) =>
        ready && OwnsRequest(quest, first, second, count);

    internal static bool OwnsRequest(uint quest, uint first, uint second, int count) =>
        quest is > 0x10000 and <= 0x1FFFF && count is >= 1 and <= 5 &&
        (first == quest || second == quest) && !DifferentQuest(quest, first) && !DifferentQuest(quest, second);

    private DialogState ConfirmStory(QuestEntry quest, Objective goal, long now, bool choose)
    {
        const string waiting = "等待当前确认窗口处理完毕，随后核对任务进度。";
        var window = Find("SelectYesno");
        var fw = EventFramework.Instance();
        if (fw == null || window == null || !QuestAnswers.ConfirmationAllowed(choose, InEvent,
                OtherQuest(quest.Id), StoryWindow)) return WaitForWindow(now, waiting);
        var a = fw->EventState1;
        var b = fw->EventState2;
        var target = goal.ObjectId;
        var native = a.EventId.Id == quest.Id || b.EventId.Id == quest.Id;
        if (target != 0 && (OtherActor(fw->SceneGameObjectId.Id, target) ||
            OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target)))
            return WaitForWindow(now, waiting);
        var prompt = (AddonSelectYesno*)window;
        var text = NodeText(prompt->PromptText);
        if (!QuestAnswers.Narrative(text)) return WaitForWindow(now, waiting);
        LoadText(quest);
        if (answers == null || dialogue == null) return WaitForWindow(now, waiting);
        // The player or another plugin can advance the verified page first.
        if (observedTalk is { } prior && verified != Proof.None)
        {
            dialogue.Observed(prior.First, prior.Second);
            observedTalk = null;
            observedAt = storyPageAt = now;
        }
        var close = Nearby(goal, true, out var address, out var replaced);
        if (replaced) return WaitForWindow(now, waiting);
        var next = storyPageAt == 0 ? -1 : dialogue.NextQuestionRow;
        var bound = native || close && Handler(fw, quest.Id, address,
            target != 0 && (fw->SceneGameObjectId.Id == target || a.ObjectId.Id == target || b.ObjectId.Id == target));
        var adjacent = AdjacentQuestion(next, now - storyPageAt, InEvent, close, false,
            a.EventId.Id, b.EventId.Id) ? next : -1;
        // A native event may disambiguate the owner, never two identical
        // questions. An adjacent row with exact text can resolve a duplicate.
        if (bound && close && next >= 0 && now - storyPageAt is >= 0 and <= 4500 &&
            answers.StoryConfirmation(text, next, true) == next) adjacent = next;
        var row = answers.StoryConfirmation(text, adjacent, bound);
        if (row < 0) return WaitForWindow(now, waiting);
        var fingerprint = HashCode.Combine(window->Id, (nint)window, text, row);
        var current = ("SelectYesno", fingerprint);
        if (last == current || menus.Contains(fingerprint))
            return WaitForWindow(now, "已确认剧情，等待窗口关闭，未重复提交。");
        if (candidate != current)
        {
            candidate = current;
            changed = now;
            Status = "已核实本任务剧情确认，等待窗口稳定。";
            return DialogState.Waiting;
        }
        if (!Stable(false, now - changed, now - submitted)) return DialogState.Waiting;
        if (ReadInput() != InputState.Clear || Find("SelectYesno") != window || !StoryWindow ||
            !InEvent || OtherQuest(quest.Id) || !CurrentDialogue(quest) || NodeText(prompt->PromptText) != text ||
            prompt->YesButton == null || !prompt->YesButton->IsEnabled || prompt->YesButton->OwnerNode == null ||
            !prompt->YesButton->OwnerNode->AtkResNode.IsVisible()) return WaitForWindow(now, waiting);
        var reply = new QuestAnswers.Reply(row, row + 1);
        if (!answers.Reserve(reply)) return WaitForWindow(now, "已处理过这条剧情确认，等待游戏反馈。");
        if (!PressButton(window, prompt->YesButton))
            return WaitForWindow(now, "剧情确认按钮暂不可用，等待窗口更新。");
        last = current;
        menus.Add(fingerprint);
        dialogue.Answered(reply, row, goal.Name.Trim(), false);
        seen = responded = true;
        questionRow = -1;
        storyAt = closed = 0;
        submitted = now;
        pages++;
        Status = "已确认继续本任务剧情，等待游戏反馈。";
#if JOURNAL
        WayJournal.Note("剧情确认已提交", $"任务 {quest.Id} 阶段 {quest.Sequence}");
#endif
        if (Diagnostics?.Invoke() != false)
            log.Information("[WAYFINDER] 任务 {Quest} 阶段 {Stage} 已确认剧情，文本行 {Row}，归属 {Source}。",
                quest.Id, quest.Sequence, row, adjacent >= 0 ? "相邻对白" : "任务事件");
        return DialogState.Progress;
    }

    private DialogState ConfirmGate(Objective goal, long now)
    {
        if (gateSent) return WaitForWindow(now, "等待入口确认窗口关闭，未重复提交。");
        var window = Find("SelectYesno");
        if (now - started > 12000 || !Nearby(goal, true, out _, out _) ||
            Protected.Any(name => name != "SelectYesno" && name != "SelectYesNo" && Find(name) != null) ||
            Find("JournalResult") != null || Find("SelectString") != null || Find("SelectIconString") != null)
            return WaitForWindow(now, "正在复核入口与当前窗口，未确认传送。");
        if (!ReadyDialogue(window)) return DialogState.Waiting;
        var prompt = (AddonSelectYesno*)window;
        var text = NodeText(prompt->PromptText);
        if (!AreaGate.Confirm(goal, text)) return WaitForWindow(now, "确认框与当前入口不符，正在复核。");
        var current = ("SelectYesno", HashCode.Combine(window->Id, text));
        if (candidate != current) { candidate = current; changed = now; return DialogState.Waiting; }
        if (!Stable(false, now - changed, now - submitted)) return DialogState.Waiting;
        gateSent = seen = true;
        if (!PressButton(window, prompt->YesButton))
        {
            gateSent = false;
            return WaitForWindow(now, "区域入口确认按钮暂不可用，正在复核。");
        }
        submitted = now;
        Status = goal.Kind == GoalKind.Talk ? $"已确认剧情入口，等待进入区域 {goal.GateTo}。" :
            $"已请求{goal.Name}，等待换区。";
#if JOURNAL
        WayJournal.Note("区域入口已确认", $"区域 {goal.GateTo} 表号 {goal.DataId}");
#endif
        return DialogState.Progress;
    }

    // Filling a slot and actually submitting the request are separate steps.
    // Only the game's enabled button can authorize the final submission.
    private DialogState HandOver(QuestEntry quest, Objective goal, long now)
    {
        var window = Find("Request");
        var fw = EventFramework.Instance();
        if (fw == null || !Current(quest) || !InEvent || !ReadyDialogue(window) || Blocker(true) != null ||
            Find("JournalResult") != null || Find("SelectString") != null || Find("SelectIconString") != null ||
            Find("CutSceneSelectString") != null || Find("Talk") != null)
            return WaitForWindow(now, "正在核实物品交付窗口。");
        var request = (AddonRequest*)window;
        var button = request->HandOverButton;
        if (cancellingEmpty) return WaitForEvidence("已请求关闭空交付窗口，等待游戏确认。");
        if (requestSent) return WaitForWindow(now, "等待物品窗口关闭，未重复提交。");
        // If the player cancelled the reward page, a new Request may represent returned items.
        // A still-filled old window is not a new authorization to deliver them again.
        if (HandInAlreadySent?.Invoke() == true && button != null && button->IsEnabled && !filledAfterReturn)
            return WaitForEvidence("此前已交付物品，正在核对游戏是否退回道具。");
        var first = fw->EventState1.EventId.Id;
        var second = fw->EventState2.EventId.Id;
        if (button == null) return WaitForEvidence("等待交付按钮加载。");
        var plan = ReadRequest(quest, goal, request, first, second, fw->SceneGameObjectId.Id,
            button->IsEnabled, out var fingerprint);
        switch (plan.Step(button->IsEnabled, requestSent))
        {
            case RequestStep.Wait:
                fill = default;
                return WaitForEvidence("正在核对交付清单、任务道具归属和交付人。");
            case RequestStep.Fill:
                return FillQuestItems(quest, request, plan, now);
        }
        fill = default;
        if (Find("ContextIconMenu") != null) return WaitForEvidence("等待物品选择结束。");
        var current = ("Request", fingerprint);
        if (candidate != current) { candidate = current; changed = now; return DialogState.Waiting; }
        if (!Stable(false, now - changed, now - submitted)) return DialogState.Waiting;
        requestSent = seen = true;
        if (!PressButton(window, button))
        {
            requestSent = false;
            return WaitForWindow(now, "物品交付按钮暂不可用，正在复核。");
        }
        submitted = now;
        Status = "已提交本任务已放齐的物品，等待游戏反馈。";
#if JOURNAL
        WayJournal.Note("物品交付已提交", $"任务 {quest.Id} 阶段 {quest.Sequence}");
#endif
        return DialogState.Progress;
    }

    private static bool PressButton(AtkUnitBase* window, AtkComponentButton* button)
    {
        if (button == null || !button->IsEnabled || button->OwnerNode == null ||
            !button->OwnerNode->AtkResNode.IsVisible()) return false;
        var ev = button->OwnerNode->AtkResNode.AtkEventManager.Event;
        for (var i = 0; ev != null && i < 16; i++, ev = ev->NextEvent)
        {
            if (ev->Listener != (AtkEventListener*)window ||
                ev->State.EventType is not (AtkEventType.ButtonClick or AtkEventType.MouseClick)) continue;
            window->ReceiveEvent(ev->State.EventType, (int)ev->Param, ev, null);
            return true;
        }
        return false;
    }
}
