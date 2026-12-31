using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control.MoveControl;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace Wayfinder;

// All reads and submissions run synchronously on the game framework thread.
// Automatic fallback is ground-only. A flight is always landed by its route provider.
internal sealed unsafe class RideController(ICondition flags, IObjectTable objects, IClientState client, IDataManager data)
{
    private const uint Roulette = 9, DismountAction = 23;
    private const ulong NoTarget = 0xE0000000;
    private readonly RidePolicy policy = new();
    internal uint MountId { get; set; }
    internal bool Pending => policy.Pending;

    internal static bool Unlocked(uint id)
    {
        if (id is 0 or > ushort.MaxValue || PlayerState.Addresses.Instance.Value == 0 ||
            PlayerState.MemberFunctionPointers.IsMountUnlocked == null) return false;
        var player = PlayerState.Instance();
        return player != null && player->IsMountUnlocked(id);
    }
    internal string Status => policy.Status;
    internal void Reset() => policy.Reset();

    private Character* Player => objects.LocalPlayer is { Address: not 0 } p ? (Character*)p.Address : null;

    internal uint CurrentMount
    {
        get
        {
            var c = Player;
            return c == null ? 0u : c->Mount.MountId;
        }
    }
    internal bool Stable => flags[ConditionFlag.Mounted] && CurrentMount != 0 && !Transition && !Restricted;

    internal bool Mounted
    {
        get
        {
            var c = Player;
            return flags[ConditionFlag.Mounted] || c != null && c->Mount.MountId != 0;
        }
    }

    internal bool Transition => flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] ||
        flags[ConditionFlag.MountOrOrnamentTransition];

    internal bool Diving => flags[ConditionFlag.Diving];
    internal bool InWater => Diving || flags[ConditionFlag.Swimming];

    internal bool Flying
    {
        get
        {
            var c = Player;
            if (Diving) return false;
            return flags[ConditionFlag.InFlight] || c != null && MoveController.MemberFunctionPointers.IsFlying != null &&
                c->MoveController.IsFlying();
        }
    }

    internal bool Restricted
    {
        get
        {
            if (flags[ConditionFlag.RidingPillion] || flags[ConditionFlag.UsingChocoboTaxi] ||
                flags[ConditionFlag.OperatingSiegeMachine] || flags[ConditionFlag.PilotingMech] ||
                flags[ConditionFlag.Transformed]) return true;
            var c = Player;
            if (c == null || c->Mount.MountId == 0 || Transition) return false;
            var state = PlayerState.Instance();
            return state == null || PlayerState.MemberFunctionPointers.IsMountUnlocked == null ||
                !state->IsMountUnlocked(c->Mount.MountId);
        }
    }

    // These are local permissions only. MTR determines unlocks again for remote map legs.
    internal bool MayMount
    {
        get
        {
            if (!client.IsLoggedIn || client.IsPvP || client.TerritoryType == 0 || Restricted ||
                data.GetExcelSheet<TerritoryType>().GetRowOrDefault(client.TerritoryType) is not { Mount: true, IsPvpZone: false })
                return false;
            var info = TerritoryInfo.Instance();
            var ui = UIState.Instance();
            return info != null && !info->MountsAndOrnamentsDisabled && ui != null &&
                ui->PlayerState.NumOwnedMounts != 0 && UIState.MemberFunctionPointers.IsUnlockLinkUnlocked != null &&
                ui->IsUnlockLinkUnlocked(17);
        }
    }

    internal bool MayFly
    {
        get
        {
            if (!MayMount) return false;
            var state = PlayerState.Instance();
            var info = TerritoryInfo.Instance();
            return state != null && state->CanFly && info != null && !info->FlyingDisabled;
        }
    }

    internal TravelState Mount(long now) => Change(true, now);
    internal TravelState Dismount(long now) => Change(false, now);
    internal TravelState DismountForCombat(long now) => Change(false, now, fieldCombat: true);

    private TravelState Halt(string message)
    {
        policy.Stop(message);
        return TravelState.Blocked;
    }

    private TravelState Change(bool mount, long now, bool fieldCombat = false)
    {
        if (InWater || !client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            flags[ConditionFlag.LoggingOut] || flags[ConditionFlag.InCombat] && (!fieldCombat || mount) || flags[ConditionFlag.BoundByDuty] ||
            flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.OccupiedInCutSceneEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
            flags[ConditionFlag.OccupiedInEvent] || objects.LocalPlayer is not { Address: not 0, IsDead: false, CurrentHp: > 0 } p)
            return Halt("当前场景不允许自动骑乘操作。");

        var c = (Character*)p.Address;
        var manager = ActionManager.Instance();
        var map = AgentMap.Instance();
        if (manager == null || map == null || Character.MemberFunctionPointers.IsJumping == null ||
            MoveController.MemberFunctionPointers.IsFlying == null || ActionManager.MemberFunctionPointers.GetActionStatus == null ||
            ActionManager.MemberFunctionPointers.UseAction == null)
            return Halt("无法核实地面或骑乘动作状态。");

        var specific = mount && MountId != 0;
        var type = specific ? ActionType.Mount : ActionType.GeneralAction;
        var id = specific ? MountId : mount ? Roulette : DismountAction;
        var queued = manager->ActionQueued && !(policy.Submitted &&
            manager->QueuedActionType == type && manager->QueuedActionId == id);
        var busy = p.IsCasting || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.Occupied39] || flags[ConditionFlag.MountImmobile];
        var inAir = Flying || flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] || c->IsJumping();
        var riding = Mounted;
        var changing = Transition || flags[ConditionFlag.Mounted] != (c->Mount.MountId != 0);
        busy |= queued || manager->AreaTargetingActionId != 0;
        var sample = new RideSample(p.EntityId, client.TerritoryType, riding, changing, inAir, busy, Restricted,
            map->IsPlayerMoving, false, !mount || riding || MayMount, manager->AnimationLock > 0);
        switch (policy.Observe(mount, sample, now))
        {
            case RideDecision.Wait: return TravelState.Waiting;
            case RideDecision.Ready: return TravelState.Arrived;
            case RideDecision.Stop: return TravelState.Blocked;
        }

        if (specific && !Unlocked(id)) return Halt("指定坐骑未解锁，未提交骑乘。");
        var code = manager->GetActionStatus(type, id, NoTarget);
        if (code != 0) return Halt($"游戏拒绝骑乘动作 {id}，状态码 {code}。");
        if (manager->ActionQueued || manager->AreaTargetingActionId != 0 || p.IsCasting || Flying || c->IsJumping() ||
            flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] || manager->AnimationLock > 0 ||
            Restricted || Transition || Mounted == mount || map->IsPlayerMoving)
            return Halt("检测到手动输入、动作或地面状态变化，未提交。");
        bool accepted;
        using (PluginActionScope.Enter((uint)type,id))
            accepted = manager->UseAction(type, id, NoTarget);
        policy.Receipt(accepted);
        return accepted ? TravelState.Waiting : TravelState.Blocked;
    }
}
