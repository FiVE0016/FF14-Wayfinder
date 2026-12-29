using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;

namespace Wayfinder;

public sealed partial class Plugin
{
    private MapSweep? sweep;
    private sealed record FollowUp(ulong Owner, uint Source);
    private FollowUp? following;
    private int checkedCompletion;
    private bool MapActive => sweep != null || following != null;
    private uint[] mapRound = [];
    private CatalogQuest? seeking;
    private OfferSession? offerSession;
    private bool mapRoute, triedTransport, registeredOffer;
    private CrystalTrip? mapDirect;
    private long mapTick, mapWait, arrival, idleAfterOffer;
    private int waitVersion = -1;
    private string mapStatus = "";

    // A follow-up borrows the offer/issuer machinery, never the map-wide
    // scan. Keep any existing queue and its original issuing territory intact.
    private bool BeginFollow(ulong actor, uint source, long now)
    {
        if (!options.ContinueChain || actor == 0 || source is <= 0x10000 or > 0x1ffff ||
            identity.ContentId != actor || !reader.Completed(source)) return false;
        following = new(actor, source);
        ResetAcceptance();
        ClearOfferTrip();
        mapTick = now + 350;
        mapWait = now;
        waitVersion = catalog.Version;
        catalog.Refresh();
        mapStatus = "已完成任务，正在查找可接取的后续任务";
        Note(mapStatus);
        return true;
    }

    private void EndFollow(string reason, QuestEntry? accepted = null)
    {
        if (following is not { } chain) return;
        var now = Environment.TickCount64;
        if (chain.Owner != identity.ContentId || batch != null && chain.Owner != batch.Owner)
        { Stop("角色已改变，停止接取后续任务。"); return; }
        following = null;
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
        if (batch != null) skip.UnionWith(batch.Deferred);
        if (sweep != null) skip.UnionWith(sweep.Handled);
        return catalog.Successor(chain.Source, journal, position, zone, skip);
    }

    private void StartMap()
    {
        if (disposed || Executing || !catalog.Ready || catalogArea == 0 || catalogOwner == 0 ||
            identity.ContentId != catalogOwner || client.TerritoryType != catalogArea) return;
        sweep = new(catalogOwner, catalogArea);
        filter = "";
        mapRound = [];
        mapTick = 0;
        mapStatus = $"正在核对{Region(catalogArea)}的任务";
        Note(mapStatus);
        MapBatchFinished([]);
    }

    private void ClearOfferTrip()
    {
        seeking = null;
        offerSession = null;
        mapRoute = triedTransport = registeredOffer = false;
        mapDirect = null;
        idleAfterOffer = arrival = 0;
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
        sweep.EndRound(mapRound, deferred);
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
            if (tasks.Length != 1 || tasks[0].Id != seeking?.Id) { Stop("后续任务与接取记录不符。"); return; }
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
        if (following != null)
        {
            var title = seeking.Name;
            ResetInputs();
            sweep?.Defer(seeking.Id);
            EndFollow($"暂放后续任务「{title}」 · {reason}");
            return;
        }
        if (sweep == null) return;
        sweep.Defer(seeking.Id);
        Note($"暂放「{seeking.Name}」 · {reason}");
        ResetInputs();
        ResetAcceptance();
        ClearOfferTrip();
        mapStatus = "核对下一个可接任务";
    }

