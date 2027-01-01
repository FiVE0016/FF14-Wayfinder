using System.Numerics;

namespace Wayfinder;

public sealed partial class Plugin
{
    private OfferEvidence offerEvidence = new();
    private OfferRetry? offerRetry;

    // One different attempt per visit. The existing queue owns subsequent
    // retries. Never retain game pointers, callbacks or an old menu index.
    private sealed record OfferRetry(string Cause, string Tactic, ulong Instance, bool UseRowEvent, bool RowChange)
    {
        internal Vector3? Stand;
        internal long Started;
        internal bool Requested;
        internal int CatalogVersion = -1;
    }

    private void InvestigateOffer(OfferSession step, OfferObstacle issue, long now)
    {
        var entry = step.Quest;
        var cause = issue switch
        {
            OfferObstacle.Unsent => "接取交互未发出",
            OfferObstacle.TalkOnly => "发放人对白结束未弹出接取窗",
            OfferObstacle.MissingRow => "发放人菜单没有可选任务行",
            OfferObstacle.SelectionLost => "选中任务后未弹出接取窗",
            OfferObstacle.Prompt => "已出现接取窗或剧情",
            OfferObstacle.Busy => "接取事件仍在进行",
            OfferObstacle.Conflict => "接取对象或窗口冲突",
            OfferObstacle.Receipt => "已提交等待任务登记",
            _ => "发放人未响应",
        };
        var current = catalog.Rows.FirstOrDefault(q => q.Id == entry.Id);
        var eligible = catalog.Ready && OfferEvidence.Eligible(entry, current, zone) &&
            QuestInteraction.JournalHasRoom() && !SkipWeapon(entry.Id);
        var marker = QuestCatalog.AvailableHere(entry, zone);
        var retired = issue is (OfferObstacle.MissingRow or OfferObstacle.SelectionLost) &&
            dialog.OfferListVisible && dialog.BackOfferList();
        var previous = offerRetry;
        var original = FindIssuer(entry);
        var other = eligible && previous == null ? FindIssuer(entry, step.Issuer.ObjectId) : null;
        var canMove = original.ObjectId == step.Issuer.ObjectId && original.ObjectId != 0 &&
            Vector3.DistanceSquared(position, original.Position) <= 64 && !ride.Mounted && !ride.Flying && !ride.InWater;
        const string alternate = "同发放人其他实例", stand = "换侧接近发放人";
        var rejected = !step.Selected && OfferEvidence.Rejected(issue, marker, step.NegativeList);
        var mode = rejected || previous != null || !eligible || (!retired && (dialog.InEvent || dialog.RecoveryWindow)) ?
            OfferRemedy.None : OfferEvidence.Choose(issue, other is { ObjectId: not 0 }, canMove,
                Experience(cause, alternate), Experience(cause, stand));
        var tactic = rejected ? "撤回候选，等待新证据" : mode switch
        {
            OfferRemedy.OtherInstance => alternate,
            OfferRemedy.StepAside => stand,
            OfferRemedy.SwitchRow => step.UseRowEvent ? "重开后菜单回调" : "重开后点击任务行",
            _ => "保留待复核",
        };
        var requirement = rejected || !marker ? "待核实" : eligible ? "可接" :
            current is { Reason.Length: > 0 } ? current.Reason : "接取条件变化";
        var report = $"任务 {entry.Id} 发放人 {entry.Issuer} {cause} {step.WaitingMs / 1000} 秒 · " +
            $"{step.Window} · {step.Reason} · {requirement} 标记 {marker} 实例 {original.ObjectId != 0} " +
            $"可交互 {original.ObjectId != 0 && dialog.CanReach(original)} 退出列表 {retired} 方案 {tactic}";
#if JOURNAL
        WayJournal.Note("接取现场复核", report, true);
#endif
        if (options.Diagnostics) log.Information("[WAYFINDER] {Review}", report);
        if (issue != OfferObstacle.Receipt)
        {
            var feedback = issue switch
            {
                OfferObstacle.Silent or OfferObstacle.SelectionLost or OfferObstacle.TalkOnly => AttemptResult.NoReply,
                OfferObstacle.MissingRow when offerEvidence.Denied => AttemptResult.Rejected,
                _ => AttemptResult.Unavailable
            };
            Attempt(previous?.Cause ?? "接取发放人", previous?.Tactic ?? "直接交互", feedback, entry.Issuer);
        }
        if (rejected)
        {
            WithdrawOffer(entry, $"{cause} · {step.Reason}", true);
            return;
        }
        if (mode == OfferRemedy.None)
        {
            DeferOffer($"{cause} · {requirement} · {step.Reason}");
            return;
        }
        var retry = new OfferRetry(cause, tactic,
            mode == OfferRemedy.OtherInstance ? other!.ObjectId : step.Issuer.ObjectId,
            mode == OfferRemedy.SwitchRow ? !step.UseRowEvent : step.UseRowEvent, mode == OfferRemedy.SwitchRow);
        if (mode == OfferRemedy.StepAside)
        {
            var side = 1 + (sweep?.Attempts(entry.Id) ?? followRetries) % 2;
            retry.Stand = WayRoute.NextStand(position, original.Position, position, ref side);
            if (retry.Stand == null) { DeferOffer($"{cause} · 无其他接近位置"); return; }
        }
        offerRetry = retry;
        Attempt(cause, tactic, AttemptResult.Proposed, entry.Issuer);
        offerSession = null;
        ResetAcceptance();
        // UpdateMap reads registration and completion before any new request.
        // Wait for the old choice list to disappear and rebind only a fresh UI.
        mapTick = now + (retired ? 1000 : 500);
        arrival = 0;
        mapStatus = $"{cause} · {tactic}";
        Note(mapStatus);
    }

    private bool PrepareOfferRetry(CatalogQuest entry, Objective goal, OfferRetry retry, long now)
    {
        if (goal.ObjectId != retry.Instance || goal.Name.Trim() != entry.IssuerName || zone != entry.Territory ||
            retry.CatalogVersion != catalog.Version &&
            !OfferEvidence.Eligible(entry, catalog.Rows.FirstOrDefault(q => q.Id == entry.Id), zone) ||
            !QuestInteraction.JournalHasRoom())
        {
            nav.Stop();
            Attempt(retry.Cause, retry.Tactic, AttemptResult.Unavailable, entry.Issuer);
            DeferOffer("发放人或接取条件变化，重新核实任务。");
            return true;
        }
        retry.CatalogVersion = catalog.Version;
        if (retry.Stand is not { } stand) return false;
        if (retry.Started == 0) retry.Started = now;
        var state = now - retry.Started > 8000 || ride.Mounted || ride.Flying || ride.InWater ||
            Vector3.DistanceSquared(goal.Position, stand) > 9 ||
            Vector3.DistanceSquared(position, stand) > 100 ? TravelState.Blocked :
            nav.Move(position, stand, .55f, now);
        if (state == TravelState.Arrived)
        {
            retry.Stand = null;
            arrival = 0;
        }
        else if (state == TravelState.Blocked)
        {
            nav.Stop();
            Attempt(retry.Cause, retry.Tactic, AttemptResult.Unavailable, entry.Issuer);
            DeferOffer("发放人附近换位未能完成，保留任务。");
        }
        return true;
    }
}
