using Dalamud.Game.ClientState.Conditions;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly RecoveryPolicy recovery = new();
    private long manualUntil, retryPoll, readBackoff;
    private bool recoveryMap;
    private ulong ExecutionOwner => following?.Owner ?? batch?.Owner ?? sweep?.Owner ?? journeyOwner;
    private RecoveryPolicy.Scope RecoveryKey => MapActive && !BatchActive
        ? new(ExecutionOwner, seeking?.Id ?? following?.Source ?? 0, true, 0)
        : new(ExecutionOwner, chosen, false, run.Steps);
    private bool AvoidRebill => recovery.AvoidCharge(RecoveryKey);

    private static unsafe uint? TravelGil()
    {
        var bag = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        return bag != null && FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.MemberFunctionPointers.GetGil != null
            ? bag->GetGil() : null;
    }

    private bool BeginRemote(Objective target, TravelFares fares, bool grouped, long now)
    {
        var policy = HashCode.Combine(fares, grouped, options.Mount, options.Flight, options.MountId, options.UseRoulette);
        var route = new RecoveryPolicy.Route(RecoveryKey, zone, target.Territory, target.DataId,
            target.Position, policy, TravelGil());
        return recovery.BeginRoute(route, position, fares.MayCharge(true, grouped), now);
    }

    // The balance alone cannot prove that a transfer was not submitted. If
    // any cast, confirmation, event or transfer was seen, retain protection.
    private void ObserveTransfer(long now)
    {
        if (!recovery.Watching || !(recovery.Pending || mapRoute || passage is { Mode: Transport.Realm })) return;
        var busy = !client.IsLoggedIn || identity.ContentId != ExecutionOwner ||
            objects.LocalPlayer is not { IsCasting: false, IsDead: false } || flags[ConditionFlag.Casting] ||
            flags[ConditionFlag.Casting87] || flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            flags[ConditionFlag.UsingChocoboTaxi] || dialog.InEvent || crystals.ConfirmPending || ferry.Submitted ||
            passage is { FerryUsed: true } or { TicketWindow: not 0 };
        recovery.ObserveRoute(RecoveryKey, client.TerritoryType, busy ? null : TravelGil(), busy, now);
    }

    // End the old route, never the user's queue. A transport transaction may
    // already belong to the game, even if its acknowledgement has not arrived.
    private void Recover(string reason, bool uncertain = false, bool failure = true, bool interruptedRoute = false)
    {
        if (recovery.Pending) return;
        var now = Environment.TickCount64;
        recoveryMap = MapActive && !BatchActive;
        if (!recoveryMap && !run.Active && batch is not { Launched: true })
        {
            // Between items there is no journey to release.
            if (batch != null) nextBatch = now + 1500;
            Note(reason);
            return;
        }
        uncertain |= UnsettledTravel || UnsettledMapTravel;
        interruptedRoute &= !ferry.Submitted && !crystals.ConfirmPending &&
            (passage is { Mode: Transport.Realm, CrossZone: true, FerryUsed: false, TicketWindow: 0 } ||
             mapRoute && remoteTransfer && mapDirect == null);
        var message = reason + (uncertain ? " 等待核实原行程，暂不重复付费。" : " 将自动复核并继续。");
        recovery.Hold(RecoveryKey, now, message, uncertain, failure, interruptedRoute);
        if (recoveryMap) mapStatus = message;
        else run.Hold(chosen, run.Mode, message);
        ResetInputs();
        retryPoll = now + 300;
        Note(message);
    }

    private void QueueLaunch(RouteMode mode, string reason)
    {
        if (chosen == 0 || identity.ContentId == 0)
        {
            Note(reason);
            return;
        }
        ResetAcceptance();
        emoteStep = default;
        sceneGrace = 0;
        journeyOwner = identity.ContentId;
        run.Hold(chosen, mode, reason);
        Recover(reason, failure: false);
    }

    // Check ownership before consulting any new character's quest journal.
    // A loading screen may temporarily expose no player or no content ID.
    private bool YieldControl(long now)
    {
        if (!Executing) { manualUntil = 0; return false; }
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];
        var current = identity.ContentId;
        if (flags[ConditionFlag.LoggingOut] || !loading && !client.IsLoggedIn ||
            current != 0 && ExecutionOwner != 0 && current != ExecutionOwner)
        {
            Stop("已登出或切换角色，结束原角色的任务。");
            return true;
        }
        var (manual, resumed) = WayNavigation.MovementGate.Pause(nav.ManualMovement, now, ref manualUntil);
        var unavailable = client.IsPvP || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon] ||
            objects.LocalPlayer is { IsDead: true };
        if (manual || unavailable)
        {
            // Do not discard dialogue, CG or an outstanding offer just because
            // a movement binding was pressed. A cancelled route must be replanned.
            var why = manual ? "手动移动中，松开后自动继续。" : "等待角色恢复行动或离开副本、对战区域。";
            if (!recovery.Pending && (nav.Running || passage != null || mapDirect != null || mapRoute ||
                unavailable && run.Active))
                Recover(manual ? "已停止原路线，等待重新规划。" : why, failure: false, interruptedRoute: manual && !unavailable);
            if (manual || resumed || !recovery.Pending) Note(why);
            // Keep an in-flight offer's journal baseline current even if the
            // player holds a direction for several seconds. Never send input.
            if (manual && !unavailable && !loading && !recovery.Pending && current != 0 &&
                offerSession is { Yielded: false } && options.WatchOffers)
                ObserveAcceptance(now, observeOnly: true);
            recovery.Wait();
            return true;
        }
        if (resumed)
        {
            var status = loading || current == 0 ? "等待地图和角色数据恢复。" :
                InMovie ? "正在播放剧情，结束后自动继续。" :
                flags[ConditionFlag.InCombat] ? "等待战斗结束。" :
                dialog.InEvent || dialog.RecoveryWindow ? "正在核对当前交互窗口。" :
                recovery.Pending ? "正在核对位置和原路线。" :
                offerSession != null ? "正在核对任务接取进度。" : "已恢复任务检查。";
            Note($"手动移动已结束，{status}");
        }
        if (recovery.Pending && !flags[ConditionFlag.InCombat]) return PollRecovery(now, loading);
        if (current == 0 && !loading) return true;
        return false;
    }

    private bool PollRecovery(long now, bool loading)
    {
        if (now < retryPoll) return true;
        retryPoll = now + 200;
        if (loading || identity.ContentId == 0 || identity.ContentId != ExecutionOwner ||
            client.TerritoryType is 0 or > ushort.MaxValue || objects.LocalPlayer is not { } actor ||
            !Expedition.Valid(actor.Position) || !WayNavigation.InputAvailable || actor.IsCasting ||
            ride.Transition || ride.Restricted || flags[ConditionFlag.UsingChocoboTaxi] ||
            dialog.ReadInput() != QuestInteraction.InputState.Clear || crystals.ConfirmPending ||
            ferry.Occupied || !nav.FreeForInteraction(now))
        {
            recovery.Wait();
            return true;
        }
        var resumeTalk = !recoveryMap && run.Mode != RouteMode.Lead && dialog.InEvent && dialog.ResumeTalk &&
            QuestCutscene.CurrentQuest(chosen, activeRun: true);
        // A live prompt is not permission to replay a selection. A visible
        // ordinary Talk page can safely re-enter the normal dialogue verifier.
        if (!resumeTalk && (dialog.RecoveryWindow || dialog.InEvent || InMovie || gui.GameUiHidden) ||
            Unsafe(resumeTalk, travelling: true, allowMovie: resumeTalk && options.AutoHandleScenes) != null ||
            !resumeTalk && (flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
                flags[ConditionFlag.OccupiedInQuestEvent]) ||
            ride.Mounted && !options.Mount || ride.Flying && !options.Flight)
        {
            recovery.Wait();
            return true;
        }
        var area = (ushort)client.TerritoryType;
        var entries = reader.ReadJournal();
        var item = recoveryMap ? null : entries.FirstOrDefault(q => q.Id == chosen);
        var stamp = item == null ? 0 : reader.ReadProgress(item);
        var done = !recoveryMap && item == null && reader.Completed(chosen);
        if (!recovery.Ready(new(area, item?.Sequence ?? 0, stamp, done), now, !recoveryMap))
        {
            if (!recoveryMap && !BatchActive && recovery.NoJournal)
                Note("未找到原任务或尚未确认完成，保留进度并等待任务日志更新。");
            if (!recoveryMap && BatchActive && recovery.NoJournal)
            {
                recovery.Released();
                FinishBatchItem(now, false, "多次核对后仍未找到可执行的任务记录。");
            }
            return true;
        }
        if (recovery.ReleaseUnusedCharge(RecoveryKey, now))
            Note("原路线已释放，未观察到读条、转场、确认或金币变化，恢复当前费用策略。");
        owner = actor.EntityId;
        position = actor.Position;
        zone = area;
        journal = entries;
        run.ObserveJournal(identity.ContentId, entries);
        var defer = recovery.Defer;
        var reason = recovery.Reason;
        if (recoveryMap)
        {
            recovery.Released();
            RecoverMap(reason, now, defer && !StandaloneFollow);
            return true;
        }
        if (defer && BatchActive && !resumeTalk && item != null && run.Current(item, stamp))
        {
            recovery.Released();
            FinishBatchItem(now, false, "当前阶段多次重试未推进，保留任务。");
            return true;
        }
        selected = item;
        goals = [];
        PrepareRide();
        if (!run.ResumeHeld(item, stamp, area, now, done)) return true;
        recovery.Released();
        context = "";
        next = now;
        Note(run.State == Journey.Planning ? "已按当前任务进度与角色位置重新规划。" : run.Status);
        return true;
    }
}
