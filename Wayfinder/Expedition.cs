using System.Numerics;

namespace Wayfinder;

internal enum Journey { Idle, Planning, Travelling, Verifying, Paused, Complete, SceneLoad, AwaitProgress, WaitingForUi, Recovering }
internal enum Intent { Wait, Travel, Use, Watch }
internal enum RouteMode { Continuous, OneStep, Lead }
internal readonly record struct Decision(Intent Intent, Objective? Goal, string Reason, bool Adjust = false);

// Wait for a stable UI before releasing a queued start or resuming a route.
// Visibility alone never authorizes an interaction or changes journal progress.
internal enum UiStep { Normal, Hold, Resume, Cancel }
internal sealed class ScreenWait
{
    private long until, restored;
    internal bool Active => until != 0;
    internal void Reset() => until = restored = 0;
    internal UiStep Check(long now, bool blocked, bool enabled, ulong owner, ulong current, bool story = false)
    {
        if (!blocked && !Active) return UiStep.Normal;
        if (!enabled || owner == 0 || current != owner) return UiStep.Cancel;
        // A still-playing story is evidence of activity, even when skipping
        // is disabled. An unrelated hidden HUD retains the original timeout.
        if (Active && now >= until && !(blocked && story)) return UiStep.Cancel;
        if (blocked)
        {
            if (!Active || story) until = now + 180000;
            restored = 0;
            return UiStep.Hold;
        }
        if (restored == 0) restored = now;
        if (now - restored < 550) return UiStep.Hold;
        Reset();
        return UiStep.Resume;
    }
}

/// <summary>The planner never issues input. Only verified live journal state may advance a step.</summary>
internal sealed class Expedition
{
    internal Journey State { get; private set; }
    internal bool Active => State is Journey.Planning or Journey.Travelling or Journey.Verifying or Journey.SceneLoad or Journey.AwaitProgress or Journey.WaitingForUi or Journey.Recovering;
    // A substep can stop while the player still owns an unfinished objective.
    // This flag survives missing journal rows, scene timeouts and a cancelled route.
    internal bool Requested { get; private set; }
    internal bool NeedsRecovery => Requested && !Active && State == Journey.Paused;
    internal static bool OwnsCharacter(ulong owner, ulong current, bool loggedIn, bool loggingOut) =>
        owner != 0 && owner == current && loggedIn && !loggingOut;
    internal bool ReceiptPending => submitted || used.Any(g => g.EventItemId != 0 || g.Kind == GoalKind.TurnIn || g.GateTo != 0);
    internal string Status { get; private set; } = "选择一项已接任务，查看当前步骤。";
    internal uint QuestId { get; private set; }
    internal int Steps { get; private set; }
    internal RouteMode Mode { get; private set; }
    internal Objective? Locked { get; private set; }
    internal int Revision { get; private set; }
    internal bool Expired(long now) => now >= limit;
    private readonly List<Objective> used = [];
    internal bool Tried(Objective candidate) => AlreadyUsed(used, candidate);
    // A request is not proof of completion. Keep the last live dispatch
    // while rechecking the same step so a late journal update wins a retry.
    private Objective? requested;
    private sealed record Group(byte Sequence, ulong Stamp, HashSet<uint> Finished);
    private readonly Dictionary<uint, Group> groups = [];
    private ulong groupOwner;
    private bool sawDialogue, observed;
    private Objective? unconfirmed;
    private (Objective Target, Vector3 Position)? sidestep;
    private int retries, reopened;
    internal bool WaitingToReopen(long now) => deliveryRetry && State == Journey.Planning && reopened > 0 && now < next;
    private bool deliveryRetry;
    internal bool DeliveryAttemptsExhausted => deliveryRetry && reopened >= 4 && State == Journey.Planning;
    private bool submitted;
    private Objective? rewardActor;
    internal bool HandInAlreadySent { get; private set; }
    internal static bool Repeatable(Objective goal) =>
        goal is { Kind: GoalKind.Talk or GoalKind.Interact, GateTo: 0, EventItemId: 0 };

    private void Protect(Objective goal)
    {
        if (!AlreadyUsed(used, goal)) used.Add(goal);
    }

    internal void MarkRequested(long now)
    {
        if (State != Journey.Verifying || Locked is not { } goal) return;
        requested = goal;
        atGoal = now;
        Status = "已请求交互，等待游戏反馈。";
        if (!Repeatable(goal)) Protect(goal);
    }

    internal void MarkSubmitted()
    {
        if (State != Journey.Verifying || Locked is not { } goal) return;
        submitted = true;
        Protect(goal);
    }
    // Reaching the verified reward page acknowledges Request, not quest completion.
    // Retain the item receipt separately when we later have to reopen this NPC.
    internal void MarkRewardWindow(bool itemsSubmitted)
    {
        if (!Active || Mode == RouteMode.Lead || sequence != byte.MaxValue) return;
        HandInAlreadySent |= itemsSubmitted;
        if (State == Journey.Verifying && Locked is { Kind: GoalKind.TurnIn, GateTo: 0, EventItemId: 0 } actor)
            rewardActor = actor;
    }

    private void ReleaseTurnIn(Objective actor)
    {
        used.RemoveAll(g => Same(g, actor));
        requested = rewardActor = null;
        submitted = false;
    }

    private bool interruptedTravel;
    private bool replanAfterLoad;

    internal void ObserveJournal(ulong character, QuestEntry[] quests)
    {
        if (character == 0 || character != groupOwner) groups.Clear();
        groupOwner = character;
        if (groups.Count == 0) return;
        foreach (var (id, group) in groups)
            if (!quests.Any(q => q.Id == id && q.Sequence == group.Sequence)) groups.Remove(id);
    }

    internal Objective[] Remaining(QuestEntry quest, ulong stamp, Objective[] goals)
    {
        // Release item receipts only after a stable journal change has
        // established the next hunt or removed that NPC from the verified group.
        if (Active && Current(quest, stamp) && !submitted && used.Count > 0)
        {
            if (goals is [{ Kind: GoalKind.Fight, ProgressVerified: true, RewardItemId: > 0 } hunt])
                used.RemoveAll(g => g.EventItemId != 0 && g.RewardItemId == hunt.RewardItemId);
            else if (goals.Length > 0 && goals.All(g => g is { AllRequired: true, ProgressVerified: true, EventItemId: > 0 }))
                used.RemoveAll(g => g.AllRequired && g.EventItemId == goals[0].EventItemId &&
                    !goals.Any(live => live.DataId == g.DataId));
        }
        if (!groups.TryGetValue(quest.Id, out var group)) return goals;
        if (stamp == 0 || quest.Sequence != group.Sequence || stamp != group.Stamp)
        {
            // An active journal read can change transiently before Advance.
            if (!Active || quest.Id != QuestId) groups.Remove(quest.Id);
            return goals;
        }
        // A verified list of pending actors overrides any local inference.
        if (goals.Any(g => g.ProgressVerified))
        {
            foreach (var g in goals) group.Finished.Remove(g.DataId);
            return goals;
        }
        return goals.Where(g => !g.AllRequired || !group.Finished.Contains(g.DataId)).ToArray();
    }
    private ushort zone;
    internal bool CrossZones { get; set; }
    private byte sequence;
    private ulong progress;
    private long next, limit, atGoal, pendingSince, missingSince;
    private ulong observedProgress;
    private byte observedSequence;
    private long sceneDeadline;
    private ushort observedZone;
    private ulong sceneOwner;

