using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace LocalToolkit;

// Only opens a crystal menu. A menu row, teleport, payment, confirmation
// or item use cannot be submitted by this recovery policy.
internal sealed class CrystalOpening
{
    internal enum Decision { Waiting, Open, Observe, Stop }
    internal int Attempts { get; private set; }
    internal ulong Instance { get; private set; }
    internal bool Seen { get; private set; }
    internal bool StateError { get; private set; }
    // Crystal menus use the same OccupiedInQuestEvent flag as NPCs.
    // It blocks a fresh click, not observation after our own click.
    internal bool ForeignEvent(bool occupied, ulong current) =>
        occupied && (Attempts == 0 && !Seen || current == 0 || current != Instance);
    private long started, sent, settled = -1;

    internal void Begin(ulong instance, long now, bool alreadyOpen = false)
    {
        Instance = instance;
        started = now;
        sent = 0;
        settled = -1;
        Attempts = 0;
        Seen = alreadyOpen;
        StateError = false;
    }

    internal Decision Sample(long now, ulong current, bool ready, bool responding, long lastStateError)
    {
        if (current is 0 or 0xE0000000 or ulong.MaxValue || current != Instance || now < started)
            return Decision.Stop;
        if (Attempts > 0 && lastStateError > 0 && lastStateError >= sent && lastStateError - sent <= 400)
            StateError = true; // 579 is diagnostic only. It cannot authorize a click.
        if (responding)
        {
            if (Attempts == 0 && !Seen) return Decision.Stop;
            Seen = true;
            return Decision.Observe;
        }
        if (Seen) return Decision.Observe;
        if (now - started >= 15000) return Decision.Stop;
        if (!ready)
        {
            settled = -1;
            return Decision.Waiting;
        }
        if (settled < 0) settled = now;
        if (now - settled < 450 || Attempts >= 3 || Attempts > 0 && now - sent < Attempts * 2400)
            return Decision.Waiting;
        Attempts++;
        sent = now;
        settled = -1;
        return Decision.Open;
    }

    internal string WaitingFor(string title) => Attempts == 0 ? $"等角色站稳后打开{title}。" :
        $"等待{title}（交互 {Attempts}/3）" + (StateError ? "，交互附近收到游戏状态提示 579。" : "。");

    internal unsafe Decision Poll(long now, ICondition flags, IObjectTable objects, bool responding, long lastStateError)
    {
        var target = objects.SearchById(Instance);
        if (target == null) return Decision.Stop;
        var idle = !responding && !Seen && Ready(flags, objects.LocalPlayer, target);
#if JOURNAL
        bool firstFeedback = responding && !Seen;
#endif
        var decision = Sample(now, target.GameObjectId, idle, responding, lastStateError);
#if JOURNAL
        if (firstFeedback && decision == Decision.Observe)
            JourneyJournal.Motion("水晶菜单反馈", $"交互 {Attempts}/3，已见菜单反馈");
#endif
        if (decision == Decision.Open)
        {
            var system = TargetSystem.Instance();
            if (system == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null)
                return Decision.Stop;
#if JOURNAL
            if (JourneyJournal.Enabled && objects.LocalPlayer is { } self)
            {
                var delta = target.Position - self.Position;
                var angle = MathF.IEEERemainder(MathF.Atan2(delta.X, delta.Z) - self.Rotation, MathF.Tau);
                JourneyJournal.Motion("请求水晶交互", $"交互 {Attempts}/3，距离 {delta.Length():F2} 米，交互前相对方位 {angle * 180 / MathF.PI:+0;-0;0}°");
            }
#endif
            system->InteractWithObject((NativeObject*)target.Address, false);
        }
        return decision;
    }

    private static unsafe bool Ready(ICondition flags, IGameObject? actor, IGameObject target)
    {
        if (actor == null || actor.Address == 0 || target.Address == 0 || !target.IsTargetable ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.Occupied39] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] ||
            flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || flags[ConditionFlag.MountOrOrnamentTransition] ||
            EventFramework.MemberFunctionPointers.CheckInteractRange == null) return false;
        var events = EventFramework.Instance();
        var map = AgentMap.Instance();
        var actions = ActionManager.Instance();
        var telepo = Telepo.Instance();
        var obj = (NativeObject*)target.Address;
        return events != null && map != null && !map->IsPlayerMoving && telepo != null &&
            !telepo->ActiveTeleportRequest && actions != null && !actions->ActionQueued &&
            actions->AnimationLock <= 0 && actions->AreaTargetingActionId == 0 &&
            obj->GetGameObjectId().Id == target.GameObjectId && obj->GetIsTargetable() &&
            events->CheckInteractRange((NativeObject*)actor.Address, obj, 1, false);
    }
}
