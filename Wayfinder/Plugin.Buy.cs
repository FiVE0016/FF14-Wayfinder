using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using LocalToolkit;
using World = Lumina.Excel.Sheets.World;
using Board = Wayfinder.ProcurementMarket.Board;

namespace Wayfinder;

public sealed partial class Plugin
{
    private void BuyAtSource(Procurement p, Purchase order, long now)
    {
        var q = order.Quote;
        var line = order.Need;
        if (q.World != 0 && identity.CurrentWorld.RowId != q.World)
        {
            VisitForPurchase(p, q.World, now);
            return;
        }
        if (q.World != 0 && p.Board == null)
        {
            p.Board = market!.Nearest(zone, position, options.CrossZones, p.Boards);
            if (p.Board == null) { RejectSource(p, now, "未找到可用市场布告板。"); return; }
        }
        var target = p.Board is Board b
            ? new Objective(b.Id, 0, "市场布告板", b.Zone, b.Point, GoalKind.Visit, 100, "采购地点", true)
            : new Objective(order.Shop.Npc, 0, order.Shop.Name, order.Shop.Zone, order.Shop.Position,
                GoalKind.Visit, 100, "采购地点", true);
        if (zone != target.Territory || Vector3.DistanceSquared(position, target.Position) > 3.25f * 3.25f ||
            ride.Flying)
        {
            // Run the normal travel pipeline. A purchase destination is never
            // forwarded to the quest dialogue or treated as quest progress.
            run.ShoppingLeg(target);
            Travel(target, now);
            return;
        }
        if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
        if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now) || ride.Transition) return;
        if (ride.Mounted || ride.Pending)
        {
            if (ride.Dismount(now) == TravelState.Blocked) RejectSource(p, now, ride.Status, route: true);
            return;
        }
        if (run.State == Journey.Travelling) run.ReturnFromShopping(zone, now);
        if (TravelGil() is not uint money || q.Total > money)
        {
            ReturnFromStore(p, now, "现场复核时金币不足，保留任务。");
            return;
        }
        p.BeforeGil = money;
        if (p.Board is { } board)
        {
            var result = market!.Tick(board, line.ItemId, q, line.Missing, line.HqOnly,
                options.DeliveryPriceCap, money, now);
            if (result == false) { RejectSource(p, now, market.Status); return; }
            if (result == null) { Note(market.Status); return; }
            p.Amount = q.Quantity;
            p.Submitted = now;
            PurchaseNote(market.Status);
        }
        else
        {
            var result = vendor!.Tick(order.Shop, q.Quantity, (uint)options.DeliveryPriceCap, now);
            if (result == ProcurementVendor.Result.Unavailable) { RejectSource(p, now, vendor.Status); return; }
            if (vendor.SubmittedQuantity == 0) { Note(vendor.Status); return; }
            p.Amount = vendor.SubmittedQuantity;
            p.Submitted = now;
            PurchaseNote(vendor.Status);
        }
    }

    private void ReadPurchase(Procurement p, Purchase order, DeliveryRequirements need, long now)
    {
        var line = need.Items.SingleOrDefault(l => l.ItemId == order.Need.ItemId);
        if (line != null && line.Owned >= order.Need.Owned + p.Amount)
        {
            var spent = TravelGil() is uint money && p.BeforeGil >= money
                ? $"，金币减少 {p.BeforeGil - money}" : "";
            PurchaseNote($"已回读{line.Name} {order.Need.Owned} → {line.Owned}，需求 {line.Required}{spent}。");
            // A public feed may still show the consumed listing. Never
            // initiate a second purchase merely because it is still cached.
            if (order.Quote.World != 0 && p.Prices.TryGetValue(line.ItemId, out var lookup) &&
                lookup.IsCompletedSuccessfully && lookup.Result is { } lots)
            {
                var copy = lots.ToList();
                copy.Remove(order.Quote);
                p.Prices[line.ItemId] = Task.FromResult<ProcurementPolicy.Quote[]?>(copy.ToArray());
            }
            ResetOrder(p, now);
            p.Failures = 0;
            return;
        }
        if (now - p.Submitted >= 15000)
        {
            ReturnFromStore(p, now, "未收到完整购买回执，本轮不再购买，保留任务。");
            return;
        }
        // Some native gil shops present a second confirmation. Tick only
        // the same active transaction and never re-open or submit a new one.
        if (order.Quote.World == 0 && line == order.Need && vendor!.SubmittedQuantity == p.Amount &&
            order.Shop.Price <= options.DeliveryPriceCap && zone == order.Shop.Zone)
            vendor.Tick(order.Shop, order.Quote.Quantity, (uint)options.DeliveryPriceCap, now);
    }

    private void ResetOrder(Procurement p, long now)
    {
        ResetVisit(p);
        CloseStore();
        ResetInputs();
        run.ReturnFromShopping(zone, now);
        p.Order = null;
        p.Board = null;
        p.Submitted = 0;
        p.Amount = 0;
        p.Next = now + 750;
        p.Deadline = now + 30000;
    }

    private void RejectSource(Procurement p, long now, string reason, bool route = false)
    {
        if (p.Order is not { } order || p.Submitted != 0 || ++p.Failures > 8)
        {
            ReturnFromStore(p, now, $"暂放采购，{reason}");
            return;
        }
        if (order.Quote.World == 0) p.Shops.Add(order.Shop);
        else if (route && p.Board is { } board) p.Boards.Add(board);
        else
        {
            p.Rejected.Add((order.Need.ItemId, order.Quote));
            p.Prices.Remove(order.Need.ItemId);
        }
        PurchaseNote($"排除本次货源，{reason}重新比较剩余报价。", true);
        ResetOrder(p, now);
    }

    private void ReturnFromStore(Procurement p, long now, string reason, bool resume = false)
    {
        p.Returning = true;
        p.Finished = resume;
        p.Reason = reason;
        PurchaseNote(reason, !resume);
        ResetOrder(p, now);
        p.Deadline = now + 240000;
    }

    private void FinishShopping(Procurement p, long now)
    {
        if (identity.CurrentWorld.RowId != p.Home)
        {
            VisitForPurchase(p, p.Home, now);
            return;
        }
        EndProcurement();
        run.ReturnFromShopping(zone, now);
        if (!p.Finished) { DeferDelivery(now, p.Reason); return; }
        goals = [];
        Recheck(now, p.Reason);
    }

    private void VisitForPurchase(Procurement p, uint dest, long now)
    {
        var current = identity.CurrentWorld.RowId;
        if (p.Visiting != 0)
        {
            if (p.MenuOpen)
            {
                var native = visitMenu!.Poll(now);
                p.WorldSubmitted |= native == WorldVisitMenuState.Submitted;
                if (native is WorldVisitMenuState.Waiting or WorldVisitMenuState.Submitted)
                {
                    Note(visitMenu.Status);
                    return;
                }
                if (native == WorldVisitMenuState.Blocked) PurchaseNote(visitMenu.Status, true);
            }
            else
            {
                var state = nav.Pathfinder.Poll();
                if (QueuedForWorld()) { p.VisitDeadline = now + 90000; p.Settle = 0; return; }
                if (state is PathfinderResult.Running or PathfinderResult.Busy && now < p.VisitDeadline) return;
                if (nav.Pathfinder.Active) nav.Pathfinder.Stop();
            }
            if (QueuedForWorld() || gui.GameUiHidden || objects.LocalPlayer is { IsCasting: true }) return;
            // Map and server changes are separate client events. Re-read the
            // actual world after loading, regardless of the reported result.
            if (current != dest && p.Settle == 0) p.Settle = now + 5000;
            if (current != dest && now < p.Settle) return;
            p.Visiting = 0;
            p.Settle = 0;
            run.ReturnFromShopping(zone, now);
            if (current == dest)
            {
                ResetVisit(p);
                p.Next = now + 1000;
                p.Deadline = now + 240000;
                PurchaseNote($"已确认抵达服务器 {dest}，重新核对交付品。");
                return;
            }
            VisitFailed(p, dest, now);
            return;
        }
        if (current == dest) return;
        // Poll our own active visit above. Only a new departure yields to another lease.
        if (QueuedForWorld() || ride.Transition || nav.Pathfinder.Busy) return;
        if (now >= p.Deadline) { VisitFailed(p, dest, now); return; }
        if (!VisitAllowed || !EligibleWorld(p.Home, dest) || !EligibleWorld(p.Home, current))
        {
            VisitFailed(p, dest, now);
            return;
        }
        // Keep a started crystal route, including the last few steps. Only a
        // failed native attempt or unavailable SPARROW can delegate the visit.
        if (!p.WorldBackup && (p.CrystalVisit || !CurrentFares.Tickets || !nav.CanUsePathfinder(now, false)))
        {
            p.CrystalVisit = true;
            VisitByCrystal(p, dest, now);
            return;
        }
        if (!ReadyAfterStop(now) || nav.Running || !nav.FreeForInteraction(now) || crystals.ConfirmPending) return;
        if (!CurrentFares.Tickets || p.WorldSubmitted || !nav.Pathfinder.Ready)
        { VisitFailed(p, dest, now); return; }
        var result = nav.Pathfinder.GoToWorld(dest);
        if (result == PathfinderResult.Busy) return;
        p.TriedWorldPathfinder = true;
        if (result != PathfinderResult.Running)
        {
            if (p.WorldBackup) VisitFailed(p, dest, now);
            else p.CrystalVisit = true;
            return;
        }
        p.WorldSubmitted = true;
        p.Visiting = dest;
        p.VisitDeadline = now + 240000;
        PurchaseNote($"探路者已受理{(p.Returning ? "返回出发服" : "跨服采购")}，服务器 {current} → {dest}。");
    }

    private static unsafe bool QueuedForWorld()
    {
        var agent = AgentWorldTravel.Instance();
        return agent == null || agent->IsInQueue;
    }

    private void ResetVisit(Procurement p)
    {
        p.Hub = p.Visiting = 0;
        p.MenuOpen = p.CrystalVisit = false;
        p.WorldBackup = p.TriedWorldPathfinder = p.WorldSubmitted = false;
        p.Departure = null;
        p.Settle = 0;
        visitMenu?.Reset();
    }

    private void VisitByCrystal(Procurement p, uint dest, long now)
    {
        visitMenu ??= new(gui, objects, identity, client, flags, data, visitEvaluator,
            WorldVisitCatalog.Build(data.GetExcelSheet<World>()).Select(w => w.Name).ToHashSet(StringComparer.Ordinal));
        if (p.Hub == 0) p.Hub = zone switch { 130 or 131 => 9u, 132 or 133 => 2u, _ => 8u };
        var hub = p.Hub;
        if (!visitMenu.InRange(hub) || ride.Flying)
        {
            if (!visitMenu.TryHub(hub, out var point) && !visitMenu.TryHubPoint(hub, out point))
            { VisitFailed(p, dest, now); return; }
            var target = new Objective(hub, 0, "跨界传送大水晶", (ushort)WorldVisitMenu.Territory(hub),
                point, GoalKind.Visit, 100, "跨服采购", true);
            run.ShoppingLeg(target);
            Travel(target, now);
            return;
        }
        if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
        if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now)) return;
        if (ride.Mounted || ride.Pending)
        {
            if (ride.Dismount(now) == TravelState.Blocked) VisitFailed(p, dest, now);
            return;
        }
        if (options.CloseTaskWindows)
        {
            p.Departure ??= new(now);
            var ready = visitMenu.Prepare(p.Departure, hub, false, now);
            if (ready == DepartureStep.Waiting) return;
            if (ready == DepartureStep.Stopped) { VisitFailed(p, dest, now); return; }
        }
        if (!visitMenu.Begin(hub, dest, now, p.Departure?.Page ?? CrystalPage.None))
        {
            PurchaseNote(visitMenu.Status, true);
            VisitFailed(p, dest, now);
            return;
        }
        p.MenuOpen = true;
        p.Visiting = dest;
        PurchaseNote($"正在从大水晶核对跨界传送列表，目标服务器 {dest}。");
    }

    private void VisitFailed(Procurement p, uint dest, long now)
    {
        if (ProcurementPolicy.AllowVisitBackup(p.CrystalVisit, CurrentFares.Tickets,
                p.TriedWorldPathfinder, p.WorldSubmitted, QueuedForWorld(), UnsettledTravel || crystals.ConfirmPending) &&
            VisitAllowed && EligibleWorld(p.Home, dest) && nav.Pathfinder.Ready)
        {
            ResetVisit(p);
            ResetInputs();
            run.ReturnFromShopping(zone, now);
            p.WorldBackup = true;
            p.Deadline = now + 240000;
            p.Next = now + 500;
            PurchaseNote("主城大水晶路线未能完成，未提交跨服，复核后改用探路者。");
            return;
        }
        ResetVisit(p);
        ResetInputs();
        run.ReturnFromShopping(zone, now);
        if (!p.Returning)
        {
            p.Unreachable.Add(dest);
            RejectSource(p, now, "未确认抵达挂牌服务器。");
            return;
        }
        if (++p.Returns < 3)
        {
            p.Next = now + 5000;
            p.Deadline = now + 240000;
            PurchaseNote("未确认返回出发服，等待跨服状态刷新后重试。", true);
            return;
        }
        Stop($"未能返回出发服 {p.Home}，保留任务和背包物品。");
    }
}
