using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;

namespace Wayfinder;

public sealed partial class Plugin
{
    private MapSweep? sweep;
    private sealed record FollowUp(ulong Owner, uint Source);
    private FollowUp? following;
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

    // A follow-up borrows the offer/issuer machinery, never the map-wide
    // scan. Keep any existing queue and its original issuing territory intact.
    private bool BeginFollow(ulong actor, uint source, long now)
    {
        if (!options.ContinueChain || actor == 0 || source is <= 0x10000 or > 0x1ffff ||
            identity.ContentId != actor || SkipWeapon(source) || !reader.Completed(source)) return false;
        handIns.Ignore(actor, source);
        following = new(actor, source);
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
        cityTrip = null;
        ticketTrip = null;
        seeking = null;
        offerSession = null;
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
        if (registeredOffer || offerSession is { Submitted: true })
        {
            offerSession?.Yield();
            idleAfterOffer = 0;
            mapTick = Environment.TickCount64 + 1000;
            mapStatus = "已提交接取，等待原任务日志确认，不重复提交。";
            Note(mapStatus);
            return;
        }
        // A single chain has no other item to switch to. Keep its exact ID
        // while the issuer reloads or the player makes the trip manually.
        if (following != null)
        {
            if (offerSession is { Yielded: true } && (dialog.InEvent || dialog.RecoveryWindow))
            {
                offerSession.Yield();
                idleAfterOffer = 0;
                mapTick = Environment.TickCount64 + 1000;
                mapStatus = "等待接取结果或手动接取，确认后自动继续。";
                Note(mapStatus);
                return;
            }
            offerSession = null;
            Recover(reason);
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
        WayJournal.Frame(now, zone, position, run.State, null);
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
            dialog.RecoveryWindow && (dialog.InEvent || dialog.AcceptanceBlocker() == "JournalAccept") &&
            !player.IsCasting && !nav.Running &&
            !crystals.ConfirmPending && !ferry.Occupied && Unsafe(true) == null &&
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
            if (candidate == null)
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
                EndFollow("当前没有符合接取条件的后续任务。");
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
            var acquired = plan.Accepted(eligible, journal);
            if (acquired.Length > 0) { firstEmptyScan = 0; StartRound(acquired); return; }
            var nextQuest = plan.Next(eligible, journal, position, zone);
            if (nextQuest == null)
            {
                if (firstEmptyScan == 0) firstEmptyScan = now;
                if (now - firstEmptyScan < 2500 || plan.Deferred > 0)
                {
                    if (plan.Deferred > 0 && now - firstEmptyScan >= 15000)
                    {
                        plan.Revisit(eligible, journal, reader.Completed);
                        firstEmptyScan = now;
                        var resumed = plan.Accepted(eligible, journal);
                        if (resumed.Length > 0) { StartRound(resumed); return; }
                    }
                    mapStatus = plan.Deferred > 0 ? "保留未完成项，稍后自动复核。" : "复核地图任务和接取条件。";
                    waitVersion = catalog.Version;
                    catalog.Refresh();
                    mapTick = now + 1000;
                    return;
                }
                FinishMap("已核实当前没有其他符合条件的任务。");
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
        var open = new OfferSession(entry, issuer, now);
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
            if (entry.Accepted || !entry.CanOffer || !QuestInteraction.JournalHasRoom()) return false;
            if (blocker == "JournalAccept")
            {
                if (!open.Matches(dialog.VisibleOffer(), native)) return false;
            }
            else if (!linked || !dialog.OpenDialogue) return false;
            else if (dialog.ResumeTalk)
            {
                if (native != entry.Id || issuer.Name.Length == 0 || dialog.OfferSpeaker() != issuer.Name)
                    return false;
            }
            else if (!FollowMenu(entry.Name)) return false;
        }
        seeking = entry;
        offerSession = open;
        // Read the live journal immediately. Map ownership suppresses generic
        // auto-start, and FollowOffer will never resubmit a registered quest.
        if (options.WatchOffers) ObserveAcceptance(now);
        mapStatus = $"接续已打开的后续任务 · {entry.Name}";
        Note(mapStatus);
        return true;
    }

    // Read-only admission. OfferStep independently rechecks the exact enabled
    // row and waits for the same menu to settle before sending one callback.
    private unsafe bool FollowMenu(string title)
    {
        nint Visible(string name)
        {
            var addon = gui.GetAddonByName(name);
            return !addon.IsNull && addon.IsVisible && addon.Name == name ? addon.Address : 0;
        }
        var icon = (FFXIVClientStructs.FFXIV.Client.UI.AddonSelectIconString*)Visible("SelectIconString");
        var text = (FFXIVClientStructs.FFXIV.Client.UI.AddonSelectString*)Visible("SelectString");
        if ((icon == null) == (text == null) || Visible("CutSceneSelectString") != 0) return false;
        var menu = (FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase*)(icon != null ? (nint)icon : (nint)text);
        if (!menu->IsReady || menu->UiFlagsHideCount != 0 || menu->Alpha == 0 ||
            menu->RootNode == null || !menu->RootNode->IsVisible()) return false;
        var popup = icon != null ? &icon->PopupMenu.PopupMenu : &text->PopupMenu.PopupMenu;
        if (popup->List == null || popup->EntryNames == null || popup->EntryCount is < 1 or > 32 ||
            popup->List->GetItemCount() != popup->EntryCount) return false;
        var labels = new string[popup->EntryCount];
        for (var i = 0; i < labels.Length; i++)
        {
            var value = popup->EntryNames[i].Value;
            if (value == null) return false;
            labels[i] = Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)value).TextValue;
        }
        var index = QuestInteraction.UniqueChoice(title, labels);
        return index >= 0 && !popup->List->GetItemDisabledState(index);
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
            // Install the session before native interaction. If an exception
            // happens after the click, inspect the journal before any retry.
            var opening = new OfferSession(entry, goal, now);
            offerSession = opening;
            bool requested;
            try { requested = dialog.RequestOffer(entry, goal); }
            catch { opening.Yield(); throw; }
            if (!requested)
            {
                offerSession = null;
                if (now - arrival > 5000) DeferOffer("暂时无法与发放人交互。");
                return;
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
            var wet = local && WaterRouting.NeedsGraph(ride.InWater, nav.Layer(zone, goal.Position, now));
            if (TryPathfinder(goal, now, distance, wet, offer: true)) return;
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
                    if (!TryFieldRoute(goal, now, true, WayRoute.NativeTransfer(providers)))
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
        var move = nav.Move(position, goal, now, adjust: live && distance <= 4.5f, site: WayNavigation.StandSite.Issuer);
        if (move != TravelState.Blocked) return;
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
        if (!step.Yielded && (dialog.VisibleOffer() is { Length: > 0 } title && !step.Matches(title, native) ||
            native != 0 && native != entry.Id || acceptance.Active && acceptance.Quest != entry.Id))
        {
            step.Yield();
            EndAcceptance();
        }
        if (!step.Yielded && options.WatchOffers) ObserveAcceptance(now);
        if (acceptance.Active && acceptance.Quest != entry.Id)
        {
            step.Yield();
            EndAcceptance();
        }
        // An abandoned event can leave its occupied flag set after every
        // window has gone away. Do not keep retrying that offer forever.
        if (!registeredOffer && !dialog.Accepting && !InMovie && !gui.GameUiHidden &&
            !dialog.RecoveryWindow && dialog.InEvent && now - step.LastAction > 30000)
        {
            DeferOffer("接取事件未能确认，未重复接取。");
            return;
        }
        if (step.Yielded && (dialog.InEvent || InMovie || gui.GameUiHidden || dialog.RecoveryWindow))
        {
            mapStatus = $"等待当前窗口结束，随后核对「{entry.Name}」，不重复接取。";
            idleAfterOffer = 0;
            return;
        }
        if (registeredOffer)
        {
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
                return;
            }
            if (result == OfferAction.Accepted) Note($"已提交「{entry.Name}」的接取请求，等待日志确认。");
#if JOURNAL
            if (result == OfferAction.Accepted) WayJournal.Note("接取已请求", $"任务 {entry.Id}");
#endif
        }
        if (dialog.InEvent || InMovie || gui.GameUiHidden || dialog.RecoveryWindow)
        {
            if (!dialog.Accepting && !InMovie && now - step.LastAction > 20000)
                mapStatus = $"等待接取窗口 · {entry.Name} · 处理完当前窗口后自动继续。";
            idleAfterOffer = 0;
            return;
        }
        if (idleAfterOffer == 0) idleAfterOffer = now;
        if (now - idleAfterOffer > 12000) DeferOffer("未收到任务接取回执，未重复提交。");
    }
}
