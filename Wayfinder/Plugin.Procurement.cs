using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using LocalToolkit;
using Lumina.Excel.Sheets;
using Line = Wayfinder.DeliveryRequirements.Line;
using Quote = Wayfinder.ProcurementPolicy.Quote;
using Board = Wayfinder.ProcurementMarket.Board;
using Offer = Wayfinder.ProcurementVendor.Offer;

namespace Wayfinder;

public sealed partial class Plugin
{
    private sealed record Purchase(Line Need, Quote Quote, Offer Shop);
    private sealed class Procurement(QuestEntry quest, ulong stamp, uint job, uint home, ulong character)
    {
        internal readonly QuestEntry Quest = quest;
        internal readonly ulong Stamp = stamp, Character = character;
        internal readonly uint Job = job, Home = home;
        internal readonly CancellationTokenSource Cancel = new();
        internal readonly Dictionary<uint, Task<Quote[]?>> Prices = [];
        internal readonly HashSet<Offer> Shops = [];
        internal readonly HashSet<Board> Boards = [];
        internal readonly HashSet<(uint Item, Quote Lot)> Rejected = [];
        internal readonly HashSet<uint> Unreachable = [];
        internal Purchase? Order;
        internal Board? Board;
        internal uint Visiting, BeforeGil;
        internal long Next, Submitted, Deadline, VisitDeadline, Settle;
        internal int Amount, Failures, Returns;
        internal bool Returning, Finished;
        internal bool CrystalVisit, MenuOpen, WorldBackup, TriedWorldPathfinder, WorldSubmitted;
        internal uint Hub;
        internal DepartureSweep? Departure;
        internal string Reason = "";
    }

    private Procurement? procurement;
    private readonly ISeStringEvaluator visitEvaluator;
    private WorldVisitMenu? visitMenu;
    private ProcurementVendor? vendor;
    private ProcurementMarket? market;
    private HttpClient? quoteClient;

    private void PurchaseNote(string text, bool fault = false)
    {
        Note(text);
#if JOURNAL
        WayJournal.Note("交付品采购", $"任务 {chosen} {text}", fault);
#endif
    }

    private void EndProcurement()
    {
        if (procurement is not { } p) return;
        procurement = null;
        p.Cancel.Cancel();
        p.Cancel.Dispose();
        visitMenu?.Reset();
        if (nav.Running) nav.Stop();
        CloseStore();
    }

    private void CloseStore()
    {
        vendor?.Stop();
        market?.Close();
    }

    private void DeferDelivery(long now, string reason)
    {
        PurchaseNote(reason, true);
        if (BatchActive) FinishBatchItem(now, false, reason, skipRetry: true);
        else Stop(reason);
    }

    private bool CheckDelivery(QuestEntry quest, ulong stamp, long now)
    {
        if (run.State != Journey.Planning || run.Mode != RouteMode.Continuous || !options.HandIn ||
            !run.Current(quest, stamp) || run.ReceiptPending || run.HandInAlreadySent || run.WaitingToReopen(now) ||
            nav.Running || dialog.Active || dialog.InEvent || dialog.RecoveryWindow || objects.LocalPlayer is not { } player)
            return false;
        var job = player.ClassJob.RowId;
        var need = DeliveryRequirements.Read(data, quest, job);
        if (need is not { Reliable: true, JobKnown: true } || need.Items.Length == 0 ||
            goals.Length != 0 && !goals.Any(g => g.DataId == need.Recipient) &&
            (quest.Sequence != byte.MaxValue || goals.Any(g => g.Kind == GoalKind.Fight || g.EventItemId != 0)))
            return false;
        if (need.JobAllowed && need.Items.All(l => l.Missing == 0)) return false;
        if (!need.JobAllowed || !options.CanPurchase)
        {
            if (AvoidRebill || UnsettledTravel) return false;
            DeferDelivery(now, !need.JobAllowed ? $"当前职业 {job} 不满足交付条件，保留任务。" :
                $"缺少交付品，自动采购未开启，保留任务。{need.Reason}");
            return true;
        }
        if (identity.ContentId == 0 || identity.ContentId != ExecutionOwner || identity.CurrentWorld.RowId == 0 ||
            AvoidRebill || UnsettledTravel ||
            client.IsPvP || context.Length != 0) return false;
        procurement = new(quest, stamp, job, identity.CurrentWorld.RowId, identity.ContentId) { Deadline = now + 30000 };
        vendor ??= new(data, objects, gui, client, log);
        market ??= new(data, objects, gui);
        PurchaseNote($"正在核价，含税单价上限 {options.DeliveryPriceCap} 金币。{need.Reason}");
        return true;
    }