    internal void Start(QuestEntry quest, ulong stamp, ushort territory, RouteMode mode, long now, bool waitForUi = false)
    {
        if (Active) return;
        QuestId = quest.Id;
        rewardActor = null;
        HandInAlreadySent = false;
        Requested = quest.Id != 0;
        zone = territory;
        Mode = mode;
        journalGap = null;
        Steps = 0;
        if (quest.Id == 0 || quest.Sequence == 0 || territory == 0 || stamp == 0)
        {
            Pause("任务状态尚未就绪，请重新读取。");
            return;
        }
        used.Clear();
        requested = unconfirmed = null;
        retries = reopened = 0;
        submitted = false;
        interruptedTravel = replanAfterLoad = false;
        Plan(quest.Sequence, stamp, now);
        if (waitForUi)
        {
            State = Journey.WaitingForUi;
            Status = "等待过场或游戏界面恢复，随后重新核对所选任务。";
        }
    }

    private void Plan(byte seq, ulong stamp, long now)
    {
        // Recovery can bypass AfterDialogue when a window disappears during a hold.
        if (rewardActor is { } actor) ReleaseTurnIn(actor);
        Revision++;
        Locked = null;
        sawDialogue = observed = false;
        sidestep = null;
        if (sequence != seq || progress != stamp)
        {
            HandInAlreadySent = false;
            reopened = 0;
            requested = null;
            submitted = false;
            used.RemoveAll(g => g.Alternatives || g.Drop != null);
        }
        if (sequence != seq) used.Clear();
        sequence = seq;
        progress = stamp;
#if JOURNAL
        WayJournal.Note("阶段核对", $"任务 {QuestId} 阶段 {sequence} 已推进 {Steps} 步");
#endif
        atGoal = pendingSince = missingSince = huntContactUntil = 0;
        next = now + 400;
        limit = now + 180_000;
        State = Journey.Planning;
        Status = "正在核对任务阶段与当前目标。";
    }

    // A pending request can lose its live object before Begin. No interaction
    // was sent, including for turn-ins and scenery, so do not consume it.
    internal void NotSent()
    {
        if (State == Journey.Verifying && Locked is { } target && !submitted && !observed && !sawDialogue)
        {
            requested = null;
            used.RemoveAll(g => Same(g, target));
        }
    }

    internal void ItemUnavailable(long now, string reason, bool batch)
    {
        if (State != Journey.Verifying || submitted || Locked is not { EventItemId: > 0 }) return;
        // A rejected action has no receipt. After two short retries, leave
        // enough idle time for a batch to move on, without consuming this NPC.
        NotSent();
        Recheck(now, reason);
        deliveryRetry = false;
        reopened = Math.Min(5, reopened + 1);
        next = now + (batch && reopened > 2 ? 20_000 : 1500 << (reopened - 1));
    }

    internal void ObserveResponse()
    {
        if (State != Journey.Verifying || observed || Locked is not { } goal) return;
        observed = true;
        Protect(goal);
    }

    internal bool NeedsSidestep(Objective target, Vector3 player) =>
        sidestep is { } previous && SameSite(previous.Target, target) &&
        Vector3.DistanceSquared(player, previous.Position) < .64f;

    internal void NoResponse(long now, Vector3 from)
    {
        if (State != Journey.Verifying || Locked is not { } target || !Repeatable(target) ||
            submitted || observed || sawDialogue) return;
        Recheck(now, "交互未收到反馈。", retry: true);
        if (retries <= 2) sidestep = (target, from);
    }

    // A closed NPC conversation is not a hand-in. Only release this actor
    // after the UI has closed and a live journal recheck found no progress.
    internal Decision AfterDialogue(long now, bool batch, uint deliveryRecipient = 0)
    {
        if ((!submitted || rewardActor != null) && State == Journey.Verifying && Mode != RouteMode.Lead &&
            Locked is { GateTo: 0 } actor && (actor.Kind == GoalKind.TurnIn ||
            actor.Kind == GoalKind.Talk && deliveryRecipient != 0 && actor.DataId == deliveryRecipient && actor.EventItemId == 0))
        {
            var rewardClosed = rewardActor != null;
            ReleaseTurnIn(actor);
            Plan(sequence, progress, now);
            deliveryRetry = true;
            reopened = Math.Min(5, reopened + 1);
            var seconds = batch && reopened > 2 ? 20 : Math.Min(60, 4 << (reopened - 1));
            next = now + seconds * 1000;
            return Wait(rewardClosed
                ? $"奖励窗口已关闭，任务仍未完成。{seconds} 秒后重新核实交付人和奖励。"
                : $"对话已结束，尚未提交交付。{seconds} 秒后重新核实交付人和任务条件。");
        }
        return Recheck(now, submitted ? "已提交操作，等待游戏进度更新。" : "交互已结束，重新核对任务目标。");
    }

    internal bool TryAnotherSite(Objective[] goals, long now)
    {
        if (Mode == RouteMode.Lead || !Active || Locked is not { Kind: GoalKind.Interact or GoalKind.Fight } old ||
            !old.Alternatives && old.Drop == null ||
            !goals.Any(g => (g.Alternatives || g.Drop != null) && g.Territory == old.Territory && CanAct(g, old.Territory) &&
                !Same(g, old) && !AlreadyUsed(used, g))) return false;
        if (!AlreadyUsed(used, old)) used.Add(old);
        Recheck(now, "当前位置未找到目标，改查同一阶段的其他候选。");
        return true;
    }

    // Keep control of the same journal entry during recoverable gaps. An
    // unanswered plain request can be retried. Leave a longer uninterrupted
    // wait after three misses so the batch can defer the quest if still idle.
    internal Decision Recheck(long now, string reason, bool retry = false)
    {
        if (!Active) return new(Intent.Wait, null, Status);
        if (Mode == RouteMode.Lead) return Stop(reason);
        var again = retry && !submitted && !observed && !sawDialogue && Locked is { } goal && Repeatable(goal);
        Plan(sequence, progress, now);
        if (!again)
        {
            next = now + 900;
            return Wait(reason + " 正在重新查找。");
        }
        retries = Math.Min(5, retries + 1);
        var delay = retries switch { 1 => 2500, 2 => 5000, 3 => 20000, 4 => 40000, _ => 60000 };
        next = now + delay;
        return Wait($"{reason} {delay / 1000f:0.#} 秒后核实进度、目标和站位再试。");
    }

