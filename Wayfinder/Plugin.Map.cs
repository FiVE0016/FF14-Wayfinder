using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;

namespace Wayfinder;

public sealed partial class Plugin
{
    private MapSweep? sweep;
    private sealed record FollowUp(ulong Owner, uint Source);
    private FollowUp? following;
    private int followRetries;
    private long firstEmptyScan;
    private int checkedCompletion;
    private bool MapActive => sweep != null || following != null;
    private bool StandaloneFollow => following != null && batch == null && sweep == null;
    private uint[] mapRound = [];
    private CatalogQuest? seeking;
    private OfferSession? offerSession;
    private bool mapRoute, triedTransport, registeredOffer;
    private bool issuingTransfer, remoteTransfer;
    private bool UnsettledMapTravel => issuingTransfer || mapDirect is { Submitted: true } ||
        mapRoute && remoteTransfer;
    private CrystalTrip? mapDirect;
    private SpatialTrip? mapSpatial;
    private GateTrip? mapGate;
    private long mapTick, mapWait, arrival, idleAfterOffer;
    private int waitVersion = -1;
    private string mapStatus = "";
    private string MapPhase => recovery.Pending ? "复核地图任务" : registeredOffer ? "核对已接任务" :
        offerSession?.Phase ?? (seeking != null ? "前往任务发放人" : following != null ? "核对后续任务" : "核对地图任务");

    // A follow-up borrows the offer/issuer machinery, never the map-wide
    // scan. Keep any existing queue and its original issuing territory intact.
    private bool BeginFollow(ulong actor, uint source, long now)
    {
        if (!options.ContinueChain || actor == 0 || source is <= 0x10000 or > 0x1ffff ||
            identity.ContentId != actor || SkipWeapon(source) || !reader.Completed(source)) return false;
        handIns.Ignore(actor, source);
        following = new(actor, source);
        followRetries = 0;
#if JOURNAL
        WayJournal.Begin("开始后续任务", $"前置任务 {source}");
        WayJournal.Note("查找后续任务", $"前置任务 {source}");
#endif
        firstEmptyScan = 0;
        ResetAcceptance();
        ClearOfferTrip();
        mapTick = now + 350;
        mapWait = now;
        waitVersion = catalog.Version;
        catalog.Refresh();
        mapStatus = $"已完成任务 {source}，正在核对同系列的下一项任务。";
        Note(mapStatus);
        return true;
    }

    private void EndFollow(string reason, QuestEntry? accepted = null)
    {
        if (following is not { } chain) return;
        var now = Environment.TickCount64;
        if (identity.ContentId == 0) return;
        if (chain.Owner != identity.ContentId)
        { Note("等待原角色返回，再继续后续任务。"); return; }
        following = null;
#if JOURNAL
        WayJournal.Note("后续任务核对结束", $"已接任务 {accepted?.Id ?? 0}");
#endif
        ClearOfferTrip();
        ResetAcceptance();
        waitVersion = -1;
        mapStatus = "";
        Note(reason);
        if (batch != null)
        {
            if (accepted != null && batch.Prioritize(accepted) && batch.Map && !mapRound.Contains(accepted.Id))
                mapRound = [.. mapRound, accepted.Id];
            ContinueBatch(now);
            return;
        }
        if (accepted == null)
        {
            hint = reason;
            hintUntil = now + 6000;
            next = 0;
            return;
        }
        if (!Matches(accepted)) filter = "";
        Select(accepted.Id);
        StartChecked(RouteMode.Continuous);
    }

    private CatalogQuest? NextFollow(FollowUp chain)
    {
        var skip = new HashSet<uint> { chain.Source };
        if (batch != null)
        {
            skip.UnionWith(batch.Deferred);
            skip.UnionWith(deferredFollows);
        }
        if (sweep != null) skip.UnionWith(sweep.Handled);
        return catalog.Successor(chain.Source, journal, position, zone, skip, options.SkipWeaponQuests);
    }

    private void StartMap()
    {
        if (disposed || Executing || !catalog.Ready || catalogArea == 0 || catalogOwner == 0 ||
            identity.ContentId != 0 && identity.ContentId != catalogOwner ||
            client.TerritoryType != 0 && client.TerritoryType != catalogArea) return;
        ResetAcceptance();
        sweep = new(catalogOwner, catalogArea);
        sweep.Remember(catalog.ForAutomation(options.SkipWeaponQuests));
#if JOURNAL
        WayJournal.Begin("开始地图任务", $"区域 {catalogArea}");
#endif
        firstEmptyScan = 0;
        filter = "";
        mapRound = [];
        mapTick = 0;
        mapStatus = $"正在核对{Region(catalogArea)}的任务";
        Note(mapStatus);
        MapBatchFinished([]);
    }

