using System.Numerics;

namespace Wayfinder;

internal enum Journey { Idle, Planning, Travelling, Verifying, Paused, Complete }
internal enum Intent { Wait, Travel, Use, Watch }
internal enum RouteMode { Continuous, OneStep, Lead }
internal readonly record struct Decision(Intent Intent, Objective? Goal, string Reason);

/// <summary>The planner never issues input. Only verified live journal state may advance a step.</summary>
internal sealed class Expedition
{
    internal Journey State { get; private set; }
    internal bool Active => State is Journey.Planning or Journey.Travelling or Journey.Verifying;
    internal string Status { get; private set; } = "选择一项已接任务，查看当前步骤。";
    internal uint QuestId { get; private set; }
    internal int Steps { get; private set; }
    internal RouteMode Mode { get; private set; }
    internal Objective? Locked { get; private set; }
    internal int Revision { get; private set; }
    private readonly List<Objective> used = [];
    private ushort zone;
    internal bool CrossZones { get; set; }
    private byte sequence;
    private ulong progress;
    private long next, limit, atGoal, pendingSince, missingSince;
    private ulong observedProgress;
    private byte observedSequence;

    internal void Start(QuestEntry quest, ulong stamp, ushort territory, RouteMode mode, long now)
    {
        if (Active) return;
        QuestId = quest.Id;
        zone = territory;
        Mode = mode;
        Steps = 0;
        if (quest.Id == 0 || quest.Sequence == 0 || territory == 0 || stamp == 0)
        {
            Pause("任务状态尚未就绪，请重新读取。");
            return;
        }
        used.Clear();
        Plan(quest.Sequence, stamp, now);
    }

    private void Plan(byte seq, ulong stamp, long now)
    {
        Revision++;
        Locked = null;
        if (sequence != seq) used.Clear();
        sequence = seq;
        progress = stamp;
        atGoal = pendingSince = missingSince = 0;
        next = now + 400;
        limit = now + 180_000;
        State = Journey.Planning;
        Status = "正在核对任务阶段与当前目标。";
    }

    internal void Pause(string reason, bool complete = false)
    {
        Revision++;
        Locked = null;
        State = complete ? Journey.Complete : Journey.Paused;
        Status = reason;
    }

    internal void Clear()
    {
        if (Active) return;
        QuestId = 0;
        Steps = 0;
        State = Journey.Idle;
        Status = "仅分析 · 等待启动";
        Locked = null;
    }

    internal static bool Valid(Vector3 p) => float.IsFinite(p.LengthSquared()) &&
        Math.Abs(p.X) < 10000 && Math.Abs(p.Z) < 10000 && Math.Abs(p.Y) < 10000;

    internal static bool CanAct(Objective o, ushort territory) =>
        o.Confidence is >= 80 and <= 100 && territory != 0 && o.Territory == territory &&
        Valid(o.Position) && o.Position != Vector3.Zero &&
        (o.Kind == GoalKind.Visit || o.DataId != 0 && o.Kind is GoalKind.Talk or GoalKind.TurnIn or GoalKind.Interact);

