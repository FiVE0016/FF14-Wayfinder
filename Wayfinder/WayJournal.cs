#if JOURNAL
using System.Numerics;

namespace Wayfinder;

// One recording belongs to the user's intent, not to a navigation lease,
// an individual batch item or a retry. No client reads or addon text here.
internal static class WayJournal
{
    private static bool active;
    private static int? candidates, decision;
    private static Journey? state;
    private static string? mapPhase;
    private static bool? manual;
    private static long nextFrame, nextMenuWait, lastMotionAt;
    private static int lastMotion;

    internal static void Begin(string action, string detail)
    {
        if (active) return;
        try
        {
            global::JourneyJournal.Begin(action, detail);
            active = true;
            state = null;
            mapPhase = null;
            manual = null;
            candidates = decision = null;
            nextFrame = nextMenuWait = lastMotionAt = 0;
        }
        catch (Exception) { }
    }

    internal static void Note(string action, string detail = "", bool fault = false, string source = "Wayfinder")
    {
        if (!active) return;
        try { global::JourneyJournal.Note(action, detail, fault, source: source); }
        catch (Exception) { }
    }

    // The caller planned this leg. Only the provider can attest to movement.
    internal static void Motion(string action, string detail)
    {
        if (!active) return;
        var now = Environment.TickCount64;
        var key = HashCode.Combine(action, detail);
        if (lastMotionAt != 0 && lastMotion == key && now - lastMotionAt is >= 0 and < 1000) return;
        lastMotion = key;
        lastMotionAt = now;
        try { global::JourneyJournal.Motion(action, detail, false); }
        catch (Exception) { }
    }

    internal static void End(string action)
    {
        if (!active) return;
        active = false;
        try { global::JourneyJournal.End(action); }
        catch (Exception) { }
    }

    internal static void Link(ulong ticket, string action)
    {
        if (!active || ticket == 0) return;
        try { global::JourneyJournal.Link(ticket, action); }
        catch (Exception) { }
    }

    internal static void Manual(bool held, bool moving)
    {
        if (!active || held == manual) return;
        if (held) Note("暂让移动控制", source: moving ? "玩家输入" : "来源未明");
        else if (manual == true) Note("移动暂让结束", "重新检查原任务");
        manual = held;
    }

    internal static void MenuWait(long now, QuestEntry quest, QuestInteraction.Proof proof, bool cinematic)
    {
        if (!active || now < nextMenuWait) return;
        nextMenuWait = now + 5000;
        Note("选项待核实", $"任务 {quest.Id} 阶段 {quest.Sequence} 依据 {proof} 剧情选项 {cinematic}");
    }

    // Status may contain names or a prompt. Only return a matching constant.
    private static readonly string[] Reasons =
        ["手动", "角色", "战斗", "交互", "对白", "任务日志", "转场", "传送", "费用", "骑乘", "SPARROW", "导航", "移动", "超时"];
    internal static string Category(string reason)
    {
        foreach (var token in Reasons)
            if (reason?.Contains(token, StringComparison.Ordinal) == true) return token;
        return "其他";
    }

    internal static void Phase(Journey value, string? map = null)
    {
        if (!active || mapPhase == map && (map != null || state == value)) return;
        mapPhase = map;
        state = value;
        Note("任务状态", map ?? value.ToString());
    }

    internal static void Frame(long now, ushort zone, Vector3 here, Journey value, Objective? target)
        => Frame(now, zone, here, value.ToString(), target);

    internal static void Frame(long now, ushort zone, Vector3 here, string value, Objective? target)
    {
        if (!active || now < nextFrame || zone == 0 || !Expedition.Valid(here)) return;
        nextFrame = now + 220;
        Vector3? point = target != null && target.Territory == zone && target.Position != default && Expedition.Valid(target.Position)
            ? target.Position : null;
        try { global::JourneyJournal.Frame(zone, here, value, point); }
        catch (Exception) { }
    }

