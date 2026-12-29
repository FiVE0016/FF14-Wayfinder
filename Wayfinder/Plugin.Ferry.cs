using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly IAddonLifecycle lifecycle;
    private readonly FerryWatch dockWatch = new();
    private long lastDockInput;
    private readonly Queue<FerryLeg> connections = new();
    private FerryLeg? connecting;
    private bool AllowFerry => options.FerryFallback && CurrentFares.Tickets;

    private void WatchDockWindows()
    {
        // MTR can acknowledge a dialog before the next 200 ms route poll.
        lifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnDockWindow);
        lifecycle.RegisterListener(AddonEvent.PostHide, "SelectYesno", OnDockWindow);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "SelectYesno", OnDockWindow);
        lifecycle.RegisterListener(AddonEvent.PostShow,
            new[] { "SelectYesno", "Talk", "SelectString", "SelectIconString", "SelectOk" }, OnDockWindow);
    }

    private void OnDockWindow(AddonEvent evt, AddonArgs args)
    {
        if (disposed || passage is not { Mode: Transport.Realm, CrossZone: true } trip ||
            trip.FerryUsed && !trip.FerryActive) return;
        if (evt is AddonEvent.PostHide or AddonEvent.PreFinalize)
        {
            if (trip.TicketWindow != 0 && trip.TicketWindow == args.Addon.Address)
                trip.TicketRetired = true;
            ferry.RetireWindow(args.Addon.Address);
            return;
        }
        if (ferry.Submitted)
        {
            ferry.WindowShown(args.AddonName, args.Addon.Address);
            return;
        }
        var current = client.TerritoryType;
        var area = current is > 0 and <= ushort.MaxValue ? (ushort)current : trip.LastArea;
        // A new SelectYesno while our route owns the actor can only be
        // adopted after MTR faults on that exact ticket. It still vetoes
        // starting a second interaction or taking the route away from MTR.
        var when = Environment.TickCount64;
        if (trip.TicketArea != area || when - trip.TicketShownAt > 3500) trip.TicketRetired = false;
        if (trip.TicketWindow != 0 && when - trip.TicketShownAt <= 3500 &&
            trip.TicketArea == area && trip.TicketWindow != args.Addon.Address) trip.TicketRetired = true;
        trip.TicketWindow = args.AddonName == "SelectYesno" ? args.Addon.Address : 0;
        trip.TicketShownAt = when;
        trip.TicketArea = area;
        dockWatch.Window(area, trip.FerryActive);
    }

    private void DeclineFerry(string reason)
    {
        dockWatch.Reject();
        if (options.Diagnostics) log.Information("[WAYFINDER] 渡船 · {Reason}，未抢占 MTR 行程。", reason);
    }

    private bool WatchFerry(Passage trip, long now)
    {
        if (!AllowFerry || !trip.CrossZone || trip.FerryUsed || dockWatch.Vetoed || zone != trip.LastArea) return false;
        if (!nav.TryBoarding(out var leg))
        {
            if (dockWatch.Leg != null) DeclineFerry("登船步骤已结束或无法核实");
            return false;
        }
        if (lastDockInput > 0 && now - lastDockInput < 1200 || !leg.AtSource(position) ||
            !ferry.ClearDock() || objects.LocalPlayer is not { IsDead: false, IsCasting: false } me)
        {
            DeclineFerry("检测到人工输入、交互或离开码头");
            return false;
        }
        if (ride.Transition || ride.Flying || ride.Pending)
        {
            if (dockWatch.Leg != null) DeclineFerry("观察期间骑乘状态变化");
            return false;
        }
        if (dockWatch.Leg == null)
        {
            if (!ferry.Inspect(leg, AllowFerry, out var dock) ||
                !dockWatch.Start(leg, dock, position, ride.Mounted, now))
                DeclineFerry("无法确认船员、票价或余额");
            else if (options.Diagnostics) log.Information(
                "[WAYFINDER] 渡船 · MTR 正在登船，航线 {Warp}，船员 {Npc}，目的地 {Destination}，原报价 {Gil} 金币。先观察 7.5 秒。",
                leg.Warp, leg.Npc, dock.Ticket.Destination, leg.Gil);
            return false;
        }
        if (dockWatch.Dock?.Player != me.EntityId || !FerryTransfer.Funds(leg, out var balance))
        {
            DeclineFerry("角色或资金状态变化");
            return false;
        }
        if (!dockWatch.Ready(leg, balance, position, ride.Mounted, now))
        {
            if (dockWatch.Vetoed) DeclineFerry("步骤、余额变化或观察中断");
            return false;
        }
        if (selected == null || !run.Current(selected, reader.ReadProgress(selected)) ||
            !ferry.Inspect(leg, AllowFerry, out var checkedDock) || !nav.TryBoarding(out var current) ||
            current != leg || !dockWatch.RequestStop(checkedDock))
        {
            DeclineFerry("停步前未能再次确认同一任务、航线和船员");
            return false;
        }
        nav.StopForInteraction(now);
        if (!nav.Stopping) { Recover("自有行程已改变，未接管船票。"); return true; }
        ActivateFerry(trip, now);
        Note("已在船员旁停留至少 7.5 秒，等待 MTR 释放本次行程，尚未购票。");
        return true;
    }

    private void ActivateFerry(Passage trip, long now)
    {
        connections.Clear();
        connecting = null;
        // A pending stop is not proof that MTR released the ticket.
        // Keep the guard until the empty dock and balance are rechecked.
        trip.MayCharge = dockWatch.Pending || ferry.Submitted;
        trip.FerryActive = trip.FerryUsed = true;
        trip.FerrySince = trip.AuditAt = now;
        ferry.Diagnostics = options.Diagnostics;
    }

    private bool BeginFerry(Passage trip, long now)
    {
        if (!AllowFerry || !trip.CrossZone || trip.FerryUsed || zone != trip.LastArea ||
            QuestInteraction.ManualInput() || !nav.TryFailure(out var report, out var message) ||
            !FerryPolicy.SameRoute(report, trip.Target.Territory, trip.Target.Position)) return false;
        var existing = message.EndsWith(" showed an unexpected confirmation prompt.", StringComparison.Ordinal);
        var observeOnly = false;
        if (existing)
        {
            if (trip.TicketWindow == 0 || trip.TicketArea == 0 || selected == null ||
                !run.Current(selected, reader.ReadProgress(selected)) || lastDockInput >= trip.TicketShownAt - 1200)
            { DeclineFerry("未匹配本程新弹出的船票、任务或检测到手动输入"); return false; }
            observeOnly = trip.TicketRetired ||
                !FerryPolicy.CanAdopt(trip.TicketWindow, trip.TicketArea, zone, trip.TicketShownAt, lastDockInput, now);
        }
        else if (dockWatch.Vetoed) return false;
        nav.Stop();
        ferry.Diagnostics = options.Diagnostics;
        if (!nav.AvailableForTransfer(now) ||
            !ferry.Begin(report, message, true, now, existing ? trip.TicketWindow : 0, trip.TicketArea, observeOnly))
        {
            if (existing) DeclineFerry("无法核实 MTR 失败报告、船员、原价、窗口或余额");
            return false;
        }
        ActivateFerry(trip, now);
        if (ferry.Current is { } first)
            foreach (var leg in FerryPolicy.Connections(report, first))
            {
                if (!ferry.TicketKnown(leg)) break;
                connections.Enqueue(leg);
            }
        trip.FerryPolling = existing;
        Note(ferry.Status);
        return true;
    }

    private void FollowFerry(Passage trip, long now)
    {
        if (now - trip.FerrySince > 90_000 || zone != trip.LastArea)
        { Recover("渡船等待超时或地图变化，重新核对落点。"); return; }
        if (connecting is { } connection)
        {
            var state = nav.CheckRoute(now, out var reason);
            if (state == TravelState.Moving) return;
            if (state != TravelState.Arrived) { Recover(reason); return; }
            nav.Stop();
            dockWatch.Reset();
            ferry.Reset();
            if (!AllowFerry || zone != connection.Territory || !nav.AvailableForTransfer(now) ||
                selected == null || !run.Current(selected, reader.ReadProgress(selected)) ||
                !ferry.Inspect(connection, true, out var connectionDock))
            { Recover("未能核实续程船员、报价或任务，不再付费。"); return; }
            connecting = null;
            trip.FerrySince = now;
            trip.FerryPolling = false;
            ferry.Take(connection, connectionDock, now);
            Note(ferry.Status);
            return;
        }
        if (dockWatch.Pending)
        {
            if (!ReadyAfterStop(now)) return;
            if (dockWatch.Leg is not { } leg || !nav.AvailableForTransfer(now) ||
                !ferry.Inspect(leg, AllowFerry, out var dock) || !dockWatch.Accept(dock))
            { Recover("停路后未能确认原船员、余额和交互状态，未购票。"); return; }
            trip.MayCharge = false;
            ferry.Take(leg, dock, now);
            Note(ferry.Status);
            return;
        }
        if (now - trip.FerrySince < 850) return;
        // A late arrival takes precedence over a second attempt at the dock.
        if (!trip.FerryPolling && !ferry.AtDestination(position))
        {
            if (crystals.ConfirmPending || flags[ConditionFlag.Occupied] ||
                flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
                flags[ConditionFlag.UsingChocoboTaxi] || flags[ConditionFlag.Casting] || gui.GameUiHidden)
            { Recover("已有其他交互或交通，未接管船票。"); return; }
            var distance = Vector3.Distance(position, ferry.BoardingPoint);
            if (!(distance <= 9f)) { Recover("已离开登船点，未追赶船员。"); return; }
            if (ride.Mounted || ride.Flying || ride.Transition || ride.Pending)
            {
                if (!trip.SeenMount || ride.Flying || !nav.AvailableForTransfer(now))
                { Recover("不满足安全下马条件，未操作坐骑。"); return; }
                var landing = ride.Dismount(now);
                if (landing == TravelState.Blocked) { Recover(ride.Status); return; }
                if (landing != TravelState.Arrived) { Note(ride.Status); return; }
            }
            trip.SeenMount = false;
            if (distance > 2.7f)
            {
                var moved = nav.Move(position, ferry.BoardingPoint, 2.7f, now);
                if (moved == TravelState.Blocked) Recover(nav.Status);
                else Note("正在步行靠近已核实的船员。");
                return;
            }
        }
        if (!trip.FerryPolling)
        {
            if (nav.Running) nav.StopForInteraction(now);
            trip.FerryPolling = true;
        }
        if (!ReadyAfterStop(now)) return;
        if (!nav.AvailableForTransfer(now)) { Recover("导航占用或状态未明，等待重新核对渡船。"); return; }
        // Poll can reset its internal state on failure. Keep the submission
        // evidence until the entire trip (including connections) is released.
        trip.MayCharge |= ferry.Submitted;
        var result = ferry.Poll(now);
        trip.MayCharge |= ferry.Submitted;
        if (result == TravelState.Blocked) { Recover(ferry.Status, uncertain: trip.MayCharge); return; }
        Note(ferry.Status);
        if (result != TravelState.Arrived) return;
        if (zone == trip.Target.Territory && connections.Count == 0) { Resume(now); return; }

        // This was an intermediate ferry. Retain the quest, prior route time
        // limit and visited zones. Do not repeat the original paid itinerary.
        if (selected == null || !run.Current(selected, reader.ReadProgress(selected)) || ride.Mounted || ride.Transition ||
            ride.Flying || crystals.ConfirmPending || flags[ConditionFlag.Occupied] ||
            flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent])
        { Recover("已过河，任务或角色尚未就绪，未重新付费。", uncertain: true); return; }
        if (connections.TryDequeue(out var connectionLeg))
        {
            var pier = new Objective(connectionLeg.Npc, 0, "续程船员", connectionLeg.Territory, connectionLeg.Source,
                GoalKind.Talk, 100, "原航线逐段报价");
            if (!AllowFerry || !nav.Launch(pier, false, FareMode.FreeOnly, options.Mount, options.Flight, false, now,
                    afterFerry: true))
            { Recover("未找到前往下一码头的免费路线。", uncertain: true); return; }
            trip.FerrySince = now;
            trip.FerryPolling = false;
            connecting = connectionLeg;
            Note($"已核实前一渡船落点，免费前往原行程下一船员 {connectionLeg.Npc}，下一程原报价 {connectionLeg.Gil} 金币。");
            return;
        }
        ferry.Reset();
        ride.Reset();
        trip.FerryActive = trip.FerryPolling = trip.SeenMount = false;
        trip.AuditAt = now;
        if (!nav.Launch(trip.Target, false, FareMode.FreeOnly, options.Mount, options.Flight, false, now,
                afterFerry: true))
        { Recover("已过河，但未找到可用的免费续程。", uncertain: true); return; }
        Note($"渡船落点已核实，从 {zone} 继续前往 {trip.Target.Territory}，续程不再使用付费交通。");
    }
}