    internal static bool Same(Objective a, Objective b) =>
        a.Territory == b.Territory && a.Kind == b.Kind && a.DataId == b.DataId &&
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
            if (value < score) { best = o; score = value; }
        }
        return best;
    }

    private static bool AlreadyUsed(List<Objective> used, Objective candidate)
    {
        // A respawn or refreshed object table may assign a new instance ID to the same point.
        foreach (var prior in used)
            if (Same(prior, candidate) || prior.DataId == candidate.DataId && prior.Territory == candidate.Territory &&
                Vector3.DistanceSquared(prior.Position, candidate.Position) <= 36) return true;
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
            if (remote != null) return null;
            remote = g;
        }
        return remote;
    }

    internal Objective? ForMode(RouteMode mode, Objective[] goals, ushort territory, Vector3 player)
    {
        var target = Preview(goals, territory, player);
        if (target != null || mode != RouteMode.Lead || goals.Length != 1 || territory == 0 || !Valid(player))
            return target;
        var g = goals[0];
        // A destination alone can authorize a user-requested walk, never an
        // interaction. Remote or area-only hints also need a live quest marker.
        if (g.Territory == 0 || !Valid(g.Position) || g.Position == Vector3.Zero ||
            g.Confidence is < 50 or > 79 || Locked != null && !Same(g, Locked) ||
            g.Territory != territory && (!CrossZones || !g.Marked)) return null;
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
        if (goals.Length > 1) return "有多个候选地点，请先在游戏中追踪任务。";
        if (goals[0].Confidence < 50) return "任务栏与地图标记不一致，等待刷新。";
        if (mode != RouteMode.Lead && ForMode(RouteMode.Lead, goals, territory, player) != null)
            return "此步需要手动处理，请点「仅带路」。";
        return "此阶段缺少可信目标，请在游戏中追踪任务或手动推进。";
    }

    internal bool Current(QuestEntry quest, ulong stamp) =>
        quest.Id == QuestId && quest.Sequence == sequence && stamp == progress;

    // Only the route controller may rebase the zone, after stable arrival. Keep
    // the lock and original progress stamp until Tick has checked the journal.
    internal bool Arrive(ushort territory, long now)
    {
        if (State != Journey.Travelling || territory == 0 || Locked?.Territory != territory) return false;
        zone = territory;
        atGoal = pendingSince = missingSince = 0;
        limit = now + 180_000;
        next = now + 400;
        State = Journey.Planning;
        Status = "已抵达目标地图，重新核对任务和现场对象。";
        return true;
    }

    internal void DialogProgress(long now)
    {
        // A verified advance keeps a long conversation alive, but cannot extend
        // the step deadline or count as a change to the quest journal.
        if (State == Journey.Verifying && now > atGoal) atGoal = now;
    }

    internal static float Tolerance(Objective o) => o.Kind == GoalKind.Visit ? 1.4f : 2.85f;

    // Compare journal identity and progress before *every* action, including an outstanding dialog.
    internal Decision Tick(QuestEntry? quest, ulong stamp, bool completed, ushort territory,
        Vector3 player, Objective[] goals, long now, bool requireLanding = false)
    {
        if (!Active) return new(Intent.Wait, null, Status);
        if (territory != zone || !Valid(player)) return Stop("已切换地图或角色位置不可用，需重新启动。");
        if (quest == null || stamp == 0)
        {
            if (completed) return Stop("游戏已确认任务完成。", true);
            return Stop("已接列表中暂时找不到这项任务，未判定为完成。");
        }
        if (quest.Id != QuestId) return Stop("任务已改变，停止之前的操作。");
        if (now >= limit) return Stop("当前步骤长时间没有进展，已停止。");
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
            Steps++;
            if (Mode != RouteMode.Continuous) return Stop("已确认一步进度变化，单步执行结束。");
            if (Steps >= 60) return Stop("本次已确认 60 次进度变化，请核对后再继续。");
            Plan(quest.Sequence, stamp, now);
            return Wait("进度已更新，重新解析。");
        }
        pendingSince = 0;
        if (now < next) return Wait(Status);
        if (State == Journey.Verifying)
        {
            if (now - atGoal > 45_000) return Stop("交互后未确认任务进度，请检查对话或任务条件。");
            return new(Intent.Watch, Locked, Status);
        }

        var current = ForMode(Mode, goals, zone, player);
        if (current == null)
        {
            if (missingSince == 0) missingSince = now;
            if (now - missingSince < 1800) return Wait("等待有效标记或任务对象出现。");
            if (Locked != null) return Stop("原目标已消失或身份发生变化，未自动改点其他对象。");
            if (goals.Any(o => CanAct(o, zone) && AlreadyUsed(used, o)))
                return Stop("本阶段的目标已经交互过，未重复提交。请确认剩余条件。");
            if (goals.Length == 0) return Stop("当前步骤没有可靠的任务标记，请查看任务日志。");
            if (goals.All(g => g.Territory != zone && g.Territory != 0)) return Stop(CrossZones ? "没有唯一可信的跨区目标，未发起行程。" : "目标在其他地图，请启用自动换区或自行前往。");
            if (goals.Any(g => g.Kind == GoalKind.Fight)) return Stop("此步骤需要战斗，请手动处理或使用原有战斗设置。");
            return Stop("目标需要特殊操作或证据不足，保留手动处理。");
        }
        missingSince = 0;
        if (Locked is { ObjectId: not 0 } && current.ObjectId == 0)
            return Stop("刚才的对象已离开视野，请重新核对。");
        Locked = current;
        var d = Vector3.Distance(player, current.Position);
        if (requireLanding || current.Territory != zone || d > Tolerance(current))
        {
            atGoal = 0;
            State = Journey.Travelling;
            Status = current.Territory == zone ? "正在前往任务目标" : "正在前往任务所在地图";
            return new(Intent.Travel, current, Status);
        }
        if (Mode == RouteMode.Lead) return Stop("已带到目标附近，后续操作由你完成。");
        if (atGoal == 0) atGoal = now;
        if (now - atGoal < 450) return Wait("已到附近，复核目标身份。");
        if (current.ObjectId == 0 || current.Kind == GoalKind.Visit)
        {
            if (now - atGoal > 5500) return Stop("已到位置，未见可确认的交互对象或阶段变化。");
            return Wait("等待位置触发或目标加载。");
        }
        used.Add(current);
        State = Journey.Verifying;
        Status = "等待本次交互结果";
        atGoal = now;
        return new(Intent.Use, current, Status);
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