    private void TickProcurement(long now)
    {
        var p = procurement!;
        if (now < p.Next) return;
        p.Next = now + 160;
        try
        {
            if (!run.Active || run.QuestId != p.Quest.Id || chosen != p.Quest.Id || flags[ConditionFlag.LoggingOut] ||
                identity.ContentId != 0 && p.Character != identity.ContentId || p.Character != ExecutionOwner)
            {
                Stop("采购所属角色或任务已改变，已取消剩余操作。");
                return;
            }
            if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                !client.IsLoggedIn || identity.ContentId == 0 || identity.CurrentWorld.RowId == 0 ||
                client.TerritoryType is 0 or > ushort.MaxValue || objects.LocalPlayer is not { } player) return;
            owner = player.EntityId;
            position = player.Position;
            zone = (ushort)client.TerritoryType;
#if JOURNAL
            WayJournal.Frame(now, zone, position, run.State, run.Locked);
#endif
            if (nav.ManualMovement)
            {
                if (nav.Running) nav.Stop();
                p.Next = now + 1000;
                return;
            }
            if (p.Visiting != 0) { VisitForPurchase(p, p.Visiting, now); return; }
            if (fight != null || flags[ConditionFlag.InCombat])
            {
                if (UpdateCombat(now) || flags[ConditionFlag.InCombat] || recovery.Pending) return;
            }
            if (player.IsDead || player.IsCasting || client.IsPvP || InMovie || gui.GameUiHidden ||
                flags[ConditionFlag.BoundByDuty] ||
                flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
                now < typingUntil || dialog.ReadInput() != QuestInteraction.InputState.Clear ||
                p.Submitted == 0 && !nav.Pathfinder.Active && nav.Pathfinder.Busy) return;
            if (p.Returning) { FinishShopping(p, now); return; }
            if (!options.CanPurchase || player.ClassJob.RowId != p.Job)
            {
                ReturnFromStore(p, now, "职业或采购设置已改变，已取消剩余采购。");
                return;
            }
            var progress = reader.ReadProgress(p.Quest);
            if (progress == 0 && now < p.Deadline && !reader.Completed(p.Quest.Id)) return;
            if (progress != p.Stamp)
            {
                ReturnFromStore(p, now, "任务记录有变化，回到原任务核对进度。", resume: true);
                return;
            }
            var need = DeliveryRequirements.Read(data, p.Quest, p.Job);
            if (need is not { Reliable: true, JobKnown: true, JobAllowed: true })
            {
                if (now > p.Deadline || p.Submitted != 0 && now - p.Submitted >= 15000)
                    ReturnFromStore(p, now, "无法复核任务交付条件，保留任务。");
                return;
            }
            if (p.Order is { } order && p.Submitted != 0)
            {
                ReadPurchase(p, order, need, now);
                return;
            }
            if (need.Items.All(l => l.Missing == 0))
            {
                ReturnFromStore(p, now, "交付品已齐，重新核对任务并前往交付。", resume: true);
                return;
            }
            if (now > p.Deadline)
            {
                if (p.Order == null) ReturnFromStore(p, now, "未能及时核实报价，保留任务。");
                else if (p.CrystalVisit && p.Order.Quote.World != 0) VisitFailed(p, p.Order.Quote.World, now);
                else RejectSource(p, now, "未能抵达采购地点。", route: true);
                return;
            }
            if (p.Order == null) { CompareSources(p, need, now); return; }
            var live = need.Items.SingleOrDefault(l => l.ItemId == p.Order.Need.ItemId);
            if (live != p.Order.Need || !p.Order.Quote.Within(live.Missing, options.DeliveryPriceCap, live.HqOnly))
            {
                ResetOrder(p, now);
                PurchaseNote("交付缺口或单价上限变化，重新核价。");
                return;
            }
            BuyAtSource(p, p.Order, now);
        }
        catch (Exception error)
        {
            log.Warning(error, "[WAYFINDER] 采购复核失败，未自动重发交易。");
            EndProcurement();
            if (zone != 0) run.ReturnFromShopping(zone, now);
            DeferDelivery(now, "采购状态无法核实，保留任务，不重复提交。");
        }
    }

    private bool VisitAllowed => options.CrossZones && !PartyTravel && !AvoidRebill;

    private bool EligibleWorld(uint origin, uint candidate)
    {
        var worlds = data.GetExcelSheet<World>();
        return worlds.GetRowOrDefault(origin) is { } source && worlds.GetRowOrDefault(candidate) is { } dest &&
            ProcurementPolicy.InScope(origin, candidate, source.DataCenter.RowId, dest.DataCenter.RowId,
                dest.DataCenter.ValueNullable?.Region.RowId ?? 0, options.IncludeOtherDistricts);
    }

    private void CompareSources(Procurement p, DeliveryRequirements need, long now)
    {
        var worlds = data.GetExcelSheet<World>();
        var here = identity.CurrentWorld.RowId;
        var visit = VisitAllowed;
        var availability = new Dictionary<uint, bool>();
        bool Available(uint world)
        {
            if (availability.TryGetValue(world, out var value)) return value;
            return availability[world] = (world == here || visit && !p.Unreachable.Contains(world)) &&
                EligibleWorld(p.Home, world);
        }
        Purchase? first = null;
        long cost = 0;
        foreach (var line in need.Items.Where(l => l.Missing > 0))
        {
            if (line.CanBuy && !p.Prices.ContainsKey(line.ItemId))
            {
                quoteClient ??= new() { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2_000_000 };
                if (quoteClient.DefaultRequestHeaders.UserAgent.Count == 0)
                    quoteClient.DefaultRequestHeaders.UserAgent.TryParseAdd("Wayfinder/1.0");
                p.Prices[line.ItemId] = ProcurementPolicy.Fetch(quoteClient, line.ItemId, p.Cancel.Token);
            }
            if (!vendor!.TryOffers(line.ItemId, out var shops)) return;
            Quote[] offers = [];
            if (p.Prices.TryGetValue(line.ItemId, out var lookup))
            {
                if (!lookup.IsCompleted) return;
                if (lookup.Result is not { } rows)
                {
                    ReturnFromStore(p, now, $"未能取得{line.Name}的市场报价，暂放任务。");
                    return;
                }
                offers = rows.Where(q => Available(q.World) && !p.Rejected.Contains((line.ItemId, q))).ToArray();
            }
            var seller = shops.Where(v => !p.Shops.Contains(v) && (v.Zone == zone || options.CrossZones))
                .OrderBy(v => v.Price).ThenByDescending(v => v.Zone == zone)
                .ThenBy(v => v.Zone == zone ? Vector3.DistanceSquared(position, v.Position) : 0).FirstOrDefault();
            var plan = ProcurementPolicy.ForQuality(line.Missing, line.PurchaseHq, line.SameQuality,
                options.DeliveryPriceCap, seller.Price, offers, here);
            if (plan == null)
            {
                var over = ProcurementPolicy.ForQuality(line.Missing, line.PurchaseHq, line.SameQuality,
                    999_999_999, seller.Price, offers, here) != null;
                ReturnFromStore(p, now, $"{line.Name}缺 {line.Missing} 件，" +
                    (over ? $"含税单价超过 {options.DeliveryPriceCap} 金币上限。" : "没有可达且数量、品质匹配的货源。") +
                    "暂放任务，保留游戏进度。");
                return;
            }
            cost += plan.Value.Cost;
            var lot = plan.Value.First;
            if (first == null || first.Quote.World == 0 && lot.World != 0) first = new(line, lot, seller);
        }
        if (first == null || TravelGil() is not uint money || money < cost)
        {
            ReturnFromStore(p, now, $"补齐缺口预计 {cost} 金币，可用金币不足或无法确认，暂放任务。");
            return;
        }
        p.Order = first;
        p.Deadline = now + 240000;
        var where = first.Quote.World == 0 ? $"金币商店 {first.Shop.Name}" :
            $"{worlds.GetRow(first.Quote.World).Name}市场";
        PurchaseNote($"{first.Need.Name} 缺 {first.Need.Missing} 件，选择{where}，" +
            $"本组 {first.Quote.Quantity} 件共 {first.Quote.Total} 金币，全部缺口预计 {cost} 金币。");
    }
}