    private void FinishMap(string reason)
    {
        if (following != null) { EndFollow(reason); return; }
        if (sweep == null) return;
        var result = $"{Region(sweep.Area)}本轮结束 · 完成 {sweep.Completed} · 暂放 {sweep.Deferred}。{reason}";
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
        if (flags[ConditionFlag.LoggingOut] || !loading && !client.IsLoggedIn ||
            identity.ContentId != 0 && identity.ContentId != expected || client.IsPvP ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.Unconscious])
        { Stop("角色或活动已改变，停止地图任务。"); return; }
        if (mapDirect is { } transfer)
        {
            FollowMapCrystal(transfer, loading, now);
            return;
        }
        if (loading || identity.ContentId != expected || catalogArea == 0 ||
            !WayNavigation.InputAvailable || objects.LocalPlayer is not { } player) return;
        if (dialog.ManualMovement() || dialog.ReadInput() == QuestInteraction.InputState.Takeover)
        { Stop("手动操作优先，停止地图任务。"); return; }
        if (now < mapTick) return;
        mapTick = now + (offerSession == null ? 200 : 75);
        zone = catalogArea;
        position = player.Position;
        owner = player.EntityId;
        if (flags[ConditionFlag.InCombat])
        {
            if (nav.Running) { nav.Stop(); mapRoute = false; }
            mapStatus = "遭遇战斗，脱战后核对任务";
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
        // The same NPC may open the next JournalAccept during hand-in.
        // Bind only the actual sequel, without a second interaction request.
        if (following is { } queued && catalog.Ready && waitVersion != catalog.Version &&
            !InMovie && !gui.GameUiHidden && !player.IsCasting && !nav.Running &&
            dialog.VisibleOffer() is { Length: > 0 } title &&
            (seeking ?? NextFollow(queued)) is { Accepted: false } candidateOffer &&
            candidateOffer.Territory == zone && QuestInteraction.JournalHasRoom() &&
            QuestInteraction.SameTitle(title, candidateOffer.Name))
        {
            var issuer = FindIssuer(candidateOffer);
            var open = new OfferSession(candidateOffer, issuer, now);
            if (issuer.ObjectId != 0 && Vector3.DistanceSquared(position, issuer.Position) <= 64 &&
                open.Matches(title, QuestInteraction.OfferEvent()))
            {
                seeking = candidateOffer;
                offerSession = open;
                mapStatus = $"接续已打开的后续任务 · {candidateOffer.Name}";
                Note(mapStatus);
                return;
            }
        }
        if (InMovie || gui.GameUiHidden || dialog.InEvent || dialog.OpenDialogue || player.IsCasting ||
            dialog.AcceptanceBlocker() != null || crystals.ConfirmPending || ferry.Occupied || ride.Transition ||
            Unsafe(false, travelling: true) != null || dialog.ReadInput() != QuestInteraction.InputState.Clear)
        {
            mapStatus = "等待当前操作结束，再继续地图任务";
            return;
        }
        if (!catalog.Ready || waitVersion == catalog.Version)
        {
            if (now - mapWait > 30000 && waitVersion >= 0) Stop("未能读取当前角色的任务记录，地图任务已停止。");
            return;
        }
        waitVersion = -1;
        if (seeking == null && following is { } chain)
        {
            var candidate = NextFollow(chain);
            if (candidate == null)
            {
                // Some unlocks reach the client just after the completion bit.
                if (now - mapWait < 1800)
                {
                    waitVersion = catalog.Version;
                    catalog.Refresh();
                    mapTick = now + 450;
                    return;
                }
                EndFollow("当前没有符合接取条件的后续任务。");
                return;
            }
            if (!candidate.Accepted && !QuestInteraction.JournalHasRoom())
            { EndFollow("任务日志已满，暂不接取后续任务。"); return; }
            seeking = candidate;
            mapStatus = $"接续任务 · {candidate.Name}";
            Note(mapStatus);
        }
        if (seeking == null)
        {
            if (plan == null) { Stop("任务列表已结束。"); return; }
            var acquired = plan.Accepted(catalog.Rows, journal);
            if (acquired.Length > 0) { StartRound(acquired); return; }
            if (!QuestInteraction.JournalHasRoom()) { FinishMap("任务日志已满，保留现有任务。"); return; }
            var nextQuest = plan.Next(catalog.Rows, journal, position, zone);
            if (nextQuest == null) { FinishMap("暂时没有其他符合条件的任务。"); return; }
            if (!plan.TryOffer(nextQuest.Id)) { FinishMap("已检查本轮候选任务。"); return; }
            seeking = nextQuest;
            ResetAcceptance();
            mapStatus = $"寻找发放人 · {seeking.Name}";
            Note(mapStatus);
        }
        if (reader.Completed(seeking.Id)) { DeferOffer("任务已完成，不重复接取。"); return; }
        if (journal.FirstOrDefault(q => q.Id == seeking.Id) is { } accepted)
        {
            nav.Stop();
            StartRound([accepted]);
            return;
        }
        ApproachIssuer(seeking, now);
    }