    private void ClearOfferTrip()
    {
        pendingPathfinder = null;
        cityTrip = null;
        ticketTrip = null;
        seeking = null;
        offerSession = null;
        offerRetry = null;
        mapRoute = triedTransport = registeredOffer = false;
        issuingTransfer = remoteTransfer = false;
        mapDirect = null;
        mapSpatial = null;
        mapGate = null;
        idleAfterOffer = arrival = 0;
    }

    // Recover has already released our navigation lease. Keep the exact offer
    // session across interruptions: it records callbacks sent before a load.
    private void RecoverMap(string reason, long now, bool defer)
    {
        mapSpatial = null;
        mapGate = null;
        mapRoute = triedTransport = issuingTransfer = remoteTransfer = false;
        mapDirect = null;
        arrival = idleAfterOffer = 0;
        mapTick = now + 750;
        mapWait = now;
        HoldAcceptance(now);
        if (defer && offerSession != null)
        {
            // A delayed acceptance can still reach the journal. Wait for it
            // without pressing Accept again, even if the menu was recreated.
            offerSession.Yield();
        }
        else if (defer && seeking != null)
        {
            DeferOffer(reason);
            return;
        }
        if (waitVersion >= 0 || !catalog.Ready)
        {
            waitVersion = catalog.Version;
            catalog.Refresh();
        }
        mapStatus = $"等待重新核对接取目标 · {reason}";
        Note(mapStatus);
    }

    private void StopMap()
    {
        following = null;
        sweep = null;
        ClearOfferTrip();
        waitVersion = -1;
        mapRound = [];
        mapStatus = "";
    }

    private void MapBatchFinished(uint[] deferred)
    {
        if (sweep == null) return;
        sweep.EndRound(mapRound, deferred, Environment.TickCount64, journal);
        mapRound = [];
        ClearOfferTrip();
        mapStatus = $"地图任务 · 完成 {sweep.Completed} · 暂放 {sweep.Deferred} · 检查后续任务";
        waitVersion = catalog.Version;
        mapWait = Environment.TickCount64;
        catalog.Refresh();
    }

    private void StartRound(QuestEntry[] tasks)
    {
        if (tasks.Length == 0) return;
        if (following != null)
        {
            if (tasks.Length != 1 || tasks[0].Id != seeking?.Id) { Recover("后续任务与接取记录不符。"); return; }
            EndFollow($"继续后续任务「{tasks[0].Name}」。", tasks[0]);
            return;
        }
        ClearOfferTrip();
        ResetAcceptance();
        mapRound = tasks.Select(q => q.Id).ToArray();
        filter = "";
        StartMapBatch(tasks);
    }

    private void DeferOffer(string reason)
    {
        if (seeking == null) return;
        var receipt = registeredOffer || offerSession is { Submitted: true };
        var now = Environment.TickCount64;
        if (sweep == null)
        {
            // A standalone chain owns only this successor. Keep the journal
            // receipt or retry the issuer after retiring the stale menu.
            if (following == null) return;
            if (receipt)
            {
                offerSession?.Yield();
                idleAfterOffer = 0;
                mapStatus = "接取已提交，继续核对原任务日志。";
                mapTick = now + 1500;
                Note(mapStatus);
                return;
            }
            offerSession = null;
            offerRetry = null;
            ResetAcceptance();
            mapTick = now + AcceptedBatch.RetryDelay(++followRetries);
            mapStatus = $"保留「{seeking.Name}」，稍后重新核对发放人。";
            Note(mapStatus);
            return;
        }
        var delay = sweep.Defer(seeking.Id, now, receipt: receipt);
#if JOURNAL
        WayJournal.Note("接取转入复核", $"任务 {seeking.Id} 等待登记 {receipt} 重试间隔 {delay / 1000} 秒", true);
#endif
        if (following != null)
        {
            EndFollow($"暂放后续任务「{seeking.Name}」 · {reason}");
            return;
        }
        Note($"暂放「{seeking.Name}」 · {reason}");
        ResetInputs();
        ResetAcceptance();
        ClearOfferTrip();
        mapStatus = "核对下一个可接任务";
    }

    private void WithdrawOffer(CatalogQuest entry, string reason, bool rejected)
    {
        // Never convert an outstanding receipt into another attempt.
        if (registeredOffer || offerSession is { Submitted: true }) return;
        if (rejected) catalog.ReviewOffer(entry, reason);
        else catalog.Refresh();
        sweep?.Withdraw(entry.Id);
        ResetInputs();
        ResetAcceptance();
        var detail = $"「{entry.Name}」转为待核实 · {reason}";
#if JOURNAL
        WayJournal.Note("撤回接取候选", $"任务 {entry.Id} 现场否定 {rejected} {reason}", true);
#endif
        if (following != null)
        {
            EndFollow(detail);
            return;
        }
        ClearOfferTrip();
        firstEmptyScan = 0;
        mapWait = Environment.TickCount64;
        waitVersion = catalog.Version;
        mapStatus = detail;
        Note(detail);
    }