    // A held quest owns its ID, mode and last confirmed progress, never the
    // old game object or movement route. A first launch may have no stamp yet.
    private bool heldInteraction;
    internal void Hold(uint quest, RouteMode mode, string reason)
    {
        if (quest == 0 || Active && quest != QuestId) return;
        Requested = true;
        if (State != Journey.Recovering)
        {
            heldInteraction = State == Journey.Verifying;
            if (QuestId != quest || State == Journey.Idle)
            {
                QuestId = quest;
                rewardActor = null;
                HandInAlreadySent = false;
                sequence = 0;
                progress = 0;
                Steps = retries = reopened = 0;
                requested = null;
                submitted = false;
                used.Clear();
                Locked = null;
            }
            Mode = mode;
            Revision++;
            State = Journey.Recovering;
        }
        Status = reason;
    }

    internal bool ResumeHeld(QuestEntry? item, ulong stamp, ushort area, long now, bool completed)
    {
        if (State != Journey.Recovering || area == 0) return false;
        if (item == null)
        {
            if (completed) Pause("游戏已确认任务完成。", true);
            return completed;
        }
        if (item.Id != QuestId || stamp == 0 || item.Sequence == 0) return false;
        zone = area;
        journalGap = null;
        interruptedTravel = replanAfterLoad = false;
        if (progress != 0 && !Current(item, stamp))
        {
            if (heldInteraction) State = Journey.Verifying;
            Advance(item.Sequence, stamp, now);
        }
        else
        {
            // Only a fresh interaction may be planned. A verified multi-actor
            // list and journal progress remain authoritative across retries.
            if (!submitted && Locked is { } prior) used.RemoveAll(g => Same(g, prior));
            unconfirmed = null;
            retries = 0;
            Plan(item.Sequence, stamp, now);
        }
        return true;
    }

    internal void Pause(string reason, bool complete = false)
    {
        if (complete) Requested = false;
        if (!Requested)
        {
            rewardActor = null;
            HandInAlreadySent = false;
        }
        Revision++;
        Locked = null;
        if (complete) groups.Remove(QuestId);
        State = complete ? Journey.Complete : Journey.Paused;
        Status = reason;
    }

    internal void Cancel(string reason)
    {
        Requested = false;
        Pause(reason);
    }

    internal bool RestoreRequest()
    {
        if (!NeedsRecovery) return false;
        Hold(QuestId, Mode, Status);
        return true;
    }

    internal void Clear()
    {
        if (Active) return;
        Requested = false;
        QuestId = 0;
        rewardActor = null;
        HandInAlreadySent = false;
        Steps = 0;
        State = Journey.Idle;
        Status = "仅分析 · 等待启动";
        Locked = null;
    }

    internal static bool Valid(Vector3 p) => float.IsFinite(p.LengthSquared()) &&
        Math.Abs(p.X) < 10000 && Math.Abs(p.Z) < 10000 && Math.Abs(p.Y) < 10000;

    internal static bool CanAct(Objective o, ushort territory) =>
        o.Confidence is >= 80 and <= 100 && territory != 0 && o.Territory == territory &&
        (o.EventItemId == 0 || !o.AllRequired || o.ProgressVerified) &&
        Valid(o.Position) && o.Position != Vector3.Zero &&
        (o.Kind == GoalKind.Visit || o is { Kind: GoalKind.Fight, DataId: 0, ObjectId: 0 } ||
         o is { Kind: GoalKind.Emote, Emote.Id: > 0, EventItemId: 0, GateTo: 0 } &&
            (o.Emote.Aim switch
            {
                EmoteAim.Npc => o.DataId is >= 1000000 and < 2000000,
                EmoteAim.Scenery => o.DataId is >= 2000000 and < 3000000,
                EmoteAim.Point => o.DataId == 0 && o.ObjectId == 0 && o.Emote.Radius > 0,
                _ => false
            }) ||
         o.DataId != 0 && o.Kind is GoalKind.Talk or GoalKind.TurnIn or GoalKind.Interact);

    internal static bool Same(Objective a, Objective b) =>
        a.GroundUse == b.GroundUse && a.Probe == b.Probe && (!a.Probe || a.Marker == b.Marker && a.Position == b.Position) &&
        (a.InstructionOrder == 0 && b.InstructionOrder == 0 ||
         a.InstructionOrder == b.InstructionOrder && a.Marker == b.Marker) &&
        a.Territory == b.Territory && a.Kind == b.Kind && a.DataId == b.DataId && a.EventItemId == b.EventItemId &&
        a.Drop == b.Drop && a.Emote == b.Emote &&
        (a.ObjectId != 0 && b.ObjectId != 0 ? a.ObjectId == b.ObjectId :
            Vector3.DistanceSquared(a.Position, b.Position) <= 36);

    internal static Objective? Choose(Objective[] goals, ushort territory, Vector3 player, Objective? locked = null, List<Objective>? exclude = null)
    {
        Objective? best = null;
        var score = float.PositiveInfinity;
        foreach (var o in goals)
        {
            if (!CanAct(o, territory) || locked != null && !Same(o, locked)) continue;
            if (exclude != null && AlreadyUsed(exclude, o)) continue;
            var value = Vector3.Distance(player, o.Position) + (100 - o.Confidence) * 1.5f +
                (o.ObjectId == 0 ? 4 : 0);
            if (best != null && best.AllRequired && o.AllRequired && best.Marked != o.Marked)
            {
                if (!o.Marked) continue;
            }
            else if (best is { Kind: GoalKind.Interact } && (best.AllRequired && o.AllRequired ||
                best.Alternatives && o.Alternatives) &&
                o.Kind == GoalKind.Interact && (best.ObjectId == 0) != (o.ObjectId == 0))
            {
                // Previously collected items can still have a map marker but no usable object.
                if (o.ObjectId == 0) continue;
            }
            else if (value >= score) continue;
            best = o;
            score = value;
        }
        return best;
    }

    // A respawn or refreshed object table may assign a new instance ID to the same point.
    private static bool SameSite(Objective prior, Objective candidate) =>
        Same(prior, candidate) || prior.Drop == candidate.Drop && prior.InstructionOrder == candidate.InstructionOrder &&
        prior.DataId == candidate.DataId && prior.Territory == candidate.Territory &&
        Vector3.DistanceSquared(prior.Position, candidate.Position) <= 36;

    private static bool AlreadyUsed(List<Objective> used, Objective candidate)
    {
        foreach (var prior in used)
            if (SameSite(prior, candidate)) return true;
        return false;
    }

