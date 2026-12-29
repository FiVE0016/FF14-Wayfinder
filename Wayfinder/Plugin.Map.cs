using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;

namespace Wayfinder;

public sealed partial class Plugin
{
    private MapSweep? sweep;
    private bool MapActive => sweep != null;
    private uint[] mapRound = [];
    private CatalogQuest? seeking;
    private OfferSession? offerSession;
    private bool mapRoute, triedTransport, registeredOffer;
    private long mapTick, mapWait, arrival, idleAfterOffer;
    private int waitVersion = -1;
    private string mapStatus = "";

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
        idleAfterOffer = arrival = 0;
    }

    private void StopMap()
    {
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
        ClearOfferTrip();
        ResetAcceptance();
        mapRound = tasks.Select(q => q.Id).ToArray();
        filter = "";
        StartMapBatch(tasks);
    }

    private void DeferOffer(string reason)
    {
        if (seeking == null || sweep == null) return;
        sweep.Defer(seeking.Id);
        Note($"暂放「{seeking.Name}」 · {reason}");
        ResetInputs();
        ResetAcceptance();
        ClearOfferTrip();
        mapStatus = "核对下一个可接任务";
    }

    private void FinishMap(string reason)
    {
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
        if (sweep is not { } plan) return;
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];
        if (flags[ConditionFlag.LoggingOut] || !loading && !client.IsLoggedIn ||
            identity.ContentId != 0 && !plan.SameOwner(identity.ContentId) || client.IsPvP ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.Unconscious])
        { Stop("角色或活动已改变，停止地图任务。"); return; }
        if (loading || !plan.SameOwner(identity.ContentId) || catalogArea == 0 ||
            !WayNavigation.InputAvailable || objects.LocalPlayer is not { } player) return;
        if (WayNavigation.ManualMovement() || dialog.ReadInput() == QuestInteraction.InputState.Takeover)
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
        if (seeking == null)
        {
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

    private void ApproachIssuer(CatalogQuest entry, long now)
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
                var preferred = options.MountId;
                nav.MountId = preferred != 0 && RideController.Unlocked(preferred) ? preferred : 0;
                nav.Roulette = options.UseRoulette || preferred != nav.MountId;
                nav.AutoPayFares = options.AutoPayFares;
                triedTransport = true;
                if (nav.Launch(goal, local, options.Strategy, options.Mount, options.Flight, options.Teleport,
                    now, cityNetwork: city))
                {
                    mapRoute = true;
                    mapWait = now;
                    mapStatus = local ? $"前往发放人 · {entry.Name}" : $"返回{Region(entry.Territory)}接取任务";
                    return;
                }
            }
        }
        if (!local) { FinishMap("返回接取地需要兼容的 MTR，未发起额外传送。"); return; }
        if (ride.Flying || ride.InWater) { Stop("需要可用的三维路线才能前往接取地。"); return; }
        var move = nav.Move(position, goal, now, adjust: live && distance <= 4.5f);
        if (move != TravelState.Blocked) return;
        if (nav.Exhausted) DeferOffer(nav.Status);
        else Stop(nav.Status);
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
        mapRoute = false;
        if (seeking.Territory != zone) { FinishMap("未能返回接取地，不重复传送。"); return; }
        mapStatus = $"核实发放人 · {seeking.Name}";
    }

    private void FollowOffer(long now)
    {
        if (offerSession is not { } step) return;
        var entry = step.Quest;
        var item = journal.FirstOrDefault(q => q.Id == entry.Id);
        registeredOffer |= item != null;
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
