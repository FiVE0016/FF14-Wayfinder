using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;

namespace Wayfinder;

public sealed partial class Plugin
{
    private AcceptedBatch? batch;
    private long nextBatch;
    private readonly HashSet<uint> deferredFollows = [];
    private (uint Id, byte Sequence) checkedDuty;
    private bool requiresDuty;

    private bool DeferDuty(long now, QuestEntry item)
    {
        if (checkedDuty != (item.Id, item.Sequence))
        {
            requiresDuty = data.GetExcelSheet<Quest>().GetRowOrDefault(item.Id) is { } row &&
                QuestReader.RequiresDuty(row, item.Sequence, data.GetExcelSheet<Level>(),
                    data.GetExcelSheet<TerritoryType>(), name => data.GetExcelSheet<Lumina.Excel.RawRow>(null, name));
            checkedDuty = (item.Id, item.Sequence);
        }
        if (!requiresDuty || run.Active && (dialog.Active || dialog.InEvent || dialog.RecoveryWindow ||
            crystals.ConfirmPending || ferry.Occupied)) return false;
        FinishBatchItem(now, false, $"阶段 {item.Sequence} 需要进入副本或对战区域，本轮不再重试。", skipRetry: true);
        return true;
    }

    private bool BatchActive => batch != null && following == null;
    private string BatchStatus => batch?.Status ?? "";

    private void StartBatch()
    {
        if (Executing || disposed) return;
        if (journalOwner == 0 || identity.ContentId != 0 && identity.ContentId != journalOwner)
        {
            hint = "等待当前角色和任务列表刷新。";
            hintUntil = Environment.TickCount64 + 4000;
            next = 0;
            return;
        }
        BeginBatch(journal.Where(Matches), false);
    }

    private void StartMapBatch(QuestEntry[] items)
    {
        if (run.Active || BatchActive || !MapActive || disposed) return;
        BeginBatch(items, true);
    }

    private void BeginBatch(IEnumerable<QuestEntry> items, bool map)
    {
        var candidates=items.ToArray();
        var queue = new AcceptedBatch(map ? sweep?.Owner ?? 0 : journalOwner,
            candidates.Where(item=>!SkipWeapon(item.Id)), map);
        if (queue.Total == 0)
        {
            if (map) MapBatchFinished([]);
            else
            {
                hint = candidates.Length==0 ? "当前筛选范围内没有已接任务。" : WeaponHint;
                hintUntil = Environment.TickCount64 + 4000;
            }
            return;
        }
        ResetAcceptance();
        run.Clear();
        hintUntil = 0;
        deferredFollows.Clear();
        batch = queue;
#if JOURNAL
        WayJournal.Begin("开始任务列表", $"共 {queue.Total} 项");
        WayJournal.Note("列表就绪", $"共 {queue.Total} 项 地图模式 {map}");
        foreach(var item in candidates.Where(item=>SkipWeapon(item.Id)))
            WayJournal.Note("跳过发光武器任务",$"任务 {item.Id}");
#endif
        nextBatch = 0;
        Note($"开始连续执行列表内的 {queue.Total} 项已接任务。", queue.Current.Id);
    }

    // Moving to another item never abandons a quest or resets its game progress.
    // Only a positive game completion is counted. Keep blocked IDs for map mode.
    private void FinishBatchItem(long now, bool completed, string reason, bool skipRetry = false)
    {
        if (batch is not { } queue) return;
        if (!completed && queue.Launched && (run.ReceiptPending || UnsettledTravel || AvoidRebill))
        {
            // A different task would discard the interaction or transaction receipt.
            // Keep this run intact until its own journal or transfer confirms progress.
            if (!recovery.Pending && run.State != Journey.Recovering)
                Recover("等待当前操作回执，保留任务。", uncertain: UnsettledTravel, failure: false);
            return;
        }
        var title = queue.Current.Name;
        pendingPathfinder = null;
        EndEmote(now, completed);
        EndProcurement();
        if (run.Active)
        {
            ResetInputs();
            if (completed) run.Pause(reason, true);
            else run.Cancel(reason); // the retry queue now owns this objective
        }
        var completedId = queue.Current.Id;
        handIns.Ignore(queue.Owner, completedId);
        checkedCompletion = run.Revision;
        if (queue.Map && skipRetry && !completed) sweep?.Shelve(completedId);
        queue.Finish(completed, skipRetry);
#if JOURNAL
        if (!completed && skipRetry)
            WayJournal.Note("列表任务本轮暂放", $"任务 {completedId} {reason}");
        else
            WayJournal.Note(completed ? "列表任务完成" : "任务保留待复核", $"任务 {completedId}", !completed);
#endif
        Note($"{(completed ? "已完成" : "暂放")}「{title}」 · {reason}", completedId);
        if (completed && BeginFollow(queue.Owner, completedId, now)) return;
        ContinueBatch(now);
    }