    internal Objective? Preview(Objective[] goals, ushort territory, Vector3 player)
    {
        // Coordinates in different territories are not comparable. Prefer a usable local
        // objective. Never pay to resolve an ambiguity between remote candidates.
        var local = Choose(goals, territory, player, Locked, Active ? used : null);
        if (local != null || !CrossZones || territory == 0 || !Valid(player)) return local;
        Objective? remote = null;
        foreach (var g in goals)
        {
            if (g.Territory == territory || !CanAct(g, g.Territory) ||
                (Locked != null && !Same(g, Locked)) || (Active && AlreadyUsed(used, g))) continue;
            if (remote != null)
            {
                // A set of alternatives also shares one verified destination.
                if (!(remote.AllRequired && g.AllRequired || remote.Alternatives && g.Alternatives) ||
                    remote.Territory != g.Territory ||
                    remote.Kind != g.Kind || g.Kind is not (GoalKind.Talk or GoalKind.Interact or GoalKind.Fight)) return null;
                if (remote.Marked != g.Marked ? remote.Marked :
                    (remote.Drop?.Marker ?? remote.DataId) <= (g.Drop?.Marker ?? g.DataId)) continue;
            }
            remote = g;
        }
        return remote;
    }

    internal Objective? ForMode(RouteMode mode, Objective[] goals, ushort territory, Vector3 player)
    {
        var target = Preview(goals, territory, player);
        if (target != null || territory == 0 || !Valid(player)) return target;
        if (mode != RouteMode.Lead)
        {
            // Move to a verified objective before the NPC or event object
            // loads. A location never grants permission to click an object.
            var site = goals.Where(g => g.Confidence is >= 70 and < 80 && g.Territory == territory &&
                g.Kind is GoalKind.Special or GoalKind.Fight or GoalKind.Unknown &&
                Valid(g.Position) && g.Position != Vector3.Zero && (Locked == null || Same(g, Locked)) &&
                (!Active || !AlreadyUsed(used, g)))
                .OrderByDescending(g => g.Marked).ThenBy(g => Vector3.DistanceSquared(player, g.Position))
                .FirstOrDefault();
            if (site != null) return site;
        }
        // Several active search circles can share a destination map. Choose
        // one stable entry marker, then rank the unfinished sites after arrival.
        if (mode == RouteMode.Continuous && CrossZones && goals.Length > 1 &&
            goals[0].Territory != 0 && goals[0].Territory != territory &&
            goals.All(s => s.Territory == goals[0].Territory && s is
                { Marked: true, Kind: GoalKind.Unknown, DataId: 0, SearchRadius: > 0, Confidence: >= 70 and < 80 } &&
                Valid(s.Position) && s.Position != default))
            return goals.Where(s => (Locked == null || Same(s, Locked)) && (!Active || !AlreadyUsed(used, s)))
                .OrderBy(s => s.Position.X).ThenBy(s => s.Position.Z).ThenBy(s => s.Position.Y).FirstOrDefault();
        if (mode == RouteMode.OneStep || goals.Length != 1) return null;
        var g = goals[0];
        // A destination alone can authorize a user-requested walk, never an
        // interaction. Remote or area-only hints also need a live quest marker.
        if (g.Territory == 0 || !Valid(g.Position) || g.Position == Vector3.Zero ||
            g.Confidence is < 50 or > 79 || Locked != null && !Same(g, Locked) ||
            g.Territory != territory && (!CrossZones || !g.Marked)) return null;
        if (mode == RouteMode.Continuous && (!g.Marked || Active && AlreadyUsed(used, g))) return null;
        return g.Kind switch
        {
            GoalKind.Special when g.DataId != 0 => g,
            GoalKind.Fight or GoalKind.Unknown when g.Marked => g,
            _ => null,
        };
    }

    internal string Reason(RouteMode mode, Objective[] goals, ushort territory, Vector3 player)
    {
        if (goals.Length == 0) return "没有可核实的任务地点，请查看游戏任务日志。";
        if (!CrossZones && goals.All(g => g.Territory != 0 && g.Territory != territory))
            return "目标在外区，请开启自动换区或手动前往。";
        if (goals.Any(g => g.Confidence < 50)) return "任务栏与地图标记不一致，等待刷新。";
        if (goals.Length > 1) return "存在多个未确定的候选地点，等待本阶段的任务标记。";
        if (mode != RouteMode.Lead && ForMode(RouteMode.Lead, goals, territory, player) != null)
            return $"只能确认位置。{goals[0].Evidence}，可选择「仅带路」。";
        return "此阶段缺少可信目标，请在游戏中追踪任务或手动推进。";
    }

    internal bool Current(QuestEntry quest, ulong stamp) =>
        quest.Id == QuestId && quest.Sequence == sequence && stamp == progress;

    internal void ShoppingLeg(Objective destination)
    {
        Locked = destination;
        State = Journey.Travelling;
        Status = $"采购交付品，正在前往{destination.Name}。";
    }

    internal void ReturnFromShopping(ushort territory, long now)
    {
        if (State is not (Journey.Planning or Journey.Travelling) || territory == 0) return;
        zone = territory;
        Plan(sequence, progress, now);
    }

    // A cutscene can transport the character without an active navigation route.
    // Wait without sending input. A new territory never counts as quest progress.
    internal bool AtGate => Locked is { GateTo: > 0 } gate &&
        (State == Journey.Verifying || gate.Kind == GoalKind.Visit && State == Journey.Travelling);

    internal bool BeginSceneLoad(bool owned, ulong character, long now, bool waitForScreen = false)
    {
        if (!owned || character == 0 || Mode == RouteMode.Lead || !Active || State == Journey.SceneLoad) return false;
        replanAfterLoad = AtGate || State != Journey.Verifying && !(State == Journey.Travelling && Locked?.Kind == GoalKind.Visit);
        sceneDeadline = now + (waitForScreen ? 180_000 : 45_000);
        sceneOwner = character;
        pendingSince = 0;
        State = Journey.SceneLoad;
        Status = "当前任务剧情正在转场，等待角色和日志恢复。";
        return true;
    }

