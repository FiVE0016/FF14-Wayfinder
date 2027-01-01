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
        if (!recovery.Watching || !(recovery.Pending || mapRoute || pathfinderTrip != null || passage is { Mode: Transport.Realm })) return;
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
        if (!recoveryMap && run.Requested && run.QuestId != 0 && chosen != run.QuestId)
        {
            chosen = run.QuestId;
            chosenOwner = journeyOwner;
        }
        if (!recoveryMap && !run.Active && batch is not { Launched: true })
        {
            // Between items there is no journey to release.
            if (batch != null) nextBatch = now + 1500;
            Note(reason);
            return;
        }
        uncertain |= UnsettledTravel || UnsettledMapTravel || pathfinderTrip is { MayCharge: true };
        interruptedRoute &= !ferry.Submitted && !crystals.ConfirmPending &&
            (passage is { Mode: Transport.Realm, CrossZone: true, FerryUsed: false, TicketWindow: 0 } ||
             mapRoute && remoteTransfer && mapDirect == null || pathfinderTrip is { MayCharge: true });
        var message = reason + (uncertain ? " 等待核实原行程，暂不重复付费。" : " 将自动复核并继续。");
        recovery.Hold(RecoveryKey, now, message, uncertain, failure, interruptedRoute);
#if JOURNAL
        WayJournal.Note("保留目标待恢复", $"类别 {WayJournal.Category(reason)} 地图模式 {recoveryMap} 费用待核实 {uncertain} 路线中断 {interruptedRoute}", failure);
#endif
        if (recoveryMap) mapStatus = message;
        else run.Hold(chosen, run.Mode, message);
        ResetInputs();
        retryPoll = now + 300;
        Note(message);
    }

    private void QueueLaunch(RouteMode mode, string reason)
    {
        if (chosen == 0 || chosenOwner == 0)
        {
            Note(reason);
            return;
        }
        ResetAcceptance();
        EndEmote(Environment.TickCount64);
        sceneGrace = 0;
        journeyOwner = chosenOwner;
#if JOURNAL
        WayJournal.Begin("等待任务启动", $"任务 {chosen} 模式 {mode}");
#endif
        run.Hold(chosen, mode, reason);
        Recover(reason, failure: false);
    }

    // Check ownership before consulting any new character's quest journal.
    // A loading screen may temporarily expose no player or no content ID.
    private bool YieldControl(long now)
    {
        if (!Executing) { manualUntil = 0; if(registeredStart.Quest==0) dialog.ResetWindows(); return false; }
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];
        var current = identity.ContentId;
        if (!Expedition.OwnsCharacter(ExecutionOwner, current, client.IsLoggedIn, flags[ConditionFlag.LoggingOut]))
        {
            if (loading && !flags[ConditionFlag.LoggingOut] && (current == 0 || current == ExecutionOwner))
                return true;
            if (!recovery.Pending) Recover("等待原角色重新登录，保留任务。", failure: false);
            recovery.Wait();
            return true;
        }
        var (manual, resumed) = WayNavigation.MovementGate.Pause(nav.ManualMovement, now, ref manualUntil);
#if JOURNAL
        WayJournal.Manual(manual, nav.ManualMovement);