    internal static void Navigation(long now, uint zone, Vector3 here, Vector3 target, string state,
        string source = "来源未明")
    {
        if (!active || now < nextFrame || zone == 0) return;
        nextFrame = now + 220;
        try { global::JourneyJournal.Frame(zone, here, state, target, source: source); }
        catch (Exception) { }
    }

    // Project evidence onto a fixed vocabulary. Never persist names, object
    // handles, free-form evidence, prompts or dialogue.
    private static string Basis(Objective g)
    {
        if (g.Emote is { } action) return $"情感动作 {action.Id} {action.Name} {action.Label} 地点 {action.LevelId}";
        if (g.Drop != null) return "讨伐掉落";
        if (g.RewardItemId != 0 && g.Kind == GoalKind.Fight) return "引怪后收集";
        if (g.RewardItemId != 0 && g.EventItemId != 0) return "使用道具引怪";
        if (Objective.UsesNpc(g.DataId, g.EventItemId)) return "对NPC使用道具";
        if (g.ProgressVerified) return "任务进度";
        if (g.RoamingHunt) return "游走讨伐";
        if (g.EventItemId != 0) return "任务道具";
        if (g.GateTo != 0) return "区域入口";
        if (g.Evidence?.Contains("任务栏") == true) return "任务栏";
        if (g.Evidence?.Contains("触发") == true) return "触发区";
        if (g.Marked) return "地图标记";
        if (g.Evidence?.Contains("阶段") == true) return "阶段数据";
        return "任务线索";
    }

    private static int Key(Objective g) => HashCode.Combine(g.Kind, g.DataId, g.Territory, g.Confidence,
        Basis(g), g.ObjectId != 0, g.Marked, HashCode.Combine(g.AllRequired, g.Drop, g.DropTally,
            g.Marker, g.InstructionOrder, g.Probe, g.Discovered, g.Search?.Length));

    private static string Describe(Objective g) =>
        $"{g.Kind} 表号 {g.DataId} 区域 {g.Territory} 置信 {g.Confidence} {Basis(g)}" +
        (g.Marker != 0 ? $" 地点 {g.Marker}" : "") +
        (g.InstructionOrder > 0 ? $" 顺序 {g.InstructionOrder}" : "") +
        (g.Search is { Length: > 0 } targets ? $" 关联对象 {targets.Length}" : "") +
        (g.Probe ? " 搜索站位" : g.Discovered ? " 现场与监听吻合" : "") +
        (g.Drop is { } d ? $" 条目 {d.Slot} 标记 {d.Marker} 讨伐表号 {d.Enemy} 掉落表号 {d.Item}" : "") +
        (g.DropTally.Need > 0 ? $" 收集 {g.DropTally.Have}/{g.DropTally.Need}" : "") +
        (g.ObjectId is not (0 or 0xE0000000 or ulong.MaxValue) ? " 现场" : "") +
        (g.AllRequired ? " 全部必需" : g.Alternatives ? " 可替代" : "");

    internal static void Goals(QuestEntry quest, Objective[] list)
    {
        if (!active) return;
        int count = Math.Min(6, list.Length);
        int key = HashCode.Combine(quest.Id, quest.Sequence, list.Length);
        for (int i = 0; i < count; i++) key = HashCode.Combine(key, Key(list[i]));
        if (candidates == key) return;
        candidates = key;
        Note("任务候选", $"任务 {quest.Id} 阶段 {quest.Sequence} 共 {list.Length} 项 " +
            string.Join("、", list.Take(count).Select(Describe)));
    }

    internal static void Choice(uint quest, Decision step)
    {
        if (!active) return;
        int key = HashCode.Combine(quest, step.Intent, step.Adjust, step.Goal == null ? 0 : Key(step.Goal));
        if (decision == key) return;
        decision = key;
        Note("任务决策", $"任务 {quest} {step.Intent}" + (step.Adjust ? " 调整站位" : "") +
            (step.Goal != null ? " " + Describe(step.Goal) : ""));
    }
}
#endif