    internal bool CheckSceneLoad(ulong character, ushort territory, QuestEntry? quest, ulong stamp,
        bool complete, long now, Vector3? landing = null)
    {
        if (State != Journey.SceneLoad) return false;
        if (now >= sceneDeadline) { Pause("剧情转场后未能确认任务进度，已停止。"); return false; }
        if (character != 0 && character != sceneOwner || quest != null && quest.Id != QuestId)
        { Pause("转场前后的角色或任务不同，已停止。"); return false; }
        if (character == 0 || territory == 0 || (quest == null ? !complete :
            stamp == 0 || !replanAfterLoad && territory != zone && Current(quest, stamp)))
        {
            pendingSince = 0;
            return false;
        }
        // The factory's internal warp can briefly restore the old location
        // between two loading flags. The territory number is unchanged.
        if (Locked is { GateTo: 896, Territory: 896, DataId: 2010879 } &&
            (landing is not { } point || !FactoryLink.AtFirstArea(point)))
        {
            pendingSince = 0;
            return false;
        }
        if (Locked is { GateTo: > 0 } gate && territory != gate.GateTo)
        {
            if (territory != zone) Pause("已抵达其他区域，停止当前入口行程。");
            pendingSince = 0;
            return false;
        }
        byte seq = quest?.Sequence ?? 0;
        if (pendingSince == 0 || observedZone != territory || observedProgress != stamp || observedSequence != seq)
        {
            observedZone = territory;
            observedProgress = stamp;
            observedSequence = seq;
            pendingSince = now;
            return false;
        }
        if (now - pendingSince < 550) return false;
        pendingSince = 0;
        if (complete && quest == null) { Pause("游戏已确认任务完成。", true); return false; }
        if (quest == null) return false;
        if (Current(quest, stamp) && replanAfterLoad)
        {
            zone = territory;
            replanAfterLoad = false;
            Plan(seq, stamp, now);
            Status = "转场结束，按当前任务重新规划。";
        }
        else if (Current(quest, stamp))
        {
            State = Locked?.Kind == GoalKind.Visit ? Journey.Travelling : Journey.Verifying;
            atGoal = now;
            Status = "已回到原地图，继续核对当前交互。";
        }
        else
        {
            zone = territory;
            Advance(seq, stamp, now);
        }
        return Active;
    }

    private Decision Advance(byte seq, ulong stamp, long now)
    {
        unconfirmed = null;
        if (seq == sequence && requested is { } priorRequest && (Locked == null || SameSite(priorRequest, Locked)))
        {
            Protect(priorRequest);
            if (!submitted && !observed && !sawDialogue && Repeatable(priorRequest)) unconfirmed = priorRequest;
        }
        if (groupOwner != 0 && seq == sequence && sawDialogue && State == Journey.Verifying &&
            Locked is { AllRequired: true, Kind: GoalKind.Talk, DataId: > 0 } actor)
        {
            var finished = groups.TryGetValue(QuestId, out var prior) &&
                prior.Sequence == sequence && prior.Stamp == progress ? prior.Finished : [];
            finished.Add(actor.DataId);
            groups[QuestId] = new(seq, stamp, finished);
        }
        else groups.Remove(QuestId);
        Steps++;
#if JOURNAL
        WayJournal.Note("进度已确认", $"任务 {QuestId} 阶段 {sequence} 到 {seq} 步数 {Steps}");
#endif
        if (Mode != RouteMode.Continuous) return FinishStep("已确认一步进度变化，本次执行结束。");
        retries = 0;
        Plan(seq, stamp, now);
        return Wait("进度已更新，重新解析。");
    }

    // Only the route controller may rebase a navigation trip after stable arrival. Keep
    // the lock and original progress stamp until Tick has checked the journal.
    internal bool Arrive(ushort territory, long now, bool progressChanged = false)
    {
        if (State != Journey.Travelling || territory == 0 || !progressChanged && Locked?.Territory != territory) return false;
        interruptedTravel = progressChanged;
        zone = territory;
        atGoal = pendingSince = missingSince = 0;
        limit = now + 180_000;
        next = now + 400;
        State = Journey.Planning;
        Status = "已抵达目标地图，重新核对任务和现场对象。";
        return true;
    }

    // A party can form on any intermediate map. Keep the quest, mode,
    // step count and journal stamp without claiming we reached the target.
    internal bool Reroute(ushort territory, long now)
    {
        if (State != Journey.Travelling || territory == 0) return false;
        zone = territory;
        Plan(sequence, progress, now);
        return true;
    }

    internal void ResumeUi(long now)
    {
        // Pause time is not proof of interaction. Recheck position and progress.
        pendingSince = missingSince = 0;
        atGoal = State == Journey.Verifying ? now : 0;
        next = now + 200;
    }

    internal void ReadingPage(long now)
    {
        // Reading a page is not evidence that the journal or the goal changed.
        if (State == Journey.Verifying && now > atGoal) atGoal = now;
    }

    internal void DialogProgress(long now)
    {
        // A verified advance keeps a long conversation alive, but cannot extend
        // the step deadline or count as a change to the quest journal.
        if (State != Journey.Verifying || now <= atGoal) return;
        sawDialogue = true;
        ObserveResponse();
        atGoal = now;
    }

    private long? journalGap;
    internal bool WaitingForCompletion(bool missing, long now)
    {
        if (!missing || !Active || Mode != RouteMode.Continuous)
        {
            journalGap = null;
            return false;
        }
        journalGap ??= now;
        return now - journalGap.Value < 4000;
    }

    private long huntContactUntil;

    // A distant, verified monster may already be visible at the search area.
    // Let normal travel approach it. FieldCombat must still recheck the live
    // target and the native attack range on every scan.
    internal void ObserveHuntContact(Objective goal, long now)
    {
        if (Mode == RouteMode.Lead || State is not (Journey.AwaitProgress or Journey.Travelling) ||
            !goal.RoamingHunt || !CanAct(goal, zone) || Locked == null || !Same(Locked, goal)) return;
        huntContactUntil = now + 600;
    }

    internal static float Tolerance(Objective o) => o.Emote?.Tolerance ?? (o.Kind == GoalKind.Visit ? 1.4f : 2.85f);

    // Type 51 search markers describe a region, not a walkable floor. Limit
    // the handoff to its central patch. Never apply it to a specific actor,
    // event item or trigger. The caller must first verify actual ground state.
    internal static bool AtSearchArea(Objective goal, ushort territory, Vector3 player)
    {
        if (territory == 0 || goal.Territory != territory || !Valid(player) ||
            goal is not { SearchRadius: > 0 and <= 240, DataId: 0, ObjectId: 0, EventItemId: 0, RewardItemId: 0 } ||
            !(goal.RoamingHunt && goal.Kind == GoalKind.Fight && CanAct(goal, territory) ||
              goal is { Kind: GoalKind.Unknown, Marked: true, Confidence: >= 70 and < 80 } &&
              Valid(goal.Position) && goal.Position != default)) return false;
        var delta = player - goal.Position;
        var radius = Math.Min(goal.SearchRadius, 16f);
        return Math.Abs(delta.Y) <= 8 && delta.X * delta.X + delta.Z * delta.Z <= radius * radius;
    }

    // A broad roaming marker can be embedded below the local terrain.
    // Stop descending at its footprint and rescan. This grants neither
    // combat permission nor progress, and never applies to spawn triggers.
    internal static bool AboveHuntMarker(Objective goal, ushort territory, Vector3 player)
    {
        if (!goal.RoamingHunt || goal.Kind != GoalKind.Fight || !CanAct(goal, territory) || !Valid(player)) return false;
        var delta = player - goal.Position;
        return delta.Y is > 8 and <= 32 && delta.X * delta.X + delta.Z * delta.Z <= 16 * 16;
    }

