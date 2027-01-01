using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

internal sealed unsafe partial class ProcurementVendor(IDataManager data, IObjectTable objects, IGameGui gui,
    IClientState client, IPluginLog log) : IDisposable
{
    internal enum Result { Waiting, Submitted, Unavailable }
    internal string Status { get; private set; } = "";
    internal int SubmittedQuantity { get; private set; }

    private Offer active;
    private ulong actor;
    private long started, next, submitted;
    private int itemIndex, shownIndex;
    private bool disposed, confirmed;
    private readonly HashSet<int> menus = [];

    internal Result Tick(Offer offer, int quantity, uint maxUnitPrice, long now)
    {
        if (disposed) return Result.Unavailable;
        try
        {
            // Once a callback has left the client, only the caller's inventory
            // readback can authorize a new order, even if a window disappears.
            if (SubmittedQuantity != 0)
                return Pending(offer, quantity, maxUnitPrice, now);
            if (quantity <= 0 || offer.Price == 0 || offer.Price > maxUnitPrice || !Unlocked(offer))
                return Skip("当前数量、解锁条件或金币限价不允许购买。");
            if (active != default && active != offer) Stop();
            if (active == default)
            {
                active = offer;
                started = now;
            }
            if (client.TerritoryType != offer.Zone || now - started > 12_000)
                return Skip("未能在指定地点核实商人、菜单或在售商品。");
            if (now < next || gui.GameUiHidden) return Result.Waiting;
            next = now + 160;
            if (actor == 0) return Open(now);
            if (Find("SelectYesno") != null || Find("SelectOk") != null)
                return Skip("出现已有确认窗口，未提交购买。");
            var shop = Find("Shop");
            if (shop != null) return Buy(shop, quantity, maxUnitPrice, now);
            var icon = Find("SelectIconString");
            var text = Find("SelectString");
            if (icon != null && text != null) return Result.Waiting;
            if (icon != null || text != null) return Menu(icon != null ? icon : text, icon != null, now);
            var talk = Find("Talk");
            if (Ready(talk) && OwnsScene()) Advance(talk);
            return Result.Waiting;
        }
        catch (Exception error)
        {
            log.Warning(error, "[采购] 无法继续核对金币商店。");
            return SubmittedQuantity != 0 ? Result.Submitted : Skip("商店数据不可用。");
        }
    }

    private Result Open(long now)
    {
        if (objects.LocalPlayer is not { Address: not 0, IsDead: false, IsCasting: false } player ||
            Find("Shop") != null || Find("SelectString") != null || Find("SelectIconString") != null ||
            Find("Talk") != null || Find("SelectYesno") != null || Find("SelectOk") != null)
            return Wait("等待商店交互空闲。");
        var service = TargetSystem.Instance();
        var fw = EventFramework.Instance();
        if (service == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null || fw == null)
            return Skip("商人交互接口暂不可用。");
        foreach (var o in objects)
        {
            if (o.ObjectKind != ObjectKind.EventNpc || o.BaseId != active.Npc || !o.IsTargetable ||
                o.Address == 0 || o.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                !(Vector3.DistanceSquared(o.Position, active.Position) <= 36) ||
                !(Vector3.DistanceSquared(player.Position, o.Position) <= 36)) continue;
            var native = (GameObject*)o.Address;
            if (native->GetGameObjectId().Id != o.GameObjectId ||
                (EventFramework.MemberFunctionPointers.CheckInteractRange != null
                    ? !fw->CheckInteractRange((GameObject*)player.Address, native, 1, false)
                    : Vector3.DistanceSquared(player.Position, o.Position) > 3.5f * 3.5f)) continue;
            actor = o.GameObjectId;
            next = now + 350;
            service->InteractWithObject(native, false);
            Note("打开金币商店", $"商人 {active.Npc} 商店 {active.Shop} 物品 {active.Item}");
            return Wait($"正在向{active.Name}查询商品。");
        }
        return now - started >= 2200 ? Skip("实际落点附近没有可交互的指定商人。") : Wait("等待商人出现。");
    }

    private Result Buy(AtkUnitBase* shop, int quantity, uint limit, long now)
    {
        if (!Ready(shop)) return Wait("正在等待商店加载。");
        var h = Handler(shop);
        if (h == null || h->ItemsCount <= 0 || h->VisibleItemsCount <= 0 || h->NeedSorting)
            return Wait("等待核实当前商店及商品列表。");
        if (h->Info.EventId.Id != active.Shop) return Skip("实际商店和所选报价不符。");
        if (h->IsTradingWithRetainer || h->BuybackTabActive || h->StartingSell || h->StartingBuy ||
            h->WaitingForSellConfirm || h->WaitingForTransactionToFinish)
            return Wait("等待商店完成上一笔交易。");
        if (!Match(h, out var visible, out var actual))
            return Skip("当前商店没有唯一匹配的普通品质商品和单价。");
        ref var row = ref h->Items[actual];
        if (row.StackSize <= 0 || row.IsUnique && row.NumOwned > 0)
            return Skip("当前角色无法再持有该商品。");
        var count = Math.Min(Math.Min(quantity, 99), row.IsUnique ? 1 : row.StackSize);
        if (active.Price > limit || count < 1 || !Affordable(count)) return Skip("本次购买超过限价或可用金币。");
        var list = ((AddonShop*)shop)->BuyList;
        if (list == null || list->GetItemCount() <= visible) return Wait("等待商店可见商品行载入。");
        if (list->GetItemDisabledState(visible)) return Skip("商人暂不出售该商品。");

        // Shop expects the visible row after sorting, not the sheet subrow or
        // the index in the handler's backing array. Arm the receipt first.
        AtkValue* args = stackalloc AtkValue[3];
        args[0] = new() { Type = AtkValueType.Int, Int = 0 };
        args[1] = new() { Type = AtkValueType.Int, Int = visible };
        args[2] = new() { Type = AtkValueType.Int, Int = count };
        shownIndex = visible;
        itemIndex = actual;
        SubmittedQuantity = count;
        submitted = now;
        shop->FireCallback(3, args, true);
        Note("提交金币商店购买", $"商店 {active.Shop} 物品 {active.Item} 单价 {active.Price} 数量 {count}");
        return Wait($"已请求购买 {count} 件，单价 {active.Price} 金币，等待商店响应。");
    }

    private bool Affordable(int count)
    {
        var bag = InventoryManager.Instance();
        return bag != null && InventoryManager.MemberFunctionPointers.GetGil != null &&
            bag->GetGil() >= (ulong)active.Price * (uint)count;
    }

    private bool Match(ShopEventHandler* handler, out int visible, out int actual)
    {
        visible = actual = -1;
        if (handler->Info.EventId.Id != active.Shop || handler->ItemsCount <= 0 ||
            handler->ItemsCount > handler->Items.Length || handler->VisibleItemsCount <= 0 ||
            handler->VisibleItemsCount > handler->VisibleItems.Length || handler->BuybackTabActive) return false;
        for (var i = 0; i < handler->VisibleItemsCount; ++i)
        {
            var index = handler->VisibleItems[i];
            if ((uint)index >= (uint)handler->ItemsCount) return false;
            ref var row = ref handler->Items[index];
            if (row.ItemId != active.Item || row.IsHQ) continue;
            if (visible != -1 || row.PriceBuy <= 0 || row.PriceBuy != active.Price) return false;
            visible = i;
            actual = index;
        }
        return visible >= 0;
    }

    private Result Wait(string reason) { Status = reason; return Result.Waiting; }

    private Result Skip(string reason)
    {
        Status = reason;
        Note("金币商店不可用", $"商店 {active.Shop} 物品 {active.Item} {reason}", true);
        Stop();
        return Result.Unavailable;
    }

    private void Note(string action, string detail, bool fault = false)
    {
        log.Information("[采购] {Operation} {Detail}", action, detail);
#if JOURNAL
        WayJournal.Note(action, detail, fault);
#endif
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        Stop();
    }
}