#endif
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
        // A following offer gets first refusal in UpdateMap. In recovery
        // there is no active route to retire an old menu on our behalf.
        if(!loading && pathfinderTrip == null && (following==null || recovery.Pending) && CloseTaskWindows(now)) return true;
        if (recovery.Pending)
        {
            if (!flags[ConditionFlag.InCombat]) return PollRecovery(now, loading);
            // Keep the held task and fee history. A brief combat flag drop
            // must not let a stale journal sample resume travel mid-fight.
            recovery.Wait();
        }
        if (current == 0 && !loading) return true;
        return false;
    }

    private bool CloseTaskWindows(long now,bool registered=false)
    {
        if(!options.CloseTaskWindows || identity.ContentId==0 || client.IsPvP || !client.IsLoggedIn ||
           (registered ? registeredStart.Quest==0 || registeredStart.Owner!=identity.ContentId :
               !Executing || identity.ContentId!=ExecutionOwner) ||
           now<typingUntil || nav.ManualMovement || InMovie || gui.GameUiHidden || flags[ConditionFlag.InCombat] ||
           flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || flags[ConditionFlag.LoggingOut] ||
           flags[ConditionFlag.UsingChocoboTaxi] || objects.LocalPlayer is not {IsDead:false,IsCasting:false} ||
           !WayNavigation.InputAvailable || offerSession!=null || acceptance.Active || cutscene.Active) return false;
        bool travelling=cityTrip!=null || ticketTrip!=null || passage!=null || mapDirect!=null ||
            mapGate!=null || mapSpatial!=null || UnsettledMapTravel || UnsettledTravel || AvoidRebill;
        var quest=registered ? registeredStart.Quest : run.Mode!=RouteMode.Lead && (run.Active || run.Requested) &&
            (!MapActive || BatchActive) && batch is not {Launched:false} ? run.QuestId : 0;
        if(!dialog.ClearWindows(now,quest,run.Locked?.ObjectId??0,travelling,out var closed)) return false;
        if (dialog.ExitWait is { } wait && closed == null) Note(wait);
        if(closed!=null)
        {
            Note($"正在关闭无关窗口 {closed}，随后继续任务。");
#if JOURNAL
            WayJournal.Note("自动关闭无关窗口",$"窗口 {closed} 任务 {quest}");
#endif
        }
        return true;
    }

    private bool PollRecovery(long now, bool loading)
    {
        if (now < retryPoll) return true;
        retryPoll = now + 200;
        if (loading || identity.ContentId == 0 || identity.ContentId != ExecutionOwner ||
            client.TerritoryType is 0 or > ushort.MaxValue || objects.LocalPlayer is not { } actor ||
            !Expedition.Valid(actor.Position) || !WayNavigation.InputAvailable || actor.IsCasting ||
            ride.Transition || ride.Restricted || flags[ConditionFlag.UsingChocoboTaxi] ||
            dialog.ReadInput() != QuestInteraction.InputState.Clear || !nav.FreeForInteraction(now))
        {
            recovery.Wait();
            return true;
        }
        // Ferry.Occupied includes every quest event. Test for an owned
        // dialogue first and let the usual verifier decide which action fits.
        var resumeTalk = !recoveryMap && run.Mode != RouteMode.Lead && !InMovie && !gui.GameUiHidden &&
            dialog.InEvent && !AvoidRebill && dialog.TaskEvent(chosen,run.Locked?.ObjectId??0) &&
            (dialog.OpenDialogue || options.SelectOptions && dialog.OpenConfirmation(chosen)) &&
            QuestCutscene.CurrentQuest(chosen, activeRun: true);
        var resumeOffer = recoveryMap && offerSession != null && !AvoidRebill && !crystals.ConfirmPending &&
            !InMovie && !gui.GameUiHidden && !ferry.Submitted;
        if (!resumeTalk && !resumeOffer && (crystals.ConfirmPending || dialog.RecoveryWindow || dialog.InEvent || InMovie || gui.GameUiHidden) ||
            Unsafe(resumeTalk || resumeOffer, travelling: true, allowMovie: resumeTalk && options.AutoHandleScenes) != null ||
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
            if (!recoveryMap && BatchActive && recovery.NoJournal && !run.ReceiptPending && !AvoidRebill)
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
#if JOURNAL
        if (recoveryMap) WayJournal.Frame(now, zone, position, "复核地图任务", offerSession?.Issuer);
        else WayJournal.Frame(now, zone, position, run.State, null);
        WayJournal.Note("恢复条件已核实", $"地图模式 {recoveryMap} 任务 {item?.Id ?? 0} 阶段 {item?.Sequence ?? 0} 已完成 {done} 续接对白 {resumeTalk}");
#endif
        journal = entries;
        run.ObserveJournal(identity.ContentId, entries);
        var defer = recovery.Defer;
        var reason = recovery.Reason;
        if (recoveryMap)
        {
            recovery.Released();
            RecoverMap(reason, now, defer && following == null);
            return true;
        }
        if (defer && procurement == null && BatchActive && !run.ReceiptPending && !AvoidRebill && !resumeTalk && item != null && run.Current(item, stamp))
        {
            recovery.Released();
            FinishBatchItem(now, false, "当前阶段多次重试未推进，保留任务。");
            return true;
        }
        selected = item;
        goals = [];
        PrepareRide();
        if (!run.ResumeHeld(item, stamp, area, now, done))
        {
            if (!run.Requested && !run.Active) recovery.Released();
            return true;
        }
        recovery.Released();
        context = "";
#if JOURNAL
        WayJournal.Note("恢复原任务", $"任务 {chosen} 状态 {run.State}");
#endif
        next = now;
        Note(run.State == Journey.Planning ? "已按当前任务进度与角色位置重新规划。" : run.Status);
        return true;
    }
}