    // Compare journal identity and progress before *every* action, including an outstanding dialog.
    internal Decision Tick(QuestEntry? quest, ulong stamp, bool completed, ushort territory,
        Vector3 player, Objective[] goals, long now, bool requireLanding = false, bool awaitingReply = false,
        Func<Objective, bool>? reachable = null, bool onHuntGround = false)
    {
        if (!Active || State is Journey.SceneLoad or Journey.WaitingForUi or Journey.Recovering) return new(Intent.Wait, null, Status);
        if (territory != zone || !Valid(player)) return Stop("已切换地图或角色位置不可用，需重新启动。");
        if (quest == null || stamp == 0)
        {
            if (completed) return Stop("游戏已确认任务完成。", true);
            return Stop("已接列表中暂时找不到这项任务，未判定为完成。");
        }
        if (quest.Id != QuestId) return Stop("任务已改变，停止之前的操作。");
        if (interruptedTravel && Current(quest, stamp))
        {
            interruptedTravel = false;
            return Recheck(now, "途中进度已刷新。");
        }
        interruptedTravel = false;
        if (sequence != quest.Sequence || stamp != progress)
        {
            // A single transient read must not release another interaction.
            if (pendingSince == 0 || observedProgress != stamp || observedSequence != quest.Sequence)
            {
                observedProgress = stamp;
                observedSequence = quest.Sequence;
                pendingSince = now;
            }
            if (now - pendingSince < 350) return Wait("任务数据变化，等待游戏确认。");
            // A same-stage counter can tick while the NPC is still replying.
            // Only poll this owned dialogue, never start the next interaction.
            if (awaitingReply && sequence == quest.Sequence && State == Journey.Verifying &&
                Locked is { Kind: GoalKind.Talk } && now - atGoal <= 45_000)
                return new(Intent.Watch, Locked, Status);
            return Advance(quest.Sequence, stamp, now);
        }
        pendingSince = 0;
        if (now < next) return Wait(Status);
        // An item cast may close its UI before the journal changes. Do not start
        // consuming the same stack at a different site while that cast is pending.
        if (State == Journey.Planning && submitted && requested is { EventItemId: > 0, AllRequired: true })
            return Wait("已提交任务道具，等待游戏确认后再处理下一个地点。");
        if (State == Journey.AwaitProgress && now < huntContactUntil &&
            Locked is { RoamingHunt: true } hunt && goals.Any(g => Same(g, hunt)))
        {
            State = Journey.Travelling;
            limit = now + 180_000;
        }
        if (State == Journey.AwaitProgress)
        {
            if (Locked is { Kind: GoalKind.Emote, Emote: { } action } previous)
            {
                var target = goals.FirstOrDefault(g => Same(g, previous) && CanAct(g, zone));
                if (target == null || !action.InRange(player, target.Position))
                    return Recheck(now, "动作目标或站位已变化，重新核对。");
                Locked = target;
                return Wait(Status);
            }
            if (Locked is { Kind: GoalKind.Fight } fight && goals.Any(g => Same(g, fight)))
            {
                if (now < limit) return Wait(Status);
                if (TryAnotherSite(goals, now)) return Wait(Status);
            }
            if (Choose(goals, zone, player, exclude: used) != null)
                return Recheck(now, "现场目标已出现。");
            if (now < limit && Locked != null && goals.Any(g => Same(Locked, g))) return Wait(Status);
            return Recheck(now, "当前地点已变化。");
        }
        if (now >= limit && State != Journey.Verifying) return Recheck(now, "重新核对当前阶段。");
        if (State == Journey.Verifying)
        {
            if (now - atGoal > 45_000)
            {
                if (Locked is { Kind: GoalKind.Interact } obj && Repeatable(obj) && !observed && !sawDialogue && !submitted)
                {
                    NoResponse(now, player);
                    return Wait(Status);
                }
                return Recheck(now, "交互未产生新进度。", retry: true);
            }
            return new(Intent.Watch, Locked, Status);
        }

        var current = ForMode(Mode, goals, zone, player);
        // Prefer another live member of the same objective group after two
        // misses. Do not blacklist the failed point or change an active route.
        if (Locked == null && retries >= 2 && requested is { Kind: GoalKind.Interact } prior &&
            current is { Kind: GoalKind.Interact } site && site.Territory == zone && Repeatable(site) &&
            (site.Alternatives || site.AllRequired) && SameSite(prior, site))
        {
            var others = goals.Where(g => g.Kind == site.Kind && Repeatable(g) &&
                g.ObjectId is not (0 or 0xE0000000 or ulong.MaxValue) && !SameSite(site, g) &&
                (site.Alternatives && g.Alternatives || site.AllRequired && g.AllRequired) &&
                (!site.Marked || g.Marked)).ToArray();
            current = Choose(others, zone, player, exclude: used) ?? site;
        }
        if (current == null)
        {
            if (missingSince == 0) missingSince = now;
            var grace = Mode == RouteMode.Continuous && Locked == null && Steps > 0 &&
                (goals.Length == 0 || goals.Any(g => g.Confidence < 50) ||
                 goals.Length > 1 && goals.All(g => !g.Marked && g.Confidence < 80)) ? 10_000 : 1800;
            if (now - missingSince < grace) return Wait("等待有效标记或任务对象出现。");
            if (Locked != null) return Recheck(now, "原目标已变化。");
            if (Mode == RouteMode.Lead) return Stop(Reason(Mode, goals, zone, player));
            if (unconfirmed is { } pending && retries < 2 &&
                goals.Any(g => g.ProgressVerified && g.Kind == pending.Kind && Repeatable(g) && SameSite(pending, g)))
            {
                used.RemoveAll(o => Same(pending, o));
                unconfirmed = null;
                retries++;
                next = now + retries * 3500;
                return Wait("任务记录仍将该目标列为未完成，稍后重新核实。");
            }
            next = now + 1200;
            return Wait("持续核对当前任务、标记和可用对象，更新后自动继续。");
        }
        missingSince = 0;
        if (Locked is { ObjectId: not 0 } && current.ObjectId == 0)
            return Recheck(now, "目标离开视野。");
        Locked = current;
        var d = Vector3.Distance(player, current.Position);
        // Walking tolerance applies to route planning only. The client can
        // accept a live target before the path ends, or reject it at arm's length.
        var live = !requireLanding && Mode != RouteMode.Lead && CanAct(current, zone) &&
            current.Kind != GoalKind.Visit && current.ObjectId is not (0 or 0xE0000000 or ulong.MaxValue);
        var moveAside = NeedsSidestep(current, player);
        if (!moveAside) sidestep = null;
        var near = live && d <= 4.5f;
        var reached = current.Emote is { } emote ? emote.InRange(player, current.Position) :
            live ? !moveAside && (reachable?.Invoke(current) ?? d <= 3.5f) : d <= Tolerance(current);
        // Ground casts have no selectable object. Their usable range is independent
        // of both the walking tolerance and the ordinary interaction radius.
        if (current.GroundTarget && Mode != RouteMode.Lead && !requireLanding && current.Territory == zone)
            reached = reachable?.Invoke(current) ?? reached;
        if (onHuntGround && Mode != RouteMode.Lead &&
            (AtSearchArea(current, zone, player) || AboveHuntMarker(current, zone, player))) reached = true;
        if (current.RoamingHunt && now < huntContactUntil) reached = false;
        if (requireLanding || current.Territory != zone || !reached)
        {
            atGoal = 0;
            State = Journey.Travelling;
            Status = current.Territory == zone ? "正在前往任务目标" : "正在前往任务所在地图";
            return new(Intent.Travel, current, Status, Adjust: near);
        }
        if (Mode == RouteMode.Lead) return FinishStep("已带到目标附近，后续操作由你完成。");
        if (current is { Kind: GoalKind.Emote, Emote: { } order } && CanAct(current, zone))
        {
            State = Journey.AwaitProgress;
            Revision++;
            return Wait($"已到动作地点，准备执行「{order.Name}」。");
        }
        if (current.Kind == GoalKind.Fight && CanAct(current, zone))
        {
            State = Journey.AwaitProgress;
            limit = now + 12_000;
            Revision++;
            return Wait("已到任务战斗区域，正在核对讨伐目标和任务进度。");
        }
        if (!CanAct(current, zone))
        {
            // A marker is sufficient to move close, never to submit a special
            // action. Continue only after the game records new progress.
            State = Journey.AwaitProgress;
            limit = now + 180_000;
            Revision++;
            return Wait("已到任务标记附近，等待当前条件达成。进度更新后自动继续，可用 /wf stop 停止。");
        }
        if (atGoal == 0) atGoal = now;
        if (now - atGoal < 450) return Wait("已到附近，复核目标身份。");
        if (current.ObjectId == 0 && !current.GroundTarget || current.Kind == GoalKind.Visit)
        {
            if (now - atGoal > 5500)
            {
                if (TryAnotherSite(goals, now)) return Wait(Status);
                return Recheck(now, "等待触发或对象加载。");
            }
            return Wait("等待位置触发或目标加载。");
        }
        submitted = false;
        State = Journey.Verifying;
        Status = "正在核实站位，尚未发送交互请求。";
        atGoal = now;
        return new(Intent.Use, current, Status);
    }

