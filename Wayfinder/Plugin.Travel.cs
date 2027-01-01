using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;

namespace Wayfinder;

public sealed partial class Plugin
{
    private const float LongLeg = LocalToolkit.NavigationPolicy.LongDistance;
    private bool swimmingRoute, wasDiving;
    private long waterWait;
    private int cityAttempt = -1;
    private bool PartyTravel => crystals.InParty;
    private TravelFares CurrentFares => new(options.Strategy, options.Teleport, options.AutoPayFares, AvoidRebill);

    // Read before releasing navigation or clearing passage. A submitted
    // transfer belongs to the game even after the caller cancels movement.
    private bool UnsettledTravel => ticketTrip is { Submitted: true, Leg.Cost: > 0 } || ferry.Submitted || passage is CrystalTrip { Submitted: true }
        or { MayCharge: true } or { FerryActive: true, TicketWindow: not 0 };

    // A route planned while solo might cast only after several legs. Revoke
    // that lease as soon as the party changes. Already dispatched requests
    // belong to the game, and a route with no teleport permission can stay.
    private void CheckPartyTravel(long now)
    {
        if (!nav.MayTeleport && passage is not CrystalTrip { Submitted: false, ReplanForParty: false } &&
            mapDirect is not { Submitted: false }) return;
        if (!client.IsLoggedIn || !PartyTravel) return;
        if (nav.MayTeleport)
        {
            nav.StopForInteraction(now);
            Recover("已组队，撤回原行程，核对落点后改走个人路线。", uncertain: true, failure: false);
            return;
        }
        if (mapRoute || mapDirect != null)
        {
            mapRoute = triedTransport = false;
            mapDirect = null;
            ride.Reset();
            mapStatus = "已组队，重新规划前往任务发放人的个人路线。";
            Note(mapStatus);
        }
        else if (passage != null)
        {
            passage.ReplanForParty = true;
            Note("已组队，取消尚未执行的大水晶传送，改用个人路线。");
        }
    }

    private static string FareName(FareMode fare) => fare switch
    {
        FareMode.Fastest => "最短耗时",
        FareMode.Cheapest => "最低费用",
        _ => "禁止付费",
    };