    private void FinishMap(string reason)
    {
        if (following != null) { EndFollow(reason); return; }
        if (sweep == null) return;
        var result = $"{Region(sweep.Area)}本轮结束 · 完成 {sweep.Completed} · 暂放 {sweep.Deferred}。{reason}";
#if JOURNAL
        WayJournal.Note("地图任务结束", $"完成 {sweep.Completed} 暂放 {sweep.Deferred}");
#endif
        StopMap();
        catalog.Refresh();
        hint = result;
        hintUntil = Environment.TickCount64 + 10000;
        Note(result);
    }

    private void UpdateMap(long now)
    {
        var plan = sweep;
        var expected = following?.Owner ?? plan?.Owner ?? 0UL;
        if (expected == 0) return;
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];
        if (identity.ContentId != 0 && identity.ContentId != expected)
        { Note("等待原角色返回，再继续地图任务。"); return; }
        if (!loading && (!client.IsLoggedIn || flags[ConditionFlag.LoggingOut] ||
            client.IsPvP || flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.Unconscious])) return;
        if (mapDirect is { } transfer)
        {
            FollowMapCrystal(transfer, loading, now);
            return;
        }
        if (loading || identity.ContentId != expected || catalogArea == 0 ||
            !WayNavigation.InputAvailable || objects.LocalPlayer is not { } player) return;
        if (nav.ManualMovement) { mapTick = now + 500; return; }
        if (now < mapTick) return;
        mapTick = now + (offerSession == null ? 200 : 75);
        zone = catalogArea;
        position = player.Position;
#if JOURNAL
        WayJournal.Frame(now, zone, position, MapPhase, offerSession?.Issuer);