    private Decision FinishStep(string reason)
    {
        Cancel(reason);
        return new(Intent.Wait, null, reason);
    }

    private Decision Stop(string message, bool complete = false)
    {
        Pause(message, complete);
        return new(Intent.Wait, null, Status);
    }

    private Decision Wait(string message)
    {
        Status = message;
        return new(Intent.Wait, Locked, message);
    }
}

// Only uninterrupted, actionable time counts toward giving up a batch
// item. Delays, missing journal samples and outstanding payments are separate.
internal sealed class RecoveryPolicy
{
    internal readonly record struct Scope(ulong Actor, uint Quest, bool Issuer, int Step);
    internal readonly record struct Snapshot(ushort Area, byte Sequence, ulong Stamp, bool Completed);
    private Scope scope;
    private int failures;
    private Snapshot? last;
    private long seen, readyAt, missing, previous, eligible;
    internal bool Pending { get; private set; }
    internal bool Defer => failures >= 3;
    internal bool NoJournal => eligible >= 8000;
    internal string Reason { get; private set; } = "";
    private readonly HashSet<Scope> unpaid = [];
    // A capable MTR route may still be at the planning stage when interrupted.
    // Track only that route. An explicit ticket or direct teleport never uses
    // this provisional path. Missing observations count against a new charge.
    internal readonly record struct Route(Scope Owner, uint From, uint To, uint Target,
        Vector3 Destination, int Options, uint? Gil);
    private Route? attempted, failed;
    private Vector3 origin, failedAt;
    private long observed, probeAt;
    private int misses;
    private bool quiet, tentative;
    internal bool Watching => quiet && (!Pending || tentative);

    private bool SameFailure(Route key, Vector3 start) =>
        failed == key && Vector3.DistanceSquared(start, failedAt) <= 16;

    internal bool BeginRoute(Route key, Vector3 start, bool payable, long now)
    {
        if (!SameFailure(key, start)) { failed = null; misses = 0; }
        else if (now < probeAt) return false;
        attempted = key;
        origin = start;
        observed = now;
        quiet = payable && key.Owner.Actor != 0 && key.Gil.HasValue && !AvoidCharge(key.Owner);
        tentative = false;
        return true;
    }

    internal void ObserveRoute(Scope key, uint area, uint? gil, bool busy, long now)
    {
        if (quiet && (busy || attempted is not { } r || key != r.Owner || r.From != area ||
            gil != r.Gil || now - observed is < 0 or > 1500)) quiet = false;
        observed = now;
    }

    internal void NoRoute(long now)
    {
        if (attempted is not { } key) return;
        failed = key;
        failedAt = origin;
        // One transient retry. Then let position, destination, party, money or
        // settings invalidate the failure immediately. Probe for graph updates
        // more slowly, since an external navigation mesh can finish later.
        probeAt = now + (++misses switch { 1 => 5000, 2 => 30000, _ => 120000 });
    }

    internal bool ReleaseUnusedCharge(Scope key, long now)
    {
        if (!Pending || !tentative || !quiet || !AvoidCharge(key) || scope != key ||
            now < readyAt || last == null || now - seen < 500 || now - observed is < 0 or > 250)
            return false;
        unpaid.Remove(key);
        tentative = false;
        return true;
    }

    internal bool AvoidCharge(Scope key) => key.Actor != 0 && unpaid.Contains(key);
    internal void Clear()
    {
        Pending = false;
        Reason = "";
        scope = default;
        failures = 0;
        unpaid.Clear();
        attempted = failed = null;
        quiet = tentative = false;
        misses = 0;
        Wait();
    }

    internal void Hold(Scope key, long now, string reason, bool uncertain, bool failure, bool interruptedRoute = false)
    {
        if (scope != key) { scope = key; failures = 0; }
        tentative = uncertain && interruptedRoute && quiet && attempted?.Owner == key && !AvoidCharge(key);
        if (uncertain) unpaid.Add(key);
        if (!Pending && failure) failures = Math.Min(5, failures + 1);
        Pending = true;
        Reason = reason;
        readyAt = now + (uncertain ? 3500 : failure ? 750L << Math.Max(0, failures - 1) : 400);
        Wait();
    }

    internal void Wait()
    {
        last = null;
        previous = missing = eligible = 0;
    }