    private Objective[] RouteObjectives(QuestEntry quest, ulong stamp, Vector3 player)
    {
        var sites = run.Remaining(quest, stamp, reader.ReadObjectives(quest, zone, player));
        sites = ExploreSites(quest, stamp, player, sites);
        if (AreaGate.Next(zone, sites, options.CrossZones) is not { } gate) return sites;
        if (gate.From == 896 && FactoryLink.SalvageFloor(player)) gate = AreaGate.ReturnToFirst;
        if (data.GetExcelSheet<EObjName>().GetRowOrDefault(gate.Actor)?.Singular.ToString() != gate.Title) return sites;
        Vector3 point;
        if (gate.Actor == 2010879)
        {
            // Exploration layer QST_EOBJ_001 in n4r1, instance 8149908.
            point = new(-678.0031f, 338.4135f, -329.5095f);
        }
        else if (gate.Actor == 2010829)
        {
            // n4e8 planevent.lgb, instance 8143276 has no matching Level row.
            // As for all entrances, only the actual targetable actor can be used.
            point = new(1.419067f, 0.8638126f, 2.548157f);
        }
        else
        {
            var level = data.GetExcelSheet<Level>().GetRowOrDefault(gate.Level);
            if (level is not { Type: 45 } entry || entry.Object.RowId != gate.Actor ||
                entry.Territory.RowId != zone) return sites;
            point = new(entry.X, entry.Y, entry.Z);
        }
        if (!Expedition.Valid(point) || point == default) return sites;
        var id = gate.Actor;
        ulong live = 0;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj ||
                !gate.Matches(obj.BaseId) || !obj.IsTargetable || obj.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                !Expedition.Valid(obj.Position) || Vector3.DistanceSquared(obj.Position, point) > 36) continue;
            live = obj.GameObjectId;
            id = obj.BaseId;
            point = obj.Position;
            break;
        }
        return [new(id, live, gate.Title, zone, point, GoalKind.Interact, 92,
            "按当前任务的目的地选择免费区域入口", true, GateTo: gate.To)];
    }

    // Keep the original, character-bound quote throughout dismount. TryTeleport
    // re-reads its price, unlock and destination just before the only submission.
    private sealed class CrystalTrip(ulong character, Objective goal, AetheryteQuote quote, FareMode fare,
        uint mount, long now) : Passage(Transport.Direct, character, quote.Origin, goal, now)
    {
        internal AetheryteQuote Quote { get; } = quote;
        internal ushort FinalArea { get; init; } = goal.Territory;
        internal bool Intermediate => FinalArea != Target.Territory;
        internal FareMode Fare { get; } = fare;
        internal uint Mount { get; } = mount;
        internal bool Submitted { get; set; }
    }

    private FieldGates? fieldGates;
    private sealed class GateTrip(ulong id, Objective goal, FieldGates.Exit exit, long now)
        : Passage(Transport.Ride, id, exit.From, goal, now)
    {
        internal FieldGates.Exit Exit { get; } = exit;
        internal bool AtApproach;
        internal long AtExit;
    }

    // Native travel is composed of one verified leg at a time. Never refresh
    // ordinary teleport prices in a party. Personal transport is independent.
    private bool TryFieldRoute(Objective goal, long now, bool offer, bool canTeleport)
    {
        if (goal.Territory == zone || !options.CrossZones || ride.Transition ||
            ride.Restricted || identity.ContentId == 0 || nav.ManualMovement || crystals.ConfirmPending ||
            data.GetExcelSheet<TerritoryType>().GetRowOrDefault(goal.Territory)
                is not { IsPvpZone: false, ContentFinderCondition.RowId: 0 }) return false;
        if (ride.InWater)
        {
            // Never send a remote map's coordinates to the local movement
            // engine. Surface, then seek dry ground before pricing travel.
            if (!nav.NativeWater(now)) return false;
            var diving = ride.Diving;
            var anchor = diving ? position : nav.Shore(position, now);
            if (anchor == null) return false;
            var approach = new SpatialTrip(identity.ContentId, zone,
                goal with { Territory = zone, Position = anchor.Value }, now, true)
                { BeforeTransfer = true, Ground = !diving, Change = diving ? new DiveLeg(true) : null };
            if (offer) { mapSpatial = approach; mapWait = now; }
            else passage = approach;
            Note(diving ? "先上浮，再核实跨区通路。" : "先游向附近地面，上岸后重新规划。");
            return true;
        }
        if (ride.Flying)
        {
            var start = new SpatialTrip(identity.ContentId, zone, goal with { Territory = zone, Position = position },
                now, false) { Riding = true, Landing = true, BeforeTransfer = true };
            if (offer) { mapSpatial = start; mapWait = now; }
            else passage = start;
            Note("先在当前地图降落，再核实跨区通路。");
            return true;
        }
        var fares = CurrentFares;
        var grouped = PartyTravel;
        var useCrystals = fares.NativeCrystals(canTeleport, grouped);
        var quotes = useCrystals ? crystals.Read() : [];
        var direct = DirectRoute.Select(quotes, goal, fares.Strategy);
        if (direct != null && (direct.Cost == 0 || fares.Strategy == FareMode.Fastest))
            return Transfer(direct);

        // Ask early so SPARROW and the local verifier can both warm up
        // incrementally. Continue with native data when the IPC is absent.
        var hint = nav.SuggestedExit(zone, goal.Territory, now);
        fieldGates ??= new(data.GetExcelSheet<TerritoryType>());
        if (!fieldGates.Load(path => data.GetFile<Lumina.Data.FileResource>(path)?.Data))
        {
            Note("正在核对本地地图之间的免费出入口。");
            return true;
        }
        var steps = fieldGates.Distances(goal.Territory, now);
        var walking = fieldGates.Next(zone, position, steps, now, hint);
        if (TryTicket(goal, now, offer, directCost: direct?.Cost,
                verifiedWalk: hint.Status == 1 && walking?.Id == hint.Gate && walking?.To == hint.Next)) return true;
        if (walking is { } exit)
        {
            var walk = new GateTrip(identity.ContentId, goal, exit, now);
            if (offer) { mapGate = walk; mapWait = now; }
            else passage = walk;
            Note($"经免费地图出口 {zone} → {exit.To}，抵达后按实际位置重新规划。");
            return true;
        }
        var via = FieldGates.Via(quotes, steps, zone, fares.Strategy, grouped, useCrystals);
        if (direct != null && (via == null || fares.Strategy != FareMode.Cheapest || direct.Cost <= via.Cost))
            return Transfer(direct);
        return via != null && Transfer(via);

        bool Transfer(AetheryteQuote quote)
        {
            var leg = new CrystalTrip(identity.ContentId, goal with { Territory = quote.Territory }, quote, fares.Strategy,
                ride.CurrentMount, now) { FinalArea = goal.Territory };
            if (offer)
            {
                triedTransport = true;
                mapDirect = leg;
                mapStatus = $"经{Region(quote.Territory)}前往接取地";
                SubmitMapCrystal(leg, now);
            }
            else { passage = leg; SubmitCrystal(leg, now); }
            return true;
        }
    }

    private void ReplanFromHere(long now)
    {
        if (!run.Reroute(zone, now)) { Recover("正在重新核对原任务。"); return; }
        ResetInputs(keepDive: true);
        initialMount = ride.Stable ? ride.CurrentMount : 0;
        goals = [];
        next = 0;
        Note($"按实际落点重新规划，当前地图 {zone}。");
    }

    private void FollowGate(GateTrip trip, long now, bool offer)
    {
        var gate = trip.Exit;
        if (zone != gate.From)
        {
            nav.Stop();
            if (zone != gate.To) { Recover("实际地图与预计出口不同，重新规划。", failure: false); return; }
            if (offer) { mapGate = null; triedTransport = false; mapWait = now; }
            else ReplanFromHere(now);
            return;
        }
        if (!options.CrossZones || ride.Flying || ride.InWater || ride.Restricted || nav.ManualMovement ||
            crystals.ConfirmPending || dialog.InEvent || dialog.RecoveryWindow || ferry.Occupied)
        { Recover("地图出口或通行条件变化，重新核对。", failure: false); return; }
        if (!ReadyAfterStop(now) || ride.Transition || dialog.ReadInput() != QuestInteraction.InputState.Clear) return;
        // Approach the verified return spawn first. The second segment runs
        // into the actual exit volume. Completion requires a real area change.
        if (trip.AtExit == 0)
        {
            var result = nav.Move(position, trip.AtApproach ? gate.Point : gate.Approach,
                trip.AtApproach ? 1.3f : 3f, now);
            if (result == TravelState.Blocked)
            {
                if (!nav.Exhausted) { Recover(nav.Status); return; }
                fieldGates?.Failed(gate, now);
                if (TryPathfinderFallback(trip.Target, now, offer)) return;
                Recover("该地图出口不可达，改查其他出口。");
                return;
            }
            if (result != TravelState.Arrived) { Note(nav.Status); return; }
            if (!trip.AtApproach) { trip.AtApproach = true; return; }
            trip.AtExit = now;
        }
        if (now - trip.AtExit < 4500) { Note("已到出口，等待游戏确认换区。"); return; }
        fieldGates?.Failed(gate, now);
        Recover("此处未能换区，暂时排除这个出口，重新规划。");
    }

    private void SubmitCrystal(CrystalTrip leg, long now)
    {
        if (leg.Submitted) return;
        if (PartyTravel) { CheckPartyTravel(now); return; }
        var quote = leg.Quote;
        if (!CurrentFares.Teleport || !options.CrossZones || CurrentFares.Strategy != leg.Fare ||
            zone != quote.Origin || quote.Territory != leg.Target.Territory || owner != quote.Owner ||
            ride.Flying || ride.InWater || ride.Restricted || crystals.ConfirmPending || ferry.Occupied ||
            (ride.Mounted && ride.CurrentMount != 0 && ride.CurrentMount != leg.Mount) ||
            nav.ManualMovement || !nav.Inspect(now, out var realm, out var ground, out var snapshot) ||
            !(realm || ground) || (leg.Fare != FareMode.FreeOnly && !WayRoute.NativeTransfer(snapshot)))
        { Recover("直达水晶、费用策略或角色状态变化，未发起传送。"); return; }
        if (leg.Mount != 0)
        {
            var result = ride.Dismount(now);
            if (result == TravelState.Blocked) { Recover(ride.Status); return; }
            if (result != TravelState.Arrived) { Note(ride.Status); return; }
            ride.Reset();
        }
        // A failed preflight is safe to retry. If the client throws after
        // taking the request, retain the flag for the recovery handler.
#if JOURNAL
        if (options.Diagnostics) WayJournal.Motion("请求原生大水晶传送",
            $"区域 {quote.Origin} → {quote.Territory}，水晶 {quote.Id}，{(leg.Intermediate ? "中转" : "直达")}");
#endif
        leg.Submitted = true;
        if (!crystals.TryTeleport(quote, leg.Fare == FareMode.FreeOnly ? 0 : quote.Cost, out var reason))
        {
            leg.Submitted = false;
#if JOURNAL
            if (options.Diagnostics) WayJournal.Note("原生传送回执", "未受理", true);
#endif
            Recover(reason);
            return;
        }
#if JOURNAL
        if (options.Diagnostics) WayJournal.Note("原生传送回执", "已受理，等待落点");
#endif
        Note($"{FareName(leg.Fare)} · 水晶 {quote.Id} · {reason}");
    }

    // This local lease never requests a teleport, even when it is resuming
    // the final section of a failed cross-zone itinerary.
    private sealed class SpatialTrip(ulong character, ushort area, Objective goal, long now, bool wet,
        bool failedRealm = false) : Passage(Transport.Ride, character, area, goal, now)
    {
        internal readonly bool Water = wet;
        internal DiveLeg? Change;
        internal bool BeforeTransfer, TriedDescent;
        internal bool RealmFailed = failedRealm, Landing, RealmLeg, Ground;
        internal long LandingSince, LastAction;
        internal int Adjustments;
        internal Vector3 Point = goal.Position;
        internal Vector3? HuntPoint;
        internal NpcLanding? Npc;
        internal long SettledSince, ProbeWait;
        internal long NextCenterCheck;
        internal bool WasAirborne;
        internal FlightRecovery? ReturnFlight;
    }

    private bool ResumeFlight(SpatialTrip trip, long now)
    {
        if (trip.ReturnFlight is not { } retry) return false;
        if (!options.PreferFlight || !options.Flight || !options.Mount || !ride.Stable || ride.InWater ||
            ride.Flying || ride.Pending || ride.Diving || flags[ConditionFlag.InCombat] ||
            objects.LocalPlayer is not { IsDead: false, IsCasting: false } || !ride.MayFly ||
            !retry.Check(position, trip.Target.Position, now, LandingGeometry.ClearLaunch))
        {
            if (retry.Pending) retry.Finish(false);
            return false;
        }
        if (nav.Running || nav.GroundLeg)
        {
            if (!nav.CanReleaseAtGoal(position, now, retarget: true)) return false;
            retry.Releasing();
            nav.StopForInteraction(now);
            return true;
        }
        if (!nav.FreeForInteraction(now) || !nav.CanMoveSpatial(now, true))
        {
            retry.Finish(false);
            return false;
        }
        retry.Finish(true);
        trip.Ground = trip.WasAirborne = false;
        trip.Riding = true;
        trip.Point = trip.Target.Position;
#if JOURNAL
        WayJournal.Motion("途中着陆后恢复飞行", $"地面绕离后剩余 {Vector3.Distance(position, trip.Point):F1} 米");
#endif
        Note("已从地面绕开原落点，重新规划余下的飞行路线。");
        return true;
    }

    private bool TryLocalPath(Objective goal, long now, bool wet, bool flight, bool realm, bool offer)
    {
        if (goal.Territory != zone || ride.Restricted || (!wet && !flight && !ride.Flying)) return false;
        if (!wet && (!options.Mount || !options.Flight || !ride.MayFly)) return false;
        var near = ride.Flying && !wet && WayRoute.NearLanding(position, goal.Position);
        // Keep a provider's own water transitions when available. A local
        // 3D-only engine can reach a verified surface, then resume underwater.
        var native = wet && !realm && nav.NativeWater(now);
        bool underwater = native && nav.Layer(zone, goal.Position, now) == WaterLayer.Open;
        if (!near && !nav.CanMoveSpatial(now, !realm && (!wet || ride.Diving || native))) return false;
        ride.MountId = options.MountId != 0 && RideController.Unlocked(options.MountId) ? options.MountId : 0;
        var trip = new SpatialTrip(identity.ContentId, zone, goal, now, wet)
            { Riding = ride.Mounted, Landing = near,
              Change = native && underwater != ride.Diving ? new DiveLeg(ride.Diving) : null,
              Ground = native && !underwater && !ride.Diving };
        if (offer) mapSpatial = trip;
        else passage = trip;
        Note(near ? "已在目标附近，优先原地降落。" : wet ? "按实际水深规划三维路线。" : "准备本区飞行，落地后重新核对目标。");
        return true;
    }

    private unsafe void RequestLanding()
    {
        if (!ride.Flying || !ride.Stable || ride.InWater || ride.Restricted || nav.ManualMovement ||
            objects.LocalPlayer is not { IsCasting: false, IsDead: false } || Unsafe(false, true) != null) return;
        var manager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
        const FFXIVClientStructs.FFXIV.Client.Game.ActionType type = FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction;
        if (manager == null || manager->ActionQueued || manager->AreaTargetingActionId != 0 ||
            manager->AnimationLock > 0 || FFXIVClientStructs.FFXIV.Client.Game.ActionManager.MemberFunctionPointers.GetActionStatus == null ||
            FFXIVClientStructs.FFXIV.Client.Game.ActionManager.MemberFunctionPointers.UseAction == null ||
            manager->GetActionStatus(type, 23, 0xE0000000) != 0) return;
        // The game decides whether a descent can start. Never infer touchdown
        // from a submitted action or try to dismount during the transition.
#if JOURNAL
        using var scope = PluginActionScope.Enter((uint)type, 23);
#endif
        manager->UseAction(type, 23, 0xE0000000);
    }

    private void FollowSpatial(SpatialTrip trip, long now, bool offer)
    {
        if (trip.Target.Territory != zone || nav.ManualMovement || ride.Restricted ||
            crystals.ConfirmPending || ferry.Occupied || dialog.InEvent || dialog.RecoveryWindow)
        { Recover("三维行程环境已变化，重新核对当前目标。", failure: false); return; }
        if (!ReadyAfterStop(now) || ride.Transition || dialog.ReadInput() != QuestInteraction.InputState.Clear) return;
        if (ChangeLayer(trip, now, offer)) return;
        var wet = trip.Water;
        var target = trip.Target;
        if (!wet && ride.Flying) trip.WasAirborne = true;
        if (wet && trip.BeforeTransfer && trip.Ground)
        {
            if (ride.Diving || ride.Flying) { Recover("水面状态变化，重新核对通路。"); return; }
            if (!ride.InWater)
            {
                if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
                if (ReadyAfterStop(now)) FinishLocal();
                return;
            }
            var swim = nav.Move(position, target.Position, .5f, now);
            if (swim == TravelState.Arrived) Fail("已接近岸边，仍未确认离开水面，未请求交通。");
            else if (swim == TravelState.Blocked && nav.Exhausted) Fail(nav.Status);
            else if (swim == TravelState.Blocked) Recover(nav.Status);
            else Note(nav.Status);
            return;
        }
        if (!offer && !wet && !trip.BeforeTransfer && !trip.RealmLeg && target.RoamingHunt &&
            !trip.Landing && trip.Adjustments == 0 && HuntApproach(target, now) is { } enemy)
        {
            // Keep the quest marker for credit. Approach the live enemy's
            // elevation before descending, ignoring small changes in position.
            var land = FieldCombatPolicy.HuntLanding(position, enemy);
            if (trip.HuntPoint is not { } previous || land ||
                FieldCombatPolicy.RefreshHuntPoint(position, previous, enemy))
            {
                trip.HuntPoint = trip.Point = enemy;
#if JOURNAL
                var delta = position - enemy;
                WayJournal.Note(land ? "准备在讨伐目标附近降落" : "更新讨伐接近点",
                    $"任务 {chosen} 水平 {new Vector2(delta.X, delta.Z).Length():F1} 米 高差 {delta.Y:F1} 米");
#endif
                if (land)
                {
                    trip.Landing = true;
                    Note("已接近本阶段讨伐目标，结束本段飞行，落地后重新核实。");
                }
                else Note("已发现本阶段讨伐目标，按现场位置接近。");
            }
        }
        if (!offer && !wet && !trip.BeforeTransfer && !trip.RealmLeg && !trip.Landing &&
            trip.HuntPoint == null && trip.Adjustments == 0 && options.AutoFieldCombat && run.Mode != RouteMode.Lead &&
            Expedition.AboveHuntMarker(target, zone, position) && !ride.InWater &&
            selected != null && run.Current(selected, reader.ReadProgress(selected)))
        {
            trip.HuntPoint = trip.Point = position;
            trip.Landing = true;
            Note("已在讨伐区中心上方，按脚下地面降落并重新查找目标。");
        }
        if (trip.HuntPoint is { } point) target = target with { Position = point };
        if (trip.RealmLeg)
        {
            var leg = nav.CheckRoute(now, out var reason);
            if (leg == TravelState.Moving)
            {
                if (!nav.StopStalledLocalLeg(position, trip.Point, now, localMotion: true)) return;
                trip.RealmLeg = false;
                trip.RealmFailed = true;
                trip.Landing = !wet && ride.Flying && WayRoute.NearLanding(position, target.Position);
                trip.Ground = !wet && !ride.Flying;
                Note("MTR 本区移动没有进展，等原路线释放后重新选择接近方向。");
                return;
            }
            if (leg == TravelState.Blocked && !nav.FailedRoute) { Recover(reason); return; }
            trip.RealmLeg = false;
            trip.RealmFailed = true;
            nav.Stop();
            trip.Landing = !ride.Flying || WayRoute.NearLanding(position, target.Position);
            return;
        }
        if (!offer && !wet && !trip.BeforeTransfer && !trip.Ground && !trip.Landing &&
            ride.Flying && !ride.InWater && now >= trip.NextCenterCheck &&
            target is { Kind: GoalKind.Unknown, Probe: false } &&
            Vector3.DistanceSquared(position, target.Position) <= 32 * 32 &&
            liveSearch is { Focus.Center: true } search && searchOwner == identity.ContentId &&
            selected != null && run.Current(selected, reader.ReadProgress(selected)))
        {
            trip.NextCenterCheck = now + 700;
            if ((!nav.Running || nav.CanReleaseAtGoal(position, now, retarget: true)) &&
                search.ProjectCenter(target, position, LandingGeometry.SearchSurface))
            {
#if JOURNAL
                WayJournal.Note("搜索圈地面复核", $"任务 {chosen} 标记 {target.Marker}，观察点高于标记 {search.Focus!.Value.Position.Y - target.Position.Y:F1} 米");
#endif
                ReplanFromHere(now);
                return;
            }
        }
        if (PrepareNpcLanding(trip, now, offer)) return;
        if (trip.Landing && wet && ride.InWater && !trip.Ground)
        {
            if (Vector3.Distance(position, target.Position) <= Expedition.Tolerance(target)) FinishLocal();
            else trip.Landing = false;
            return;
        }
        if (trip.Landing)
        {
            // Use the exact live column before requesting a descent. A projected
            // lower floor must not replace a previously verified NPC platform.
            if (trip.Npc == null && !wet && ride.Flying && ride.Stable && !ride.InWater &&
                objects.LocalPlayer is { IsCasting: false, IsDead: false } && (!trip.TriedDescent || nav.Descending))
            {
                trip.TriedDescent = true;
                if (nav.Descend(position, trip.Point, now))
                {
                    Note("已核实脚下地面，沿 vnavmesh 自有路线短距离降落。");
                    return;
                }
            }
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now)) return;
            if (!ride.Flying)
            {
                if (ride.Mounted || ride.Pending)
                {
                    var down = ride.Dismount(now);
                    if (down == TravelState.Blocked) { Recover(ride.Status); return; }
                    if (down != TravelState.Arrived) { Note(ride.Status); return; }
                }
                if (VerifyNpcTouchdown(trip, now)) FinishLocal();
                return;
            }
            if (trip.LandingSince == 0) trip.LandingSince = now;
            if (now - trip.LandingSince < 2800)
            {
                if (now - trip.LastAction >= 1200)
                {
                    if (trip.Npc is { } plan && !plan.Aligned(position, LandingGeometry.Probe))
                    {
                        RejectLanding(trip, "实际悬停点下方没有确认同层支撑", landed: false);
                        return;
                    }
                    trip.LastAction = now;
                    RequestLanding();
                    Note("已到目标附近，等待游戏确认着地。");
                }
                return;
            }
            if (trip.Npc != null)
            {
                RejectLanding(trip, "该位置无法降落", landed: false);
                return;
            }
            if (WayRoute.LandingPoint(position, target.Position, trip.Adjustments++) is not { } offset)
            { Fail("附近落点均未确认，按当前位置重新规划。"); return; }
            trip.Point = offset;
            trip.Landing = false;
            trip.LandingSince = 0;
            trip.TriedDescent = false;
            Note($"落点暂不可用，正在改从侧面降落（{trip.Adjustments}/4）。");
            // Only an adjusted same-zone point can be sent back to MTR.
            if (!nav.CanMoveSpatial(now, true) &&
                nav.Launch(target with { Position = offset }, true, FareMode.FreeOnly, true, true, false, now))
            {
                trip.RealmLeg = true;
                return;
            }
        }
        if (trip.Ground)
        {
            if (!wet && !trip.BeforeTransfer && trip.HuntPoint == null && !trip.Landing &&
                trip.Adjustments == 0 && ResumeFlight(trip, now)) return;
            var walk = wet || trip.BeforeTransfer || trip.HuntPoint.HasValue
                ? nav.Move(position, target, now, liveHunt: trip.HuntPoint.HasValue)
                : MoveQuestGround(target, now, offer);
            if (walk == TravelState.Arrived) trip.Landing = true;
            else if (walk == TravelState.Blocked && nav.Exhausted) Fail(nav.Status);
            else if (walk == TravelState.Blocked) Recover(nav.Status, failure: false);
            else Note(nav.Status);
            return;
        }
        if (!wet && (!options.Mount || !options.Flight || !ride.MayFly))
        { Recover("飞行条件变化，重新选择行程。", failure: false); return; }
        if (!wet && !trip.Riding)
        {
            if (!nav.FreeForInteraction(now)) return;
            var mount = ride.Mount(now);
            if (mount == TravelState.Blocked)
            {
                if (ride.Mounted || ride.Flying || ride.InWater) { Recover(ride.Status); return; }
                ride.Reset();
                trip.Ground = true;
                trip.Npc = null;
                Note("当前无法上马，改走地面。");
                return;
            }
            if (mount != TravelState.Arrived) { Note(ride.Status); return; }
            trip.Riding = true;
        }
        if (!wet && !ride.Stable && !ride.Flying)
        {
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            trip.Ground = trip.Npc == null && !WayRoute.NearLanding(position, target.Position);
            trip.Landing = !trip.Ground;
            return;
        }
        var tolerance = wet ? Expedition.Tolerance(target) : trip.Npc != null ? NpcLanding.Tolerance :
            trip.Adjustments != 0 ? 1.4f :
            trip.HuntPoint.HasValue ? 2f : 2.85f;
        var move = nav.MoveSpatial(position, trip.Point, tolerance, now, wet, !wet || ride.Diving,
            ride.Flying, liveHunt: trip.HuntPoint.HasValue);
        if (move == TravelState.Arrived)
        {
            if (wet && ride.InWater) FinishLocal();
            else if (wet && !ride.Mounted && !ride.Flying) FinishLocal();
            else trip.Landing = true;
            return;
        }
        if (move != TravelState.Blocked) { Note(nav.Status); return; }
        if (!nav.Exhausted) { Recover(nav.Status); return; }
        if (trip.Npc != null)
        {
            RejectLanding(trip, "飞行路线无法接近该落点", landed: !ride.Flying);
            return;
        }
        if (!wet && ride.Flying && (trip.HuntPoint.HasValue
            ? FieldCombatPolicy.HuntLanding(position, target.Position) : WayRoute.NearLanding(position, target.Position)))
        { trip.Landing = true; return; }
        if (!trip.RealmFailed && nav.Launch(target, true, FareMode.FreeOnly, !wet, !wet, false, now,
            swim: wet && nav.Layer(zone, target.Position, now) == WaterLayer.Open))
        {
            trip.RealmLeg = true;
            Note("本段三维路线未能抵达，改由 MTR 继续同图行程。");
            return;
        }
        if (!wet && !ride.Flying && !ride.InWater)
        {
            trip.Ground = true;
            if (trip.WasAirborne && trip.Adjustments == 0 && trip.HuntPoint == null && !trip.BeforeTransfer)
                (trip.ReturnFlight ??= new()).Touchdown(position, now);
            nav.AvoidRealmForWalk();
            Note("三维路线未能抵达，已在地面，改走地面路线。");
            return;
        }
        Fail("暂时找不到通往目标的三维路线。");

        void Fail(string reason)
        {
            if (!offer && !wet && !trip.BeforeTransfer && RefineSearchLanding(target, now)) return;
            if (!wet && !trip.BeforeTransfer && TryPathfinderFallback(target, now, offer)) return;
            if (offer) DeferOffer(reason);
            else RouteFailure(now, reason, exhausted: true);
        }

        void FinishLocal()
        {
            if (offer)
            {
                mapSpatial = null;
                triedTransport = !trip.BeforeTransfer;
                ride.Reset();
                mapStatus = "按实际位置核对发放人";
            }
            else if (trip.BeforeTransfer) ReplanFromHere(now);
            else Resume(now);
        }
    }

    private bool OnSearchGround(Objective goal) =>
        run.Mode != RouteMode.Lead && (options.AutoFieldCombat || goal.Kind == GoalKind.Unknown) &&
        !ride.Flying && !ride.InWater && !ride.Transition && !ride.Restricted &&
        (Expedition.AtSearchArea(goal, zone, position) || Expedition.AboveHuntMarker(goal, zone, position));

    private void Travel(Objective goal, long now)
    {
        if (zone == 896 && !ride.Mounted && !ride.InWater && !ride.Flying &&
            nav.FactoryMove(zone, position, goal, now) is { } leg)
        {
            if (leg == TravelState.Blocked) Recover(nav.Status);
            else Note(nav.Status);
            return;
        }
        var remote = goal.Territory != zone;
        if (remote && !options.CrossZones) { Recover("当前设置不允许自动换区，等待同图路线。"); return; }
        // A mounted arrival still needs a dismount. Do not start a second
        // navigation request to reach the marker's estimated altitude.
        if (!remote && OnSearchGround(goal) && (ride.Mounted || ride.Pending))
        {
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now)) return;
            var state = ride.Dismount(now);
            if (state == TravelState.Blocked) Recover(ride.Status);
            else Note(ride.Status);
            return;
        }
        var contact = !remote && goal.RoamingHunt && !ride.Pending ? FindHunt(goal, now, 0) : null;
        var hunt = contact?.Point;
        var distance = Vector3.Distance(position, goal.Position);
        var layer = !remote && !nav.Running ? nav.Layer(zone, hunt ?? goal.Position, now) : WaterLayer.Unknown;
        var wet = WaterRouting.NeedsGraph(ride.InWater, layer);
        if (!remote && !wet && !nav.Running && !nav.GroundLeg && RefineSearchLanding(goal, now)) return;
        if (TryPathfinder(goal, now, distance, layer, offer: false, contact: contact)) return;
        // On foot, finish a short approach on the actual ground. Do not
        // take off again because the quest marker's height is inaccurate.
        if (!ride.Flying && !ride.Mounted && hunt is { } live && Vector3.DistanceSquared(position, live) <= 45 * 45)
        {
            var walk = nav.Move(position, live, 3f, now, approach: true, liveHunt: true);
            if (walk == TravelState.Blocked && nav.Exhausted && TryPathfinderFallback(goal, now, false)) return;
            if (walk == TravelState.Blocked) RouteFailure(now, nav.Status, nav.Exhausted);
            else Note(walk == TravelState.Arrived ? "已靠近讨伐目标，复核可攻击状态。" : nav.Status);
            return;
        }
        var continuingRide = initialMount != 0 && ride.CurrentMount == initialMount;
        if (ride.InWater && nav.Running)
        {
            nav.StopForInteraction(now);
            if (!ReadyAfterStop(now)) return;
        }
        var preferFlight = !remote && !wet && !nav.Running && !nav.GroundLeg &&
            WayRoute.FlightLeg(distance, goal.Position.Y - position.Y, options.Mount, options.Flight, options.PreferFlight) &&
            ride.MayFly;
        var cityCandidate = !remote && !wet && !preferFlight && !continuingRide && !nav.Running &&
            !nav.GroundLeg && cityAttempt != run.Revision && crystals.FasterNetwork(zone, position, goal.Position);
        if (!nav.Running && (continuingRide || remote || wet || preferFlight || cityCandidate ||
            !nav.GroundLeg && distance >= LongLeg))
        {
            if (identity.ContentId == 0 || crystals.ConfirmPending ||
                data.GetExcelSheet<TerritoryType>().GetRowOrDefault(goal.Territory) is not { IsPvpZone: false } terrain ||
                terrain.ContentFinderCondition.RowId != 0)
            { Recover("角色、确认框或目的地不适合自动行程。"); return; }
            if (!nav.Inspect(now, out var realm, out var ground, out var state))
            {
                Recover(state.Yield ? "已有导航、暂停或接口状态不明，未接管移动。" :
                    "无法核实行程接口，请检查 SPARROW 的外部导航权限和导航状态。");
                return;
            }

            if (!realm && ground && (cityCandidate || remote) && BeginCity(goal, now, offer: false)) return;
            // SPARROW uses native transport even if an idle MTR is installed.
            // With older providers retain the incompatible-MTR fare guard.
            if (!realm && remote && ground &&
                (TryFieldRoute(goal, now, false, WayRoute.NativeTransfer(state)) ||
                 TryPathfinderFallback(goal, now, false))) return;
            if (!realm && remote && !WayRoute.NativeTransfer(state))
            { Recover("当前无法核实跨区接口，也未找到可用免费出口。"); return; }
            if (!remote && TryLocalPath(goal, now, wet, preferFlight, realm, false)) return;
            // MTR or a ground-only ride can be the only local provider.
            // Change only its local destination, never the expedition lock.
            if (!remote && !wet && hunt is { } approach)
            {
                goal = goal with { Position = approach };
                distance = Vector3.Distance(position, approach);
            }
            if (!remote && !realm && ground && !wet && distance >= LongLeg && TryTicket(goal, now, false)) return;
            if (WayRoute.UseGroundRide(realm, remote, wet, ride.Flying, continuingRide, ride.Stable))
            {
                // A ground-only provider can carry the initial mount. The
                // existing ride controller confirms arrival and dismount.
                passage = new(Transport.Ride, identity.ContentId, zone, goal, now) { Riding = true };
                Note("沿用当前坐骑，按本区地面路线前往目标。");
                return;
            }
            var grouped = remote && PartyTravel;
            var fares = CurrentFares;
            var allowDirect = fares.Teleport && options.CrossZones && !grouped;
            if (!realm && (wet || ride.Flying))
            {
                var need = ride.Flying ? NavigationNeed.Flight : wet ? NavigationNeed.Water : NavigationNeed.Riding;
                Recover(nav.PluginHint(now, need, state) ?? "当前水层或飞行网格尚不可用，等待合适的三维路线。");
                return;
            }
            if (!remote && wet && layer == WaterLayer.Unknown)
            {
                if (waterWait == 0) waterWait = now;
                if (now - waterWait >= 12_000) Recover("未能核实当前水域网格，等待可用三维路线。");
                else Note("正在等待可用的水域网格，保留目标高度。");
                return;
            }
            waterWait = 0;
            if (realm && !continuingRide && remote && allowDirect && fares.Strategy == FareMode.FreeOnly)
            {
                // With MTR, paid routes always go through its full route comparison.
                // A zero-gil direct destination also works in strict free mode.
                var direct = DirectRoute.Select(crystals.Read(), goal, fares.Strategy);
                if (direct != null)
                {
                    var planned = new CrystalTrip(identity.ContentId, goal, direct, fares.Strategy,
                        continuingRide ? initialMount : 0, now);
                    passage = planned;
                    SubmitCrystal(planned, now);
                    return;
                }
            }
            // Prefer a local 3D trip when flying is actually unlocked here.
            // Ordinary long walks use local MoveTo below, not a second
            // transport request. The local call cannot teleport or spend gil.
            var city = realm && cityCandidate;
            if (realm && (city || WayRoute.NeedsGraph(remote, wet, continuingRide, ground, preferFlight)))
            {
                if (remote && !BeginRemote(goal, fares, grouped, now))
                {
                    if (BatchActive) RouteFailure(now, "相同条件下暂无跨区路线。", true);
                    else
                    {
                        next = now + 750;
                        Note("当前路线不可达，等待位置或交通条件变化，同时定期重新检查。");
                    }
                    return;
                }
                nav.AutoPayFares = fares.Tickets;
                var mount = options.Mount && (continuingRide || remote || ride.MayMount);
                var fly = mount && options.Flight && (continuingRide && ride.Flying || remote || ride.MayFly);
                swimmingRoute = layer == WaterLayer.Open;
                // Keep the risk marker even if the IPC throws after dispatch.
                passage = new(Transport.Realm, identity.ContentId, zone, goal, now)
                {
                    PreferredFlight = preferFlight && fly, SeenMount = continuingRide, CityNetwork = city,
                    MayCharge = fares.MayCharge(remote, grouped)
                };
                if (!nav.Launch(goal, !remote, fares.Strategy, mount, fly, fares.Teleport, now,
                        swim: swimmingRoute, cityNetwork: city, party: grouped, allowFreeWarps: fares.AllowFreeWarps))
                {
                    passage.MayCharge = false; // Launch declined before submission.
                    Recover("移动输入或接口状态发生变化，未提交 MTR 行程。");
                    return;
                }
                if (city)
                {
                    cityAttempt = run.Revision;
                    Note($"已请求 MTR 比较步行与免费城内水晶，目标 {goal.DataId}，{FareName(fares.Strategy)}，禁止付费和离开本区。");
                    return;
                }
                if (passage.PreferredFlight)
                {
                    Note($"优先飞行接近目标 {goal.DataId}，距离 {distance:0} 米，已请求 MTR 同图骑乘、飞行和落地。");
                    return;
                }
                if (swimmingRoute)
                {
                    Note($"MTR 已请求同图开阔水域三维路径，目标 {goal.DataId}，保留深度，不要求落地。");
                    return;
                }
                if (wet) Note(layer == WaterLayer.Dome ? "水下目标位于干燥穹顶，按实际地面抵达。" : "正在从水中前往任务区域。");
                Note($"MTR 已请求 {zone} → {goal.Territory}，目标 {goal.DataId}，{FareName(fares.Strategy)}，" +
                    $"大水晶传送 {(grouped ? "组队禁用" : OnOff(nav.MayTeleport))}，免费 NPC 换区 {OnOff(fares.AllowFreeWarps || fares.Tickets)}，骑乘 {OnOff(mount)}，飞行 {OnOff(fly)}。");
                return;
            }
            if (remote)
            {
                var reason = grouped ? "组队时不使用大水晶传送。" :
                    AvoidRebill ? "原行程未确认，暂时没有免费续程。" :
                    options.Teleport ? "没有符合费用策略的直达水晶。" : "当前不允许传送。";
                RouteFailure(now, reason + nav.PluginHint(now, NavigationNeed.Transfer, state), exhausted: true);
                return;
            }
            if (distance >= LongLeg && ground && options.Mount && ride.MayMount)
            {
                passage = new(Transport.Ride, identity.ContentId, zone, goal, now);
                Note("地面行程，准备骑乘。");
                return;
            }
        }

        var result = hunt is { } enemy && !wet
            ? nav.Move(position, goal with { Position = enemy }, now, liveHunt: true)
            : MoveQuestGround(goal, now);
        if (result == TravelState.Blocked && nav.Exhausted && TryPathfinderFallback(goal, now, false)) return;
        if (result == TravelState.Blocked && nav.Exhausted && TryTicket(goal, now, false, failedWalk: true)) return;
        if (result == TravelState.Blocked) RouteFailure(now, nav.Status, nav.Exhausted);
        else Note(nav.Status);
    }

    private static string OnOff(bool value) => value ? "允许" : "关闭";

    private void Follow(Passage trip, long now)
    {
        var between = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType == 0 || client.TerritoryType > ushort.MaxValue;
        if (!between && dialog.CapturedClick && !nav.ManualMovement &&
            !flags[ConditionFlag.InCombat] && !flags[ConditionFlag.Unconscious] && !client.IsPvP) return;
        if (trip.Mode == Transport.Realm && trip.CrossZone && !between && QuestInteraction.ManualInput()) lastDockInput = now;
        if (trip.Mode == Transport.Realm && trip.CrossZone && !trip.FerryUsed && !dockWatch.Vetoed && AllowFerry)
        {
            if (dockWatch.Leg != null && (between || now == lastDockInput || ferry.Occupied))
                DeclineFerry("观察期间出现手动操作、交互或转场");
        }
        if (trip.FerryActive && (!AllowFerry || !ferry.Submitted && (between || dockWatch.Vetoed)))
        { Recover("渡船授权、窗口或转场状态改变，未继续购票。"); return; }
        if (!between && flags[ConditionFlag.InCombat] && (trip.Mode == Transport.Ride || trip.PreferredFlight) &&
            !trip.CrossZone && run.Mode != RouteMode.Lead && !flags[ConditionFlag.Unconscious] &&
            !client.IsPvP && !crystals.ConfirmPending && !trip.FerryActive && identity.ContentId == journeyOwner &&
            zone == client.TerritoryType && !flags[ConditionFlag.BoundByDuty] &&
            !flags[ConditionFlag.BoundByDuty56] && !flags[ConditionFlag.BoundByDuty95])
        {
            Recheck(now, "同图骑乘途中遇敌，暂停移动，脱战后重新规划。");
            return;
        }
        if (!between && (flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.RidingPillion] || flags[ConditionFlag.OperatingSiegeMachine] ||
            flags[ConditionFlag.PilotingMech] || client.IsPvP || flags[ConditionFlag.BoundByDuty] ||
            flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95]))
        { Recover("等待战斗、特殊载具或副本状态结束。", failure: false); return; }
        if (now < next) return;
        next = now + 200;

        var actor = between ? null : objects.LocalPlayer;
        var area = between ? (ushort)0 : (ushort)client.TerritoryType;
        var before = trip.LastArea;
        var state = trip.Observe(between ? 0 : identity.ContentId, area, between || actor == null,
            actor?.Position ?? default, now);
        if (state == TravelState.Blocked) { Recover(trip.Detail); return; }
        if (before != trip.LastArea)
        {
            if (!trip.FerryActive) dockWatch.EnterArea(trip.LastArea);
            Note($"确认换区 {before} → {trip.LastArea}，目的地 {trip.Target.Territory}。");
        }
        if (actor != null && actor.IsDead) { Recover("等待角色恢复行动。", failure: false); return; }
        var taxi = trip.Mode == Transport.Realm && flags[ConditionFlag.UsingChocoboTaxi];
        if (actor != null && !taxi && (!options.Mount || trip.Mode == Transport.Direct &&
            trip is not CrystalTrip { Submitted: false, Mount: not 0 }) &&
            (ride.Mounted || ride.Flying || ride.Transition))
        { Recover("检测到其他骑乘操作，等待骑乘状态稳定。", failure: false); return; }
        if (state == TravelState.Waiting || actor == null)
        {
            if (between || actor == null) Note(trip.Detail);
            return;
        }
        // Preserve the existing transfer and its deadline. Never reissue it
        // or touch a payment window while a scene is covering the journey.
        if (options.AutoHandleScenes && !trip.FerryActive && !crystals.ConfirmPending &&
            (InMovie || gui.GameUiHidden))
        {
            Note("正在换区，等待过场或游戏界面恢复后核对原行程。");
            return;
        }
        if (Unsafe(false, true) is { } blocked) { Recover(blocked, failure: false); return; }
        if (!taxi && (ride.Restricted || !WaterRouting.MayContinue(trip.Mode == Transport.Realm || trip is SpatialTrip, ride.Diving,
                flags[ConditionFlag.RidingPillion], flags[ConditionFlag.OperatingSiegeMachine] || flags[ConditionFlag.PilotingMech],
                flags[ConditionFlag.Transformed])))
        { Recover("等待搭乘、特殊载具或潜水状态稳定。", failure: false); return; }
        if (wasDiving != ride.Diving)
        {
            wasDiving = ride.Diving;
            Note(wasDiving ? "已进入潜水层，保留三维路线。" : "已离开潜水层，继续核对实际落点。");
        }
        if (trip.Mode == Transport.Direct && crystals.ConfirmPending)
        {
            Recover("等待传送确认窗口关闭，不代选票券或扣费选项。", uncertain: true, failure: false);
            return;
        }

        zone = area;
        position = actor.Position;