#endif
        owner = player.EntityId;
        if (flags[ConditionFlag.InCombat])
        {
            if (nav.Running) { Recover("接取途中遇敌，脱战后复核。", UnsettledMapTravel); return; }
            mapStatus = "遭遇战斗，脱战后核对任务";
            return;
        }
        if (mapGate is { } walk)
        {
            if (seeking == null || reader.Completed(seeking.Id) || reader.ReadJournal().Any(q => q.Id == seeking.Id) ||
                Unsafe(false, true) != null || now - mapWait > 600000)
            { Recover("接取目标或地图条件变化，重新规划。"); return; }
            FollowGate(walk, now, true);
            return;
        }
        if (mapSpatial is { } path)
        {
            if (seeking == null || reader.Completed(seeking.Id) || reader.ReadJournal().Any(q => q.Id == seeking.Id) ||
                Unsafe(false, true) != null || now - mapWait > 600000)
            { Recover("接取目标或三维路线条件变化，重新规划。"); return; }
            FollowSpatial(path, now, true);
            return;
        }
        if (mapRoute)
        {
            FollowIssuer(now);
            return;
        }
        if (!ReadyAfterStop(now)) return;
        journal = reader.ReadJournal();
        if (offerSession != null)
        {
            FollowOffer(now);
            return;
        }
        // Hand-in can lead straight into a menu, an offer or an already
        // registered introduction. Never interact with the issuer twice.
        if (following is { } queued && catalog.Ready && waitVersion != catalog.Version &&
            dialog.RecoveryWindow && (dialog.InEvent || dialog.OfferListVisible || dialog.AcceptanceBlocker() == "JournalAccept") &&
            !player.IsCasting && !nav.Running &&
            !crystals.ConfirmPending && !ferry.Submitted && Unsafe(true) == null &&
            dialog.ReadInput() == QuestInteraction.InputState.Clear &&
            (seeking ?? NextFollow(queued)) is { } candidateOffer &&
            ResumeFollowOffer(candidateOffer, now)) return;
        if(following!=null && catalog.Ready && waitVersion!=catalog.Version && CloseTaskWindows(now)) return;
        if (InMovie || gui.GameUiHidden || dialog.InEvent || dialog.RecoveryWindow || player.IsCasting ||
            crystals.ConfirmPending || ferry.Occupied || ride.Transition ||
            Unsafe(false, travelling: true) != null || dialog.ReadInput() != QuestInteraction.InputState.Clear)
        {
            if (nav.Running) nav.StopForInteraction(now);
            mapStatus = "等待当前操作结束，再继续地图任务";
            return;
        }
        if (!catalog.Ready || waitVersion == catalog.Version)
        {
            if (now - mapWait > 30000) Recover("未能读取当前角色的任务记录。");
            return;
        }
        waitVersion = -1;
        if (seeking == null && following is { } chain)
        {
            var candidate = NextFollow(chain);
            if (candidate == null || candidate.PendingOffer && candidate.Territory == zone)
            {
                // Loading the catalogue or watching the ending must not spend
                // the grace period for delayed unlocks and new map markers.
                if (firstEmptyScan == 0) firstEmptyScan = now;
                if (now - firstEmptyScan < 2500)
                {
                    waitVersion = catalog.Version;
                    catalog.Refresh();
                    mapTick = now + 450;
                    return;
                }
                EndFollow(candidate == null ? "当前没有符合接取条件的后续任务。" :
                    $"后续任务「{candidate.Name}」仍待核实，未确认可接标记。");
                return;
            }
            if (!candidate.Accepted && !QuestInteraction.JournalHasRoom())
            {
                mapStatus = "等待任务日志有空位，随后继续接取后续任务。";
                mapTick = now + 1500;
                return;
            }
            seeking = candidate;
#if JOURNAL
            WayJournal.Note("选择后续任务", $"任务 {candidate.Id}");
#endif
            var title = catalog.SeriesName(candidate.Id);
            mapStatus = $"{(title.Length > 0 ? title : "同系列任务")} · 下一环「{candidate.Name}」";
            Note(mapStatus);
        }
        if (seeking == null)
        {
            if (plan == null) return;
            var eligible = catalog.ForAutomation(options.SkipWeaponQuests);
            if (zone == plan.Area) plan.Remember(eligible);
            var acquired = plan.Accepted(eligible, journal);
            if (acquired.Length > 0) { firstEmptyScan = 0; StartRound(acquired); return; }
            var nextQuest = plan.Next(eligible, journal, position, zone);
            if (nextQuest == null)
            {
                if (firstEmptyScan == 0) firstEmptyScan = now;
                if (now - firstEmptyScan < 2500 || plan.CanRetry)
                {
                    if (plan.CanRetry)
                    {
                        // The catalogue already notices journal and marker
                        // changes. Don't rebuild it every second during backoff.
                        var retry = plan.Revisit(eligible, journal, reader.Completed, now, zone);
                        mapStatus = retry ? "复核可继续的任务。" : "保留未完成项，稍后自动复核。";
                        mapTick = now + (retry ? 200 : 1500);
                        return;
                    }
                    mapStatus = "复核地图任务和接取条件。";
                    waitVersion = catalog.Version;
                    catalog.Refresh();
                    mapTick = now + 1000;
                    return;
                }
                var pending = eligible.Count(q => q.Territory == plan.Area && q.PendingOffer);
                FinishMap(pending == 0 ? "当前没有其他符合条件的任务。" :
                    $"另有 {pending} 项待核实，未确认可接。");
                return;
            }
            firstEmptyScan = 0;
            if (!QuestInteraction.JournalHasRoom())
            {
                mapStatus = "等待任务日志有空位，保留现有任务。";
                mapTick = now + 1500;
                return;
            }
            if (!plan.TryOffer(nextQuest.Id)) { mapTick = now + 1000; return; }
            seeking = nextQuest;
#if JOURNAL
            WayJournal.Note("选择地图任务", $"任务 {nextQuest.Id}");
#endif
            ResetAcceptance();
            mapStatus = $"寻找发放人 · {seeking.Name}";
            Note(mapStatus);
        }
        if (reader.Completed(seeking.Id))
        {
            if (following is { } prior)
            {
                if (!BeginFollow(prior.Owner, seeking.Id, now)) EndFollow("已确认后续任务完成。");
            }
            else
            {
                mapRound = [seeking.Id];
                ResetAcceptance();
                MapBatchFinished([]);
            }
            return;
        }
        if (journal.FirstOrDefault(q => q.Id == seeking.Id) is { } accepted)
        {
            nav.Stop();
            StartRound([accepted]);
            return;
        }
        ApproachIssuer(seeking, now);
    }

    private unsafe bool ResumeFollowOffer(CatalogQuest entry, long now)
    {
        var blocker = dialog.AcceptanceBlocker();
        if (entry.Territory != zone || reader.Completed(entry.Id) ||
            blocker is not (null or "JournalAccept")) return false;
        var native = QuestInteraction.OfferEvent();
        if (native != 0 && native != entry.Id) return false;
        var issuer = FindIssuer(entry);
        var fw = FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.Instance();
        if (fw == null || issuer.ObjectId == 0 || !(Vector3.DistanceSquared(position, issuer.Position) <= 64))
            return false;
        var target = issuer.ObjectId;
        var scene = fw->SceneGameObjectId.Id;
        var first = fw->EventState1.ObjectId.Id;
        var second = fw->EventState2.ObjectId.Id;
        bool Other(ulong id) => id is not (0 or 0xE0000000 or ulong.MaxValue) && id != target &&
            objects.SearchById(id)?.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj;
        if (Other(scene) || Other(first) || Other(second)) return false;
        var linked = scene == target || first == target || second == target;
        var open = OpenSession(entry, issuer, now);
        var registered = journal.FirstOrDefault(q => q.Id == entry.Id);
        if (registered != null)
        {
            // The offer may have closed before the first catalog snapshot.
            // Only this verified live event may join the acceptance watcher.
            if (!options.HandleOffer || native != entry.Id || !linked || !dialog.OpenDialogue ||
                blocker != null || reader.ReadProgress(registered) == 0) return false;
            ResetAcceptance();
            acceptance.Observe(identity.ContentId, zone,
                journal.Where(q => q.Id != entry.Id).Select(q => new AcceptanceWatch.Slot((ushort)q.Id, q.Sequence)).ToArray(), now);
            registeredOffer = true;
        }
        else
        {
            if (entry.Accepted || !entry.OfferCandidate || !QuestInteraction.JournalHasRoom()) return false;
            if (blocker == "JournalAccept")
            {
                if (!open.Matches(dialog.VisibleOffer(), native)) return false;
            }
            else if (!linked || !dialog.OpenDialogue && !dialog.OfferListVisible) return false;
            else if (dialog.ResumeTalk)
            {
                if (native != entry.Id || issuer.Name.Length == 0 || dialog.OfferSpeaker() != issuer.Name)
                    return false;
            }
            else if (!dialog.HasOfferChoice(entry.Name)) return false;
        }
        seeking = entry;
        offerSession = open;
        offerEvidence = new();
        // Read the live journal immediately. Map ownership suppresses generic
        // auto-start, and FollowOffer will never resubmit a registered quest.
        if (options.WatchOffers) ObserveAcceptance(now);
        mapStatus = $"接续已打开的后续任务 · {entry.Name}";
        Note(mapStatus);
        return true;
    }


    private OfferSession OpenSession(CatalogQuest entry, Objective issuer, long now) =>
        new(entry, issuer, now, catalog.Rows) { UseRowEvent = offerRetry?.UseRowEvent ??
            ((sweep?.Attempts(entry.Id) ?? followRetries) % 2 != 0) };

    private Objective FindIssuer(CatalogQuest entry, ulong exclude = 0)
    {
        var goal = new Objective(entry.Issuer, 0, entry.IssuerName, entry.Territory, entry.Position,
            entry.Issuer >= 2000000 ? GoalKind.Interact : GoalKind.Talk, 90, "任务发放地点");
        var local = entry.Territory == zone;
        if (local)
        {
            var nearest = float.PositiveInfinity;
            foreach (var actor in objects)
            {
                if (actor.BaseId != entry.Issuer || actor.Address == 0 || actor.GameObjectId == exclude ||
                    offerRetry is { } retry && actor.GameObjectId != retry.Instance ||
                    actor.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                    !actor.IsTargetable || actor.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj)) continue;
                if (exclude != 0 && actor.Name.TextValue.Trim() != entry.IssuerName) continue;
                var delta = Vector3.DistanceSquared(entry.Position, actor.Position);
                if (!float.IsFinite(delta) || delta > 100 || delta >= nearest) continue;
                nearest = delta;
                goal = goal with { ObjectId = actor.GameObjectId, Name = actor.Name.TextValue, Position = actor.Position,
                    Kind = actor.ObjectKind == ObjectKind.EventNpc ? GoalKind.Talk : GoalKind.Interact };
            }
        }
        return goal;
    }

    private void ApproachIssuer(CatalogQuest entry, long now)
    {
        var local = entry.Territory == zone;
        var goal = FindIssuer(entry);
        if (offerRetry is { } retry && PrepareOfferRetry(entry, goal, retry, now)) return;
        var distance = Vector3.Distance(position, goal.Position);
        var live = local && goal.ObjectId != 0;
        var reachable = live && dialog.CanReach(goal);
        if (local && !ride.Flying && (reachable || distance <= 3.5f && (ride.Mounted || !live)))
        {
            if (!nav.CanReleaseAtGoal(position, now)) { Recover("路线已取消或被接管。"); return; }
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now)) return;
            if (ride.Mounted || ride.Flying || ride.Pending)
            {
                if (ride.Dismount(now) == TravelState.Blocked) Recover(ride.Status);
                return;
            }
            if (arrival == 0) arrival = now;
            if (!live || !reachable)
            {
                if (now - arrival > 5000) DeferOffer("发放人暂未出现。");
                return;
            }
            if (now - arrival < 450) return;
            // A reachable NPC can also run a service. A cached estimate,
            // another quest at this NPC or the NPC's name cannot authorize a click.
            var refreshed = catalog.Rows.FirstOrDefault(q => q.Id == entry.Id);
            var confirmed = OfferEvidence.Eligible(entry, refreshed, zone) && QuestCatalog.AvailableHere(entry, zone);
            if (!confirmed || goal.DataId != entry.Issuer ||
                !string.Equals(entry.IssuerName, goal.Name.Trim(), StringComparison.Ordinal))
            {
                if (now - arrival < 2500) return;
                WithdrawOffer(entry, "未核实任务标记或发放人，未发起交互。", confirmed);
                return;
            }
            if (options.WatchOffers) ObserveAcceptance(now);
            // Install the session before native interaction. If an exception
            // happens after the click, inspect the journal before any retry.
            var opening = OpenSession(entry, goal, now);
            if (options.CloseTaskWindows) opening.ServiceWindows = dialog.CaptureOfferWindows();
            offerSession = opening;
            offerEvidence = new();
            bool requested;
            try { requested = dialog.RequestOffer(entry, goal); }
            catch { opening.Yield(); throw; }
            if (!requested)
            {
                offerSession = null;
                if (now - arrival > 5000) InvestigateOffer(opening, OfferObstacle.Unsent, now);
                return;
            }
            if (offerRetry is { } attempt)
            {
                attempt.Requested = true;
                Attempt(attempt.Cause, attempt.Tactic, AttemptResult.Sent, entry.Issuer);
            }
            mapStatus = $"正在接取 · {entry.Name}";
            Note(mapStatus);
            return;
        }
        arrival = 0;
        if (!local && !options.CrossZones) { DeferOffer("未允许跨区返回任务接取地。"); return; }
        if (!nav.Running && !nav.GroundLeg && !triedTransport)
        {
            var fly = local && ride.MayFly && WayRoute.FlightLeg(distance, goal.Position.Y - position.Y,
                options.Mount, options.Flight, options.PreferFlight);
            var city = local && !fly && !ride.Mounted && crystals.FasterNetwork(zone, position, goal.Position);
            var layer = local ? nav.Layer(zone, goal.Position, now) : WaterLayer.Unknown;
            var wet = local && WaterRouting.NeedsGraph(ride.InWater, layer);
            if (TryPathfinder(goal, now, distance, layer, offer: true)) return;
            if (local && !fly && !wet && !city && distance >= LongLeg &&
                nav.Inspect(now, out var complete, out var canWalk, out _) && !complete && canWalk &&
                TryTicket(goal, now, true)) return;
            if (!local || fly || city || ride.Flying || wet)
            {
                if (!nav.FreeForInteraction(now)) return;
                if ((city || !local) && nav.Inspect(now, out var fullRoute, out var basicRoute, out _) &&
                    !fullRoute && basicRoute && BeginCity(goal, now, offer: true)) return;
                if (local && nav.Inspect(now, out var travelReady, out _, out _) &&
                    TryLocalPath(goal, now, wet, fly, travelReady, true))
                {
                    mapWait = now;
                    return;
                }
                var grouped = !local && PartyTravel;
                var fares = CurrentFares;
                if (!local && nav.Inspect(now, out var realm, out var ground, out var providers) && !realm && ground)
                {
                    if (!TryFieldRoute(goal, now, true, WayRoute.NativeTransfer(providers)) &&
                        !TryPathfinderFallback(goal, now, true))
                        DeferOffer("未找到符合费用和组队设置的出入口或水晶路线。");
                    return;
                }
                var preferred = options.MountId;
                nav.MountId = preferred != 0 && RideController.Unlocked(preferred) ? preferred : 0;
                nav.Roulette = options.UseRoulette || preferred != nav.MountId;
                if (!local && !BeginRemote(goal, fares, grouped, now))
                {
                    if (StandaloneFollow)
                    {
                        mapTick = now + 750;
                        mapStatus = "接取路线不可达，等待位置或交通条件变化，同时定期重新检查。";
                    }
                    else DeferOffer("相同条件下暂无接取路线。");
                    return;
                }
                nav.AutoPayFares = fares.Tickets;
                triedTransport = true;
                issuingTransfer = fares.MayCharge(!local, grouped);
                var started = nav.Launch(goal, local, fares.Strategy,
                    options.Mount, options.Flight, fares.Teleport, now, cityNetwork: city, party: grouped,
                    allowFreeWarps: fares.AllowFreeWarps);
                remoteTransfer = started && issuingTransfer;
                issuingTransfer = false;
                if (started)
                {
                    mapRoute = true;
                    mapWait = now;
                    mapStatus = local ? $"前往发放人 · {entry.Name}" : $"返回{Region(entry.Territory)}接取任务";
                    return;
                }
            }
        }
        if (!local) { DeferOffer("没有可用的跨区行程或直达水晶，未发起额外传送。"); return; }
        if (ride.Flying || ride.InWater) { Recover("需要可用的三维路线才能前往接取地。"); return; }
        var move = MoveQuestGround(goal, now, offer: true, adjust: live && distance <= 4.5f);
        if (move != TravelState.Blocked) return;
        if (nav.Exhausted && TryPathfinderFallback(goal, now, true)) return;
        if (nav.Exhausted && TryTicket(goal, now, true, failedWalk: true)) return;
        if (nav.Exhausted) DeferOffer(nav.Status);
        else Recover(nav.Status);
    }

    private void SubmitMapCrystal(CrystalTrip trip, long now)
    {
        if (AvoidRebill) { Recover("重新规划免费接取路线。", uncertain: true); return; }
        issuingTransfer = true;
        SubmitCrystal(trip, now);
        issuingTransfer = false;
    }

    private void FollowMapCrystal(CrystalTrip trip, bool loading, long now)
    {
        var player = loading ? null : objects.LocalPlayer;
        var state = trip.Observe(identity.ContentId, catalogArea, loading || player == null, player?.Position ?? default, now);
        if (state == TravelState.Blocked) { Recover(trip.Detail, trip.Submitted); return; }
        if (loading || player == null || identity.ContentId == 0 || catalogArea == 0) return;
        if (seeking == null || seeking.Territory != trip.FinalArea || player.IsDead ||
            flags[ConditionFlag.InCombat] || nav.ManualMovement)
        { Recover("接取地或操作状态变化，已提交的传送仍可能生效。", trip.Submitted); return; }
        if (state == TravelState.Waiting || now < mapTick) return;
        mapTick = now + 200;
        if (crystals.ConfirmPending)
        { Recover("传送需要确认，未代选票券或重复请求。", uncertain: true); return; }
        zone = catalogArea;
        position = player.Position;
        owner = player.EntityId;
        if (!trip.Submitted)
        {
            if (dialog.ReadInput() != QuestInteraction.InputState.Clear) return;
            if (reader.Completed(seeking.Id) || reader.ReadJournal().Any(q => q.Id == seeking.Id) ||
                InMovie || gui.GameUiHidden || dialog.RecoveryWindow || dialog.InEvent || player.IsCasting ||
                Unsafe(false, travelling: true) != null)
            { Recover("下马期间接取状态变化，未发起传送。"); return; }
            SubmitMapCrystal(trip, now);
            return;
        }
        if (!trip.CanResume(zone, position)) return;
#if JOURNAL
        if (options.Diagnostics) WayJournal.Note("原生传送已核实换区", $"区域 {zone}");
#endif
        mapDirect = null;
        triedTransport = false;
        mapStatus = trip.Intermediate ? "已抵达中转地图，核实免费出口。" : $"已抵达接取地，重新核实发放人 · {seeking.Name}";
    }

    private void FollowIssuer(long now)
    {
        if (seeking == null) { Recover("接取目标已变化。", UnsettledMapTravel); return; }
        var state = nav.CheckRoute(now, out var reason);
        if (state == TravelState.Moving)
        {
            if (now - mapWait > 600000) Recover("接取地行程超时。", UnsettledMapTravel);
            return;
        }
        if (state == TravelState.Blocked && (!nav.FailedRoute || seeking.Territory != zone))
        {
            var missing = nav.NoRoute;
            if (missing) recovery.NoRoute(now);
            Recover(reason, UnsettledMapTravel, interruptedRoute: missing);
            return;
        }
        nav.Stop();
        if (state == TravelState.Blocked)
        {
            nav.AvoidRealmForWalk();
            if (ride.Flying && seeking.Territory == zone)
            {
                var goal = FindIssuer(seeking);
                mapSpatial = new(identity.ContentId, zone, goal, now, false, failedRealm: true)
                { Riding = true, Landing = WayRoute.NearLanding(position, goal.Position) };
                mapWait = now;
            }
        }
        mapRoute = false;
        if (seeking.Territory != zone) { Recover("未能返回接取地，不重复传送。", uncertain: remoteTransfer); return; }
        mapStatus = $"核实发放人 · {seeking.Name}";
    }

    private void FollowOffer(long now)
    {
        if (offerSession is not { } step) return;
        var entry = step.Quest;
        var item = journal.FirstOrDefault(q => q.Id == entry.Id);
        registeredOffer |= item != null || reader.Completed(entry.Id);
        var native = QuestInteraction.OfferEvent();
        if (!registeredOffer && !step.Submitted && !step.Yielded && !step.Selected && native == 0 &&
            step.ServiceWindows is { } windows && options.CloseTaskWindows && !InMovie && !gui.GameUiHidden &&
            !dialog.Accepting && dialog.VisibleOffer().Length == 0)
        {
            var waiting = dialog.RetireOfferWindow(windows, step, now, out var info);
            if (info != null)
            {
                mapStatus = info;
                Note(info);
#if JOURNAL
                WayJournal.Note("接取服务窗口", $"任务 {entry.Id} {info}", true);
#endif
            }
            if (waiting) return;
            if (windows.Detected)
            {
                WithdrawOffer(entry, windows.Closed ? $"仅打开服务窗口 {windows.Name}，已退出。" :
                    $"服务窗口 {windows.Name} 尚未确认退出，等待游戏解除占用。", true);
                return;
            }
        }
        if (!step.Yielded && (dialog.VisibleOffer() is { Length: > 0 } title && !step.Matches(title, native) ||
            native != 0 && native != entry.Id || acceptance.Active && acceptance.Quest != entry.Id))
        {
            step.Wait(native != 0 && native != entry.Id ? "事件与目标不符" : "接取标题或任务已变化",
                dialog.AcceptanceBlocker() ?? (dialog.OfferListVisible ? "任务列表" : "事件"));
            step.Yield();
            EndAcceptance();
        }
        if (!step.Yielded && options.WatchOffers) ObserveAcceptance(now);
        if (acceptance.Active && acceptance.Quest != entry.Id)
        {
            step.Wait("登记了其他任务", "任务日志");
            step.Yield();
            EndAcceptance();
        }
        if (registeredOffer)
        {
            if (offerRetry is { } success)
            {
                // Late registration can predate a repair, or come from a player click.
                if (success.Requested && step.Submitted && (!success.RowChange || step.Selected))
                    Attempt(success.Cause, success.Tactic, AttemptResult.Confirmed, entry.Issuer);
                offerRetry = null;
            }
            // Some NPCs return to their quest list after registration.
            // Finish the already accepted item instead of opening a sibling.
            if (dialog.OfferListVisible && !InMovie && !gui.GameUiHidden && !dialog.Accepting)
            {
                if (dialog.BackOfferList()) mapTick = now + 1000;
                else if (dialog.ExitWait is { } wait) mapStatus = wait;
                idleAfterOffer = 0;
                return;
            }
            if (dialog.InEvent || InMovie || gui.GameUiHidden || dialog.RecoveryWindow ||
                Unsafe(false) != null || dialog.ReadInput() != QuestInteraction.InputState.Clear)
            { idleAfterOffer = 0; return; }
            if (item == null)
            {
                if (idleAfterOffer == 0) idleAfterOffer = now;
                if (now - idleAfterOffer > 4000)
                {
                    if (reader.Completed(entry.Id))
                    {
                        if (following is { } chain)
                        {
                            if (!BeginFollow(chain.Owner, entry.Id, now)) EndFollow("后续任务已完成。");
                            return;
                        }
                        mapRound = [entry.Id];
                        ResetAcceptance();
                        MapBatchFinished([]);
                    }
                    else DeferOffer("日志未能确认接取，未重发。");
                }
                return;
            }
            if (idleAfterOffer == 0) idleAfterOffer = now;
            if (now - idleAfterOffer >= 450) StartRound([item]);
            return;
        }
        if (!step.Yielded && !dialog.Accepting && !step.Submitted && !InMovie && !gui.GameUiHidden)
        {
            var playback = QuestInteraction.Playback(true, options.AdvanceOnAccept, options.SkipOnAccept,
                options.Advance, options.SkipDialogue, options.SkipCutscenes);
            OfferAction result;
            try { result = dialog.OfferStep(step, now, playback.Advance, playback.Rapid); }
            catch { step.Yield(); throw; }
            if (result == OfferAction.Conflict)
            {
                step.Yield();
                EndAcceptance();
                mapStatus = "接取对象或菜单已变化，等待当前操作结束并核对日志。";
                idleAfterOffer = 0;
            }
            if (result == OfferAction.Accepted) Note($"已提交「{entry.Name}」的接取请求，等待日志确认。");
#if JOURNAL
            if (result == OfferAction.Accepted) WayJournal.Note("接取已请求", $"任务 {entry.Id}");
#endif
        }
        if (dialog.Accepting && !step.Yielded) step.Wait("处理接取剧情", "接取剧情");
        MonitorOffer(step, now);
    }

    private void MonitorOffer(OfferSession step, long now)
    {
        offerEvidence.Observe(step);
        if (step.Submitted && step.Yielded && sweep == null)
        {
            mapTick = now + 1000;
            return;
        }
        var held = InMovie || gui.GameUiHidden || dialog.ReadInput() != QuestInteraction.InputState.Clear ||
            dialog.Accepting && (dialog.ReadingPage || now - dialog.LastProgress < 1500) ||
            !step.Yielded && step.Reading;
        var stalled = step.Stalled(now, held);
        if (step.ReportChanged())
        {
            mapStatus = $"{step.Quest.Name} · {step.Reason}";
            var trace = $"任务 {step.Quest.Id} 窗口 {step.Window} {step.Reason} 已选 {step.Selected} 已提交 {step.Submitted} 事件 {dialog.InEvent} {step.Menu}";
#if JOURNAL
            WayJournal.Note("接取检查", trace, step.Yielded);
#endif
            if (options.Diagnostics) log.Information("[WAYFINDER] {Trace}", trace);
        }
        if (!stalled) return;
        var issue = offerEvidence.Diagnose(step, dialog.InEvent || dialog.RecoveryWindow, dialog.OfferListVisible);
        // Leave a slow event attached to its original issuer for late Talk / JournalAccept.
        if (issue == OfferObstacle.Busy && step.WaitingMs < 24000) return;
        // Check again after any UI callback. A late registration takes priority
        // over retiring the list, switching tasks, or opening another offer.
        if (reader.ReadJournal().Any(q => q.Id == step.Quest.Id) || reader.Completed(step.Quest.Id))
        {
            registeredOffer = true;
            return;
        }
        InvestigateOffer(step, issue, now);
    }
}