    internal bool Ready(Snapshot sample, long now, bool needsJournal)
    {
        if (!Pending || now < readyAt || sample.Area == 0) return false;
        if (needsJournal && !sample.Completed && (sample.Sequence == 0 || sample.Stamp == 0))
        {
            last = null;
            if (missing == 0 || now - previous > 1500) missing = now;
            previous = now;
            eligible = now - missing;
            return false;
        }
        missing = eligible = 0;
        if (last != sample || now - previous > 1500)
        {
            last = sample;
            seen = now;
        }
        previous = now;
        return now - seen >= 500;
    }

    internal void Released()
    {
        quiet = tentative = false;
        attempted = null;
        Pending = false;
        Reason = "";
        Wait();
    }
}

// The initial batch is frozen except for verified story successors. Progress and targets
// are read again for each launch. No input or client object survives a switch.
internal sealed class AcceptedBatch
{
    private int stalledRounds, previousCompleted;
    internal static int RetryDelay(int attempts) => 15000 << Math.Clamp(attempts - 1, 0, 4);
    internal int RetryDelayMs => RetryDelay(stalledRounds);
    private readonly List<QuestEntry> items;
    private int index;
    private int step;
    private long? missingSince, idleSince, sampled;
    internal ulong Owner { get; }
    internal bool Map { get; }
    internal bool Launched { get; set; }
    internal int Total => items.Count;
    internal int Completed => index - Deferred.Count;
    internal List<uint> Deferred { get; } = [];
    private readonly HashSet<uint> shelved = [];
    // Hints live only for the current character's queue. They influence the order
    // of a retry pass, never the objective, permission to interact or completion.
    private sealed record RetrySite(byte Stage, ulong Stamp, ushort Area, Vector3 Point,
        uint[] Actors, int Misses);
    private readonly Dictionary<uint, RetrySite> retrySites = [];
    private bool retrying;
    internal bool Done => index >= Total;
    internal QuestEntry Current => items[index];
    internal string Status => $"列表 {Math.Min(index + 1, Total)}/{Total} · 完成 {Completed} · 暂放 {Deferred.Count}";

    internal AcceptedBatch(ulong owner, IEnumerable<QuestEntry> entries, bool map)
    {
        Owner = owner;
        Map = map;
        items = owner == 0 ? [] : entries.Where(q => q.Id is > 0x10000 and <= 0x1ffff && q.Sequence != 0)
            .DistinctBy(q => q.Id).ToList();
    }

    internal bool Prioritize(QuestEntry item)
    {
        if (Owner == 0 || Launched || item.Sequence == 0 || item.Id is <= 0x10000 or > 0x1ffff) return false;
        var old = items.FindIndex(q => q.Id == item.Id);
        if (old >= 0 && old < index) return false;
        if (old >= index) items.RemoveAt(old);
        items.Insert(index, item);
        return true;
    }

    internal void Present() => missingSince = null;
    internal void RememberWait(QuestEntry quest, ulong stamp, ushort area, Vector3 player,
        Objective[] remaining, bool advanced)
    {
        if (Map || Done || !Launched || Current.Id != quest.Id || stamp == 0 || area == 0 ||
            !Expedition.Valid(player)) return;
        var local = remaining.Where(g => g.Territory == area && Expedition.Valid(g.Position)).ToArray();
        var ids = local.SelectMany(g => (g.Search ?? []).Select(t => t.Actor).Append(g.DataId))
            .Where(id => id is >= 1000000 and < 3000000).Distinct().Take(32).ToArray();
        var repeats = !advanced && retrySites.TryGetValue(quest.Id, out var old) &&
            old.Stage == quest.Sequence && old.Stamp == stamp ? Math.Min(6, old.Misses + 1) : 1;
        retrySites[quest.Id] = new(quest.Sequence, stamp, area, player, ids, repeats);
    }

    // Evaluate the remaining suffix once at each hand-off. Every non-shelved
    // item still gets one turn per pass, including distant or unobserved sites.
    internal bool PreferRetry(ushort area, Vector3 player, Func<uint, ulong> progress, Func<uint, bool> visible)
    {
        if (!retrying || Done || Launched || missingSince != null || index + 1 >= Total ||
            area == 0 || !Expedition.Valid(player)) return false;
        var best = index;
        var score = float.PositiveInfinity;
        for (int i = index; i < Total; ++i)
        {
            var id = items[i].Id;
            float cost = 250;
            if (retrySites.TryGetValue(id, out var site))
            {
                var stamp = progress(id);
                if (stamp != 0 && stamp != site.Stamp) cost = -2000;
                else if (site.Area != area) cost = 5000 + site.Misses * 30;
                else
                {
                    float distance = Vector3.Distance(player, site.Point);
                    cost = distance + site.Misses * 30;
                    if (distance <= 120 && site.Actors.Any(visible)) cost = distance - 1000;
                }
            }
            if (cost >= score) continue;
            score = cost;
            best = i;
        }
        if (best == index) return false;
        var selected = items[best];
        items.RemoveAt(best);
        items.Insert(index, selected);
        return true;
    }

    internal bool Missing(long now)
    {
        missingSince ??= now;
        return now - missingSince >= 4000;
    }

    internal bool Stalled(long now, int steps, bool waiting)
    {
        // Time spent in combat, loading, an active conversation or a suspended
        // client is not idle time. Require consecutive eligible observations.
        if (!waiting || step != steps || sampled == null || now - sampled.Value > 1500)
            idleSince = null;
        step = steps;
        sampled = now;
        if (!waiting) return false;
        idleSince ??= now;
        return now - idleSince >= 15000;
    }

    internal void Finish(bool completed, bool skipRetry = false)
    {
        if (Done) return;
        if (!completed && skipRetry) shelved.Add(Current.Id);
        if (completed || skipRetry) retrySites.Remove(Current.Id);
        if (!completed) Deferred.Add(Current.Id);
        index++;
        Launched = false;
        sampled = idleSince = missingSince = null;
    }

    // One pass is over, not the user's request. Keep confirmed completions
    // out of the retry set, without multiplying queue entries across passes.
    internal bool RetryDeferred()
    {
        if (!Done || Deferred.Count == 0) return false;
        var retry = items.Where(q => Deferred.Contains(q.Id) && !shelved.Contains(q.Id)).ToArray();
        if (retry.Length == 0 || retry.Length + shelved.Count != Deferred.Count) return false;
        stalledRounds = Completed > previousCompleted ? 1 : stalledRounds + 1;
        retrying = true;
        previousCompleted = Completed;
        items.RemoveAll(q => Deferred.Contains(q.Id) && !shelved.Contains(q.Id));
        index = items.Count;
        items.AddRange(retry);
        Deferred.RemoveAll(id => !shelved.Contains(id));
        sampled = idleSince = missingSince = null;
        Launched = false;
        return true;
    }
}