    private void ContinueBatch(long now)
    {
        if (batch is not { } queue) return;
        if (queue.Done)
        {
            if (!queue.Map && queue.RetryDeferred())
            {
                nextBatch = now + queue.RetryDelayMs;
#if JOURNAL
                WayJournal.Note("列表保留待重试", $"间隔 {queue.RetryDelayMs / 1000} 秒");
#endif
                Note("本轮还有未完成的任务，稍后自动复核剩余列表。");
                return;
            }
            batch = null;
#if JOURNAL
            WayJournal.Note("列表本轮结束", $"完成 {queue.Completed} 暂放 {queue.Deferred.Count}");
#endif
            var summary = $"列表执行结束，已完成 {queue.Completed} 项，暂放 {queue.Deferred.Count} 项。";
            Note(summary);
            hint = summary;
            hintUntil = now + 10000;
            if (queue.Map && MapActive) MapBatchFinished([.. queue.Deferred]);
            return;
        }
        nextBatch = now + 500;
    }

    // Between quests we still own the queue, but never the previous dialogue.
    // Wait for its final UI and any navigation lease to be released.
    private bool UpdateBatch(long now)
    {
        if (batch is not { } queue) return false;
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];
        var current = identity.ContentId;
        if (current != 0 && current != queue.Owner)
        {
            Note("等待原角色返回，再继续任务列表。");
            return true;
        }
        if (!loading && (current == 0 || !client.IsLoggedIn || flags[ConditionFlag.LoggingOut] ||
            client.IsPvP || flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon] || flags[ConditionFlag.Unconscious]))
            return true;
        if (queue.Launched)
        {
            if (run.QuestId != queue.Current.Id || chosen != queue.Current.Id)
            {
                // Never advance a different quest under the queue's ownership.
                ResetInputs();
                run.Clear();
                queue.Launched = false;
                nextBatch = now + 500;
                Note("当前任务发生变化，重新核对列表中的任务。");
                return true;
            }
            if (run.Active) return false;
            if (run.State == Journey.Complete)
                FinishBatchItem(now, true, "游戏已确认任务完成。");
            else Recover(run.Status);
            return true;
        }
        if (loading || current == 0 || client.TerritoryType is 0 or > ushort.MaxValue ||
            !WayNavigation.InputAvailable || objects.LocalPlayer is not { } actor) return true;
        var input = dialog.ReadInput();
        if (nav.ManualMovement) { nextBatch = now + 500; return true; }
        if (now < nextBatch || input != QuestInteraction.InputState.Clear) return true;
        nextBatch = now + 200;
        if (Unsafe(false) != null || actor.IsCasting || dialog.InEvent || dialog.RecoveryWindow ||
            crystals.ConfirmPending || ferry.Occupied ||
            !nav.FreeForInteraction(now))
        {
            Note("等待当前操作结束，再继续任务列表。");
            return true;
        }
        var snapshot = reader.ReadJournal();
        HashSet<uint>? visible = null;
        bool Visible(uint id)
        {
            if (visible == null)
            {
                visible = [];
                foreach (var obj in objects)
                    if (obj.IsTargetable && obj.BaseId is >= 1000000 and < 3000000)
                        visible.Add(obj.BaseId);
            }
            return visible.Contains(id);
        }
        ulong Stamp(uint id) => snapshot.FirstOrDefault(q => q.Id == id) is { } q ? reader.ReadProgress(q) : 0;
        if (queue.PreferRetry((ushort)client.TerritoryType, actor.Position, Stamp, Visible))
        {
            Note("按任务进度、现场对象和当前位置调整复核顺序。", queue.Current.Id);
#if JOURNAL
            WayJournal.Note("调整复核顺序", $"优先任务 {queue.Current.Id}");
#endif
        }
        var item = snapshot.FirstOrDefault(q => q.Id == queue.Current.Id);
        if (item == null || reader.ReadProgress(item) == 0)
        {
            if (!queue.Missing(now)) return true;
            var done = item == null && reader.Completed(queue.Current.Id);
            FinishBatchItem(now, done, done ? "游戏已确认任务完成。" : "已接列表中未找到可执行的任务。");
            return true;
        }
        queue.Present();
        if (DeferDuty(now, item)) return true;
        owner = actor.EntityId;
        zone = (ushort)client.TerritoryType;
        position = actor.Position;
        journal = snapshot;
        Select(item.Id);
        queue.Launched = true;
        StartChecked(RouteMode.Continuous);
        return true;
    }

    private bool BatchJournalGap(long now, ulong stamp, bool completed)
    {
        if (batch == null) return false;
        if (stamp != 0 || completed)
        {
            batch.Present();
            // Wait for the expedition's progress debounce and the previous
            // dialogue to finish before acting on a new objective.
            return !completed && selected != null && run.Current(selected, stamp) && DeferDuty(now, selected);
        }
        if (nav.Running) nav.Stop();
        if (batch.Missing(now) && !dialog.InEvent && !dialog.RecoveryWindow)
            FinishBatchItem(now, false, "未确认任务仍在已接列表中。");
        return true;
    }

    private void RouteFailure(long now, string reason, bool exhausted)
    {
        if (exhausted && procurement is { } purchase && !UnsettledTravel && !AvoidRebill)
        {
            if (purchase.CrystalVisit)
            {
                VisitFailed(purchase, purchase.Returning ? purchase.Home : purchase.Order!.Quote.World, now);
                return;
            }
            RejectSource(purchase, now, reason, route: true);
            return;
        }
#if JOURNAL
        WayJournal.Note("本段路线未完成", $"任务 {chosen} 类别 {WayJournal.Category(reason)} 路线尝试用尽 {exhausted}", true);
#endif
        if (exhausted && AdvanceSearch(now, failedRoute: true)) return;
        if (exhausted && !ride.Flying && !ride.Transition && !dialog.InEvent && !UnsettledTravel &&
            run.TryAnotherSite(goals, now))
        {
            ResetInputs(keepDive: true);
            Note(run.Status);
            return;
        }
        if (exhausted && BatchActive && !ride.Transition && !ride.Flying && !dialog.InEvent &&
            !dialog.RecoveryWindow && !crystals.ConfirmPending && !ferry.Occupied && !nav.ManualMovement)
            FinishBatchItem(now, false, reason);
        else Recover(reason, uncertain: crystals.ConfirmPending || UnsettledTravel);
    }

    private bool DeferBatchStep(long now, Decision step, ulong stamp)
    {
        if (procurement != null) return false;
        if (batch is not { } queue || !run.Active) return false;
        if (step.Intent == Intent.Travel && step.Goal is { } target && target.Territory != zone &&
            QuestReader.IsDutyArea(data.GetExcelSheet<TerritoryType>(), target.Territory))
        {
            // A single marker in an instance does not rule out an outdoor alternative.
            var onlyDuty = QuestReader.OnlyDutyTargets(data.GetExcelSheet<TerritoryType>(), goals);
            FinishBatchItem(now, false, onlyDuty ? "当前目标均在副本或对战区域，本轮不再重试。" :
                "所选目标在副本或对战区域，稍后复核其他地点。", skipRetry: onlyDuty);
            return true;
        }
        if (run.DeliveryAttemptsExhausted && selected != null && run.Current(selected, stamp) &&
            !dialog.Active && !dialog.InEvent && !dialog.RecoveryWindow && !run.ReceiptPending)
        {
            FinishBatchItem(now, false, "按计划复核后仍未完成交付，保留任务，继续下一项。");
            return true;
        }
        var waiting = !run.WaitingToReopen(now) && step.Intent == Intent.Wait &&
            !(emoteAttempt is { Sent: > 0 } action && now - action.Sent < 7000) &&
            run.State is (Journey.AwaitProgress or Journey.Planning or Journey.Travelling) &&
            selected != null && run.Current(selected, stamp) && !dialog.InEvent && !dialog.OpenDialogue &&
            !nav.Running && !nav.Stopping && !dialog.Active && !ride.Transition &&
            (run.State == Journey.Planning || !ride.Mounted && !ride.Flying) &&
            dialog.AcceptanceBlocker() == null && !crystals.ConfirmPending && !ferry.Occupied;
        if (!queue.Stalled(now, run.Steps, waiting)) return false;
        if (selected != null) queue.RememberWait(selected, stamp, zone, position, goals, run.Steps > 0);
        if (emoteAttempt is { } pending)
        {
            FinishBatchItem(now, false, $"「{pending.Action.Name}」未完成，{pending.Last}。");
            return true;
        }
        FinishBatchItem(now, false, run.State == Journey.AwaitProgress ?
            "到达标记后仍需其他任务条件。" : "暂未找到可以继续的任务目标。");
        return true;
    }
}