    private Objective FindIssuer(CatalogQuest entry)
    {
        var goal = new Objective(entry.Issuer, 0, entry.IssuerName, entry.Territory, entry.Position,
            entry.Issuer >= 2000000 ? GoalKind.Interact : GoalKind.Talk, 90, "任务发放地点");
        var local = entry.Territory == zone;
        if (local)
        {
            var nearest = float.PositiveInfinity;
            foreach (var actor in objects)
            {
                if (actor.BaseId != entry.Issuer || actor.Address == 0 || actor.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                    !actor.IsTargetable || actor.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj)) continue;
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
        var distance = Vector3.Distance(position, goal.Position);
        var live = local && goal.ObjectId != 0;
        var reachable = live && dialog.CanReach(goal);
        if (local && (reachable || distance <= 3.5f && (ride.Mounted || !live)))
        {
            if (!nav.CanReleaseAtGoal(position, now)) { Stop("路线已取消或被接管。"); return; }
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now)) return;
            if (ride.Mounted || ride.Flying || ride.Pending)
            {
                if (ride.Dismount(now) == TravelState.Blocked) Stop(ride.Status);
                return;
            }
            if (arrival == 0) arrival = now;
            if (!live || !reachable)
            {
                if (now - arrival > 5000) DeferOffer("发放人暂未出现。");
                return;
            }
            if (now - arrival < 450) return;
            // Overlay markers may be grouped or briefly absent. Permit
            // opening a verified issuer's menu, but a real quest title is
            // still required to select a row and press the accept button.
            if (!QuestCatalog.AvailableHere(entry, zone))
            {
                if (now - arrival < 1500) return;
                var refreshed = catalog.Rows.FirstOrDefault(q => q.Id == entry.Id);
                if (refreshed is not { CanOffer: true } || refreshed.Territory != zone ||
                    refreshed.Issuer != goal.DataId || refreshed.IssuerName.Length == 0 ||
                    !string.Equals(refreshed.IssuerName, goal.Name.Trim(), StringComparison.Ordinal))
                { DeferOffer("任务标记或发放人不符合当前接取条件。"); return; }
            }
            if (options.WatchOffers) ObserveAcceptance(now);
            if (!dialog.RequestOffer(entry, goal))
            {
                if (now - arrival > 5000) DeferOffer("暂时无法与发放人交互。");
                return;
            }
            offerSession = new(entry, goal, now);
            mapStatus = $"正在接取 · {entry.Name}";
            Note(mapStatus);
            return;
        }
        arrival = 0;
        if (!local && !options.CrossZones) { FinishMap("未允许跨区返回任务接取地。"); return; }
        if (!nav.Running && !nav.GroundLeg && !triedTransport)
        {
            var fly = local && ride.MayFly && WayRoute.FlightLeg(distance, goal.Position.Y - position.Y,
                options.Mount, options.Flight, options.PreferFlight);
            var city = local && !fly && !ride.Mounted && crystals.FasterNetwork(zone, position, goal.Position);
            if (!local || fly || city || ride.Flying || ride.InWater)
            {
                if (!nav.FreeForInteraction(now)) return;
                var grouped = !local && PartyTravel;
                if (!local && !grouped && nav.Inspect(now, out var realm, out var ground, out var providers) &&
                    providers.Realm.State == LocalToolkit.NavigationState.Missing &&
                    WayRoute.DirectOnGround(realm, true, ground, options.Teleport, ride.InWater, ride.Flying,
                        ride.Mounted, ride.Stable))
                {
                    if (data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(entry.Territory)
                        is not { IsPvpZone: false, ContentFinderCondition.RowId: 0 } ||
                        DirectRoute.Select(crystals.Read(), goal, options.Strategy) is not { } quote)
                    { FinishMap("没有符合费用策略的直达水晶，未返回接取地。"); return; }
                    triedTransport = true;
                    mapDirect = new(identity.ContentId, goal, quote, options.Strategy, ride.CurrentMount, now);
                    mapStatus = $"直达{Region(entry.Territory)}接取任务";
                    SubmitCrystal(mapDirect, now);
                    return;
                }
                var preferred = options.MountId;
                nav.MountId = preferred != 0 && RideController.Unlocked(preferred) ? preferred : 0;
                nav.Roulette = options.UseRoulette || preferred != nav.MountId;
                nav.AutoPayFares = options.AutoPayFares;
                triedTransport = true;
                if (nav.Launch(goal, local, options.Strategy, options.Mount, options.Flight, options.Teleport,
                    now, cityNetwork: city, party: grouped))
                {
                    mapRoute = true;
                    mapWait = now;
                    mapStatus = local ? $"前往发放人 · {entry.Name}" : $"返回{Region(entry.Territory)}接取任务";
                    return;
                }
            }
        }
        if (!local) { FinishMap("没有可用的跨区行程或直达水晶，未发起额外传送。"); return; }
        if (ride.Flying || ride.InWater) { Stop("需要可用的三维路线才能前往接取地。"); return; }
        var move = nav.Move(position, goal, now, adjust: live && distance <= 4.5f);
        if (move != TravelState.Blocked) return;
        if (nav.Exhausted) DeferOffer(nav.Status);
        else Stop(nav.Status);
    }

    private void FollowMapCrystal(CrystalTrip trip, bool loading, long now)
    {
        var player = loading ? null : objects.LocalPlayer;
        var state = trip.Observe(identity.ContentId, catalogArea, loading || player == null, player?.Position ?? default, now);
        if (state == TravelState.Blocked) { Stop(trip.Detail); return; }
        if (loading || player == null || identity.ContentId == 0 || catalogArea == 0) return;
        if (seeking == null || seeking.Territory != trip.Target.Territory || player.IsDead ||
            flags[ConditionFlag.InCombat] || !WayNavigation.InputAvailable || dialog.ManualMovement() ||
            dialog.ReadInput() == QuestInteraction.InputState.Takeover)
        { Stop("接取地或操作状态变化，停止地图任务，已提交的传送仍可能生效。"); return; }
        if (state == TravelState.Waiting || now < mapTick) return;
        mapTick = now + 200;
        if (crystals.ConfirmPending)
        { Stop("传送需要确认，未代选票券或重复请求。"); return; }
        zone = catalogArea;
        position = player.Position;
        owner = player.EntityId;
        if (!trip.Submitted)
        {
            if (reader.Completed(seeking.Id) || reader.ReadJournal().Any(q => q.Id == seeking.Id) ||
                InMovie || gui.GameUiHidden || dialog.OpenDialogue || dialog.InEvent || player.IsCasting ||
                Unsafe(false, travelling: true) != null || dialog.ReadInput() != QuestInteraction.InputState.Clear)
            { Stop("下马期间接取状态变化，未发起传送。"); return; }
            SubmitCrystal(trip, now);
            return;
        }
        if (!trip.CanResume(zone, position)) return;
        mapDirect = null;
        mapStatus = $"已抵达接取地，重新核实发放人 · {seeking.Name}";
    }

    private void FollowIssuer(long now)
    {
        if (seeking == null) { Stop("接取目标已变化。"); return; }
        var state = nav.CheckRoute(now, out var reason);
        if (state == TravelState.Moving)
        {
            if (now - mapWait > 600000) Stop("接取地行程超时。");
            return;
        }
        if (state == TravelState.Blocked && !nav.FailedRoute) { Stop(reason); return; }
        nav.Stop();
        if (state == TravelState.Blocked) nav.AvoidRealmForWalk();
        mapRoute = false;
        if (seeking.Territory != zone) { FinishMap("未能返回接取地，不重复传送。"); return; }
        mapStatus = $"核实发放人 · {seeking.Name}";
    }

    private void FollowOffer(long now)
    {
        if (offerSession is not { } step) return;
        var entry = step.Quest;
        var item = journal.FirstOrDefault(q => q.Id == entry.Id);
        registeredOffer |= item != null || (step.Submitted || step.Selected) && reader.Completed(entry.Id);
        if (dialog.VisibleOffer() is { Length: > 0 } title && !step.Matches(title, QuestInteraction.OfferEvent()))
        { Stop("当前接取窗口与地图目标不符，停止地图任务。"); return; }
        if (options.WatchOffers) ObserveAcceptance(now);
        if (acceptance.Active && acceptance.Quest != entry.Id)
        { Stop("接取事件已切换，地图任务已停止。"); return; }
        if (registeredOffer)
        {
            if (dialog.InEvent || InMovie || gui.GameUiHidden || dialog.OpenDialogue ||
                dialog.AcceptanceBlocker() != null || Unsafe(false) != null)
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
        if (!dialog.Accepting && !step.Submitted && !InMovie && !gui.GameUiHidden)
        {
            var playback = QuestInteraction.Playback(true, options.AdvanceOnAccept, options.SkipOnAccept,
                options.Advance, options.SkipDialogue, options.SkipCutscenes);
            var result = dialog.OfferStep(step, now, playback.Advance, playback.Rapid);
            if (result == OfferAction.Conflict) { Stop("接取对象或菜单发生变化，已停止。"); return; }
            if (result == OfferAction.Accepted) Note($"已提交「{entry.Name}」的接取请求，等待日志确认。");
        }
        if (dialog.InEvent || InMovie || dialog.OpenDialogue || dialog.AcceptanceBlocker() != null)
        {
            if (!dialog.Accepting && !InMovie && now - step.LastAction > 20000)
                mapStatus = $"等待接取窗口 · {entry.Name} · {dialog.Status}";
            idleAfterOffer = 0;
            return;
        }
        if (idleAfterOffer == 0) idleAfterOffer = now;
        if (now - idleAfterOffer > 12000) DeferOffer("未收到任务接取回执，未重复提交。");
    }
}