#if JOURNAL
        WayJournal.Frame(now, zone, position, run.State, trip.Target);
#endif
        owner = actor.EntityId;
        var destination = area == trip.Target.Territory;
        if (trip.ReplanForParty)
        {
            if (!ReadyAfterStop(now) || taxi || actor.IsCasting || ride.Transition || crystals.ConfirmPending ||
                ferry.Occupied || dialog.InEvent) return;
            ReplanFromHere(now);
            return;
        }
        if (trip is CrystalTrip { Submitted: false } prepared)
        {
            var active = reader.ReadJournal().FirstOrDefault(q => q.Id == chosen);
            if (active == null || !run.Current(active, reader.ReadProgress(active)))
            { Recover("下马期间任务进度变化，未提交传送。"); return; }
            SubmitCrystal(prepared, now);
            return;
        }
        if (now >= trip.AuditAt || trip.Arrived || trip.FerryPolling)
        {
            trip.AuditAt = now + 900;
            journal = reader.ReadJournal();
            selected = journal.FirstOrDefault(q => q.Id == chosen);
            var complete = selected == null && reader.Completed(chosen);
            if (options.ContinueChain && run.WaitingForCompletion(selected == null && !complete, now))
            {
                if (nav.Running) nav.StopForInteraction(now);
                trip.AuditAt = now;
                Note("等待游戏确认任务完成。");
                return;
            }
            if (selected == null)
            {
                if (!complete) Recover("行程中暂时找不到任务，重新检查日志。");
                else { ResetInputs(); run.Pause("游戏已确认任务完成。", true); Note(run.Status); }
                return;
            }
            var stamp = reader.ReadProgress(selected);
            if (stamp == 0) { Recover("等待任务进度恢复。"); return; }
            if (!run.Current(selected, stamp))
            {
                // Arrival triggers can advance the quest before the route task returns.
                // Never keep travelling to a stale target. Tick debounces the new stamp.
                if (!trip.ProgressConfirmed(stamp, now))
                {
                    trip.AuditAt = now;
                    Note("检测到进度变化，等待稳定确认。");
                    return;
                }
                if (!destination && !trip.FerryActive && !ride.Mounted && !ride.Flying && !ride.Transition)
                {
                    Resume(now, progressChanged: true);
                    return;
                }
                if (trip.FerryActive || !trip.MayFinishLanding(area, position))
                {
                    if (ride.Mounted || ride.Flying || ride.Transition)
                    { Recover("途中进度已变化，未强制落地或下马。", failure: false); return; }
                    Resume(now);
                    return;
                }
                // A visit may be credited before MTR touches the ground. Keep the
                // existing arrival lease only, never submit another movement here.
            }
            else trip.ProgressConfirmed(0, now);
        }

        if (trip.FerryActive)
        {
            if (dialog.ReadInput() == QuestInteraction.InputState.Clear) FollowFerry(trip, now);
            return;
        }
        if (trip is GateTrip walking)
        {
            FollowGate(walking, now, false);
            return;
        }
        if (trip is SpatialTrip path)
        {
            FollowSpatial(path, now, false);
            return;
        }
        if (!trip.Arrived)
        {
            if (trip.Mode == Transport.Direct)
            {
                if (!destination) return;
#if JOURNAL
                if (options.Diagnostics) WayJournal.Note("原生传送已核实换区", $"区域 {area}");
#endif
                if (trip is CrystalTrip { Intermediate: true }) { ReplanFromHere(now); return; }
                Note("已确认直达水晶换区，将以实际落点重算路线。");
            }
            else if (trip.Mode == Transport.Realm)
            {
                if (nav.Stopping)
                {
                    if (ReadyAfterStop(now)) Resume(now);
                    return;
                }
                var result = nav.CheckRoute(now, out var reason);
                if (result == TravelState.Blocked)
                {
                    // An itinerary that has already delivered us to the right
                    // map must not issue another teleport to fix its landing.
                    if (destination && nav.FailedRoute && !taxi && !ride.Transition && !actor.IsCasting &&
                        !crystals.ConfirmPending && !ferry.Occupied && selected != null &&
                        run.Current(selected, reader.ReadProgress(selected)) && ride.Flying && !ride.InWater &&
                        options.Mount && options.Flight && ride.MayFly)
                    {
                        nav.Stop();
                        passage = new SpatialTrip(journeyOwner, area, trip.Target, now, false, failedRealm: true)
                        { Riding = true, Landing = WayRoute.NearLanding(position, trip.Target.Position) };
                        Note("已在目标地图，原飞行路线未能落地，改用本地三维路线和附近落点。");
                        return;
                    }
                    // On a remote trip the water volumes only become available
                    // after changing areas. A missing floor can then be correct.
                    if (!swimmingRoute && destination && nav.MissingFloor &&
                        nav.Layer(zone, trip.Target.Position, now) == WaterLayer.Open &&
                        selected != null && run.Current(selected, reader.ReadProgress(selected)) &&
                        !crystals.ConfirmPending && !ferry.Occupied)
                    {
                        nav.Stop();
                        if (!nav.Launch(trip.Target, true, FareMode.FreeOnly, false, false, false, now, swim: true))
                        { Recover("水层已变化，三维路径未就绪，未重复传送。"); return; }
                        swimmingRoute = true;
                        Note("已确认目标处于开阔水域，改走同图三维路径，不重复交通。");
                        return;
                    }
                    // Never repeat a failed city transfer or restart a cancelled route.
                    if (trip.CityNetwork && destination && nav.FailedRoute && !ride.Mounted && !ride.Flying &&
                        !ride.Transition && !ride.InWater && !actor.IsCasting && !crystals.ConfirmPending &&
                        !ferry.Occupied && selected != null && run.Current(selected, reader.ReadProgress(selected)))
                    {
                        nav.Stop();
                        if (nav.Inspect(now, out _, out var canWalk, out _) && canWalk)
                        {
                            Resume(now);
                            cityAttempt = run.Revision;
                            nav.AvoidRealmForWalk();
                            Note("城内路线暂不可用，已按实际位置改走地面路线。");
                            return;
                        }
                    }
                    // A rejected local flight path can fall back once, only
                    // after an actual provider error. Never restart cancellation.
                    if (trip.PreferredFlight && !trip.CrossZone && destination && nav.FailedRoute &&
                        !ride.Flying && !ride.InWater && !ride.Transition && !actor.IsCasting &&
                        !crystals.ConfirmPending && !ferry.Occupied && selected != null &&
                        run.Current(selected, reader.ReadProgress(selected)))
                    {
                        nav.Stop();
                        if (nav.Inspect(now, out _, out var groundReady, out _) && groundReady)
                        {
                            nav.AvoidRealmForWalk();
                            passage = new(Transport.Ride, identity.ContentId, zone, trip.Target, now)
                                { Riding = ride.Mounted };
                            Note("同图飞行路径不可达，已在地面，切换地面骑乘。");
                            return;
                        }
                    }
                    if (trip.CrossZone && !trip.FerryUsed && nav.NoRoute)
                    {
                        recovery.NoRoute(now);
                        Recover(reason, interruptedRoute: true);
                    }
                    else if (!BeginFerry(trip, now))
                    {
                        if (UnsettledTravel) Recover(reason, uncertain: true);
                        else RouteFailure(now, reason, nav.FailedRoute && !trip.FerryUsed);
                    }
                    return;
                }
                if (result == TravelState.Moving)
                {
                    trip.SeenMount = options.Mount && !taxi && ride.Mounted;
                    if (WatchFerry(trip, now)) return;
                    var localMotion = destination && !trip.CrossZone && !trip.CityNetwork && !trip.MayCharge &&
                        !trip.FerryUsed && !taxi && !ride.Transition && !actor.IsCasting && !ferry.Occupied &&
                        !crystals.ConfirmPending && !dialog.InEvent && !dialog.RecoveryWindow;
                    if (localMotion && !ride.Mounted && !ride.Flying && !ride.InWater &&
                        run.Mode != RouteMode.Lead && Expedition.CanAct(trip.Target, area) && dialog.CanReach(trip.Target))
                    {
                        nav.StopForInteraction(now);
                        if (ReadyAfterStop(now)) Resume(now);
                        return;
                    }
                    if (nav.StopStalledLocalLeg(position, trip.Target.Position, now, localMotion))
                    {
                        if (ride.Flying || ride.InWater || swimmingRoute)
                            passage = new SpatialTrip(journeyOwner, area, trip.Target, now, ride.InWater || swimmingRoute,
                                failedRealm: true) { Riding = ride.Mounted,
                                Landing = ride.Flying && WayRoute.NearLanding(position, trip.Target.Position) };
                        else
                        {
                            passage = new(Transport.Ride, journeyOwner, area, trip.Target, now) { Riding = ride.Mounted };
                            if (!ride.Mounted) passage.ContinueOnFoot();
                        }
                        Note("MTR 本区行程没有进展，释放后从当前位置换方向继续，不重复传送。");
                        return;
                    }
                    // Keep transport, flight, water and paid route comparison with MTR.
                    // Once safely on foot in the destination, hand the final walk
                    // back to the preferred engine. Never resubmit a cross-zone leg.
                    var closeInTown = trip.CityNetwork && trip.CanResume(area, position) &&
                        run.Mode != RouteMode.Lead && trip.Target.Kind != GoalKind.Visit && Expedition.CanAct(trip.Target, area);
                    if ((trip.CrossZone || closeInTown) && destination && !taxi && !ride.Mounted && !ride.Flying &&
                        !(options.PreferFlight && options.Mount && options.Flight && ride.MayFly &&
                          WayRoute.FlightLeg(Vector3.Distance(position, trip.Target.Position),
                              trip.Target.Position.Y - position.Y, options.Mount, options.Flight, options.PreferFlight)) &&
                        !ride.Transition && !ride.InWater && !actor.IsCasting && (closeInTown || !trip.CanResume(area, position)) &&
                        !ferry.Occupied && !crystals.ConfirmPending && selected != null &&
                        run.Current(selected, reader.ReadProgress(selected)) &&
                        (closeInTown || nav.Layer(area, trip.Target.Position, now) == WaterLayer.Dry &&
                            !crystals.FasterNetwork(area, position, trip.Target.Position)) &&
                        nav.TryGroundHandoff(now, Vector3.Distance(position, trip.Target.Position)))
                    {
                        Note(closeInTown ? "已到城内目标附近，等待 MTR 释放路线，核对交互位置。" :
                            "已到达目标地图，等待 MTR 释放路线，再核对地面寻路。");
                        if (ReadyAfterStop(now)) Resume(now);
                        return;
                    }
                    Note(ride.Diving ? "MTR 潜水中，按三维距离核对目标。" : ride.Flying ? "MTR 飞行中。" : taxi ? "MTR 正在搭乘交通工具。" :
                        ride.Transition ? "MTR 正在切换骑乘状态。" : ride.Mounted ? "MTR 骑乘中。" :
                        actor.IsCasting ? "MTR 行程中，等待读条结束。" : "MTR 行程中，等待实际抵达。");
                    return;
                }
                nav.Stop();
                Note("MTR 返回完成，正在复核位置和落地状态。");
            }
            else if (!GroundRide(trip, now)) return;

            if (!trip.CanResume(area, position))
            { Recover("行程落点与目标不符，重新核对位置。"); return; }
            trip.Arrived = true;
            trip.FinishedAt = now;
            // Re-read the journal after the provider has released its movement lease.
            return;
        }

        if (!trip.OwnRide && !(ride.Diving && options.Mount && !ride.Transition) &&
            (ride.Mounted || ride.Flying || ride.Transition))
        {
            if (now - trip.FinishedAt > 1200) Recover("行程结束后仍在骑乘，未操作玩家的坐骑。");
            return;
        }
        if (trip.OwnRide && (ride.Mounted || ride.Flying || ride.Transition || ride.Pending))
        {
            if (!nav.FreeForInteraction(now)) { Recover("其他导航正在使用角色，未下马。"); return; }
            var landing = ride.Dismount(now);
            if (landing == TravelState.Blocked) { Recover(ride.Status); return; }
            if (landing != TravelState.Arrived) { Note(ride.Status); return; }
        }
        if (!trip.CanResume(area, position)) { Recover("落点已改变，重新核对当前位置。"); return; }
        Resume(now);
    }

    private bool GroundRide(Passage trip, long now)
    {
        if (!ReadyAfterStop(now)) return false;
        if (!trip.Riding && !trip.Walking && !ride.Mounted && !ride.Flying && !ride.Transition &&
            !ride.Pending && !ride.MayMount)
        {
            trip.ContinueOnFoot();
            Note("当前地点无法骑乘，改走地面路线。");
        }
        if (!trip.Riding && !trip.Walking && ride.Stable)
        {
            trip.Riding = true;
            ride.Reset();
            Note("已确认当前坐骑，继续本段路线。");
        }
        if (!trip.Riding && !trip.Walking)
        {
            if (!nav.FreeForInteraction(now)) { Recover("其他寻路正在运行，未发起骑乘。"); return false; }
            var mounted = ride.Mount(now);
            if (mounted == TravelState.Blocked)
            {
                if (ride.Mounted || ride.Flying || ride.InWater || ride.Transition || ride.Restricted ||
                    crystals.ConfirmPending || ferry.Occupied || Unsafe(false) != null)
                { Recover(ride.Status); return false; }
                ride.Reset();
                trip.ContinueOnFoot();
                Note("未能上马，保留任务并改走地面路线。");
                return false;
            }
            if (mounted != TravelState.Arrived) { Note(ride.Status); return false; }
            trip.Riding = true;
            Note("已确认骑乘，继续地面路径。");
        }
        var state = trip.CheckRide(now, ride.Mounted, ride.Stable, ride.Flying, ride.Transition);
        if (state == RideLeg.Wait)
        {
            Note("等待骑乘状态稳定，保留当前任务目标。");
            return false;
        }
        if (state == RideLeg.Flight || state == RideLeg.Walk && !trip.Walking)
        {
            if (nav.Running) nav.StopForInteraction(now);
            if (!ReadyAfterStop(now)) return false;
            if (selected == null || !run.Current(selected, reader.ReadProgress(selected)) ||
                identity.ContentId != journeyOwner || zone != trip.Target.Territory ||
                crystals.ConfirmPending || ferry.Occupied) return false;
            if (state == RideLeg.Flight)
            {
                if (!options.Flight || !options.Mount || !ride.MayFly)
                {
                    Note("当前无法确认飞行权限，落地后自动续接地面路线。");
                    return false;
                }
                if (!trip.RequestFlightOnce())
                {
                    Note("当前行程没有可用的飞行路线，落地后自动继续地面寻路。");
                    return false;
                }
                // This is the same live goal and the same territory. No
                // cross-zone journey, ticket or teleport may be resubmitted.
                if (TryLocalPath(trip.Target, now, false, true, false, false)) return false;
                if (!nav.Launch(trip.Target, true, FareMode.FreeOnly, true, true, false, now))
                {
                    Note("飞行导航暂不可用，落地后自动继续地面寻路。");
                    return false;
                }
                passage = new(Transport.Realm, journeyOwner, zone, trip.Target, now)
                    { PreferredFlight = true, SeenMount = true };
                Note("已从地面骑乘切换到飞行，MTR 继续前往同一目标并落地。");
                return false;
            }
            ride.Reset();
            trip.ContinueOnFoot();
            Note("已确认下马，继续步行至当前目标。");
        }
        if (run.Mode != RouteMode.Lead && (trip.NearInteraction(zone, position) || OnSearchGround(trip.Target)))
        {
            if (!nav.CanReleaseAtGoal(position, now)) { Recover("导航已取消、暂停或被接管，已让出控制。"); return false; }
            if (nav.Running) nav.StopForInteraction(now);
            return ReadyAfterStop(now);
        }
        var travel = MoveQuestGround(trip.Target, now);
        if (travel == TravelState.Blocked && nav.Exhausted && TryPathfinderFallback(trip.Target, now, false)) return false;
        if (travel == TravelState.Blocked && nav.Exhausted && TryTicket(trip.Target, now, false, failedWalk: true)) return false;
        if (travel == TravelState.Blocked) { RouteFailure(now, nav.Status, nav.Exhausted); return false; }
        if (travel == TravelState.Arrived) return true;
        Note(nav.Status);
        return false;
    }

    private void Resume(long now, bool progressChanged = false)
    {
        if (!run.Arrive(zone, now, progressChanged)) { Recover("正在重新核对任务和落点。"); return; }
        ResetInputs(keepDive: true);
        goals = [];
        context = "";
        Note($"已确认抵达 {zone}，换区不计任务进度，重新核对阶段和目标。");
        next = 0;
    }
}
