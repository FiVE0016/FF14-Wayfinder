using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly LocalToolkit.FieldMovementGuard movement;
    private Objective? settling;
    private Vector3 lastPosition;
    private long settleStart, stillSince;

    // A short approach can cross the interaction boundary between the normal
    // 160–220 ms polls. Check only its bound object, never select or click here.
    private unsafe void ReleaseReachableStand(long now)
    {
        if (nav.ActiveStand is not { } stand || stand.Instance is 0 or 0xE0000000 or ulong.MaxValue ||
            !Executing || recovery.Pending || nav.ManualMovement || !client.IsLoggedIn || client.IsPvP ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } player) return;

        float distance;
        if (stand.Actor is { } actor)
        {
            if (actor.Territory != client.TerritoryType || (stand.Site == WayNavigation.StandSite.Issuer
                    ? seeking?.Issuer != stand.DataId || offerSession != null
                    : !run.Active || run.Locked?.ObjectId != stand.Instance || run.NeedsSidestep(actor, player.Position)) ||
                !dialog.ReachDistance(actor, out distance)) return;
        }
        else
        {
            var crystal = stand.Site == WayNavigation.StandSite.CityCrystal;
            if (crystal ? cityTrip is not { Click: 0 } city || city.Instance != stand.Instance
                : ticketTrip is not { Click: 0 } ticket || ticket.Leg.Actor != stand.DataId) return;
            if (objects.SearchById(stand.Instance) is not { Address: not 0, IsTargetable: true } obj ||
                obj.GameObjectId != stand.Instance || obj.BaseId != stand.DataId ||
                obj.ObjectKind != (crystal ? ObjectKind.Aetheryte : ObjectKind.EventNpc)) return;
            distance = Vector3.Distance(player.Position, obj.Position);
            var target = (NativeObject*)obj.Address;
            var events = EventFramework.Instance();
            if (!(distance <= (crystal ? 12 : 8)) || events == null ||
                EventFramework.MemberFunctionPointers.CheckInteractRange == null ||
                target->GetGameObjectId().Id != stand.Instance ||
                !events->CheckInteractRange((NativeObject*)player.Address, target, 1, false)) return;
        }
        if (!nav.CanReleaseAtGoal(player.Position, now)) return;
        nav.StopForInteraction(now);
#if JOURNAL
        if (options.Diagnostics) WayJournal.Motion("交互范围已满足",
            $"{stand.Label} 距目标 {distance:F2} 米，" + (nav.Stopping ? "已请求释放微调，等待回执" : "已释放本次微调"));
#endif
    }

    private bool WaitForStillness(long now, Objective goal)
    {
        // The game's moving flag also stays on while running against collision.
        // Sample real displacement after navigation has relinquished the controls.
        if (objects.LocalPlayer is not { } self)
        {
            run.NotSent();
            Recheck(now, "等待角色恢复后重新核对交互位置。");
            return true;
        }
        var position = self.Position;
        if (settling == null || !Expedition.Same(settling, goal))
        {
            settling = goal;
            lastPosition = position;
            settleStart = stillSince = now;
            return true;
        }
        if (nav.ManualMovement || Vector3.DistanceSquared(lastPosition, position) > 0.0025f)
        {
            stillSince = now;
            lastPosition = position;
        }
        if (now - stillSince >= 100)
        {
            settling = null;
            return false;
        }
        if (now - settleStart >= 1500)
        {
            settling = null;
            run.NotSent();
            Recheck(now, "角色尚未站稳，重新核对目标与可交互位置。");
        }
        return true;
    }
}
