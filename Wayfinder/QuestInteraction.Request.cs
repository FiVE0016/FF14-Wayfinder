using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

internal sealed unsafe partial class QuestInteraction
{
    // Keep only identity and timing across frames. Re-read the inventory, event and menu each time.
    private (ushort Window, int Slot, uint Item, long Next, bool Opened) fill;
    private long fillSince;
    private bool cancellingEmpty;

    internal static bool EmptyRequestRetry(bool owned, bool sent, bool menu, long elapsed, ReadOnlySpan<RequestSlot> slots)
    {
        if (!owned || sent || menu || elapsed < 9000 || slots.Length is < 1 or > 5) return false;
        foreach (var slot in slots)
            if (slot.Placed != 0 || slot.Item is 0 or >= 1000000 || slot.Quantity <= 0) return false;
        return true;
    }

    internal readonly record struct RequestSlot(uint Item, int Quantity, uint Placed, bool Special);

    internal static int NextKeySlot(ReadOnlySpan<RequestSlot> slots)
    {
        if (slots.Length is < 1 or > 5) return -1;
        var next = -1;
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (slot.Placed != 0)
            {
                if (slot.Placed != slot.Item) return -1;
                continue;
            }
            if (slot.Special || slot.Item is < 2000000 or >= 3000000 || slot.Quantity <= 0) return -1;
            if (next < 0) next = i;
        }
        return next;
    }

    internal static bool MatchingChoice(int slot, uint item, int selected, int choices, uint offered,
        ushort request, ushort parent) =>
        request != 0 && (parent == 0 || parent == request) && slot is >= 0 and < 5 && selected == slot &&
        choices == 1 && item is >= 2000000 and < 3000000 && offered == item;

    internal enum RequestProof { None, Event, TalkAndItems, QuestItems, DeliveryList }
    internal enum RequestStep { Wait, Fill, Submit }
    internal readonly record struct Need(uint Item, int Quantity, uint Quest, bool Hq = false, bool Special = false);
    internal readonly record struct RequestPlan(RequestProof Proof, int Count)
    {
        internal RequestStep Step(bool enabled, bool sent) =>
            sent || Proof == RequestProof.None ? RequestStep.Wait : enabled ? RequestStep.Submit : RequestStep.Fill;
    }

    // The two event slots need not contain the quest ID after Talk switches to Request.
    // In that case the live request must consist entirely of this quest's key items.
    // The number of requested slots is independent of the quantity in each slot.
    internal static RequestPlan MatchRequest(uint quest, uint first, uint second, int entries,
        ReadOnlySpan<Need> needs, bool actorConflict, bool confirmedTalk)
    {
        if (quest is <= 0x10000 or > 0x1FFFF || DifferentQuest(quest, first) || DifferentQuest(quest, second))
            return default;
        var count = entries is >= 1 and <= 5 ? entries : needs.Length;
        if (count is < 1 or > 5 || needs.Length != 0 && needs.Length != count) return default;
        var linked = needs.Length == count;
        foreach (var need in needs)
        {
            if (need.Quest != 0 && need.Quest != quest) return default;
            linked &= need.Item is >= 2000000 and < 3000000 && need.Quantity > 0 && need.Quest == quest;
        }
        if (OwnsRequest(quest, first, second, count)) return new(RequestProof.Event, count);
        if (!linked || actorConflict) return default;
        return new(confirmedTalk ? RequestProof.TalkAndItems : RequestProof.QuestItems, count);
    }

    private int? requestSnapshot;
    private bool filledAfterReturn;

    // The script uses one total per item, but Request can show several equal
    // slots. Compare all slots, including HQ, before opening any picker.
    internal static bool DeliveryList(DeliveryRequirements expected, uint recipient, ReadOnlySpan<Need> needs)
    {
        if (!expected.Reliable || !expected.JobKnown || !expected.JobAllowed || recipient == 0 ||
            recipient != expected.Recipient || needs.Length is < 1 or > 5 || expected.Items.Length is < 1 or > 5)
            return false;
        Span<int> quantities = stackalloc int[expected.Items.Length];
        quantities.Clear();
        foreach (var n in needs)
        {
            if (n.Special || n.Quest != 0 || n.Item is 0 or >= 1000000 || n.Quantity is <= 0 or > 9999)
                return false;
            int i = 0;
            while (i < expected.Items.Length && expected.Items[i].ItemId != n.Item) i++;
            if (i >= expected.Items.Length || expected.Items[i].HqOnly != n.Hq) return false;
            quantities[i] += n.Quantity;
        }
        for (int i = 0; i < quantities.Length; i++)
            if (quantities[i] != expected.Items[i].Required) return false;
        return true;
    }

    private RequestPlan ReadRequest(QuestEntry quest, Objective goal, AddonRequest* request,
        uint first, uint second, ulong scene, bool enabled, out int fingerprint)
    {
        var state = UIState.Instance();
        var count = state == null ? 0 : (int)state->NpcTrade.Requests.Count;
        var entries = request->EntryCount;
        var items = Data?.GetExcelSheet<Lumina.Excel.Sheets.EventItem>();
        Span<Need> needs = stackalloc Need[count is >= 1 and <= 5 ? count : 0];
        var hash = new HashCode();
        bool ordinary = false;
        hash.Add(request->AtkUnitBase.Id);
        hash.Add(entries);
        hash.Add(count);
        for (var i = 0; i < needs.Length; ++i)
        {
            ref readonly var item = ref state->NpcTrade.Requests.Items[i];
            var owner = item.ItemId is >= 2000000 and < 3000000
                ? items?.GetRowOrDefault(item.ItemId)?.Quest.RowId ?? 0 : 0;
            ordinary |= item.ItemId is > 0 and < 1000000;
            needs[i] = new(item.ItemId, item.RequiredQuantity, owner, item.WantHQ,
                item.WantCollectible || item.MinCollectibility > 0 || item.WantMateriaFilledSlots > 0 ||
                item.WantMateriaIds.ContainsAnyExcept((ushort)0));
            hash.Add(needs[i]);
        }
        fingerprint = hash.ToHashCode();
        var end = quest.Sequence == byte.MaxValue
            ? Data?.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(quest.Id)?.TargetEnd.RowId ?? 0 : 0;
        var conflict = end != 0 && goal.DataId != 0 && end != goal.DataId ||
            goal.ObjectId != 0 && OtherActor(scene, goal.ObjectId);
        var talk = last is { Name: "Talk" } && verified is Proof.Native or Proof.Handler or Proof.Script &&
            goal.DataId != 0 && !conflict;
        var plan = count > 5 ? default : MatchRequest(quest.Id, first, second, entries, needs, conflict, talk);
        if (ordinary && Data != null && DeliveryRequirements.Read(Data, quest, objects.LocalPlayer?.ClassJob.RowId ?? 0)
                is { Reliable: true } delivery)
        {
            var fromMenu = deliveryMenu && verified == Proof.RequestedTitle &&
                last is { Name: "SelectIconString" or "SelectString" };
            var related = !conflict && !DifferentQuest(quest.Id, first) && !DifferentQuest(quest.Id, second) &&
                (plan.Proof == RequestProof.Event || talk || fromMenu);
            plan = related && (entries == 0 || entries == count) && DeliveryList(delivery, goal.DataId, needs)
                ? new(RequestProof.DeliveryList, count) : default;
        }
        var snapshot = HashCode.Combine(fingerprint, first, second, conflict, plan.Proof, enabled);
        if (requestSnapshot != snapshot)
        {
            requestSnapshot = snapshot;
            var detail = $"任务 {quest.Id} 阶段 {quest.Sequence} 事件 {first}/{second} 窗口格 {entries} 清单格 {count} " +
                $"交付人 {goal.DataId}/{end} 冲突 {conflict} 依据 {plan.Proof} 可提交 {enabled} " +
                string.Join(" ", needs.ToArray().Select(n =>
                    $"道具 {n.Item}×{n.Quantity} HQ {n.Hq} 附加条件 {n.Special} 归属 {n.Quest}"));
            if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 交付核验 {Detail}", detail);
#if JOURNAL
            WayJournal.Note("交付核验", detail, plan.Proof == RequestProof.None);
#endif
        }
        return plan;
    }

    private DialogState FillQuestItems(QuestEntry quest, AddonRequest* request, RequestPlan plan, long now)
    {
        var count = plan.Count;
        var ordinary = plan.Proof == RequestProof.DeliveryList;
        var state = UIState.Instance();
        var agent = AgentNpcTrade.Instance();
        var inventory = InventoryManager.Instance();
        var window = request->AtkUnitBase.Id;
        if (state == null || agent == null || inventory == null || window == 0 ||
            state->NpcTrade.Requests.Count != count || count is < 1 or > 5 ||
            AgentNpcTrade.MemberFunctionPointers.SelectTurnInSlot == null)
            return WaitForWindow(now, "等待游戏同步任务交付清单。");

        var hand = inventory->GetInventoryContainer(InventoryType.HandIn);
        if (hand == null || hand->Size < count || hand->Items == null)
            return WaitForWindow(now, "等待游戏载入交付格。");
        Span<RequestSlot> slots = stackalloc RequestSlot[count];
        for (var i = 0; i < count; i++)
        {
            var placed = hand->GetInventorySlot(i);
            if (placed == null) return WaitForWindow(now, "正在核对已放入的物品。");
            ref readonly var need = ref state->NpcTrade.Requests.Items[i];
            var placedId = placed->GetItemId();
            if (ordinary && placedId != 0)
            {
                if (placedId % 1000000 != need.ItemId || need.WantHQ && !placed->IsHighQuality())
                    return WaitForEvidence("已放入物品与任务要求不一致，重新核对交付格。");
            }
            slots[i] = new(need.ItemId, need.RequiredQuantity, placedId,
                need.WantHQ || need.WantCollectible || need.MinCollectibility > 0 || need.WantMateriaFilledSlots > 0);
        }
        var index = ordinary ? 0 : NextKeySlot(slots);
        if (ordinary)
        {
            while (index < count && slots[index].Placed != 0) index++;
            if (index == count) index = -1;
        }
        if (index < 0)
        {
            fill = default;
            return WaitForWindow(now, "等待游戏确认物品数量和交付条件。");
        }
        var (item, quantity, _, _) = slots[index];
        if (!ordinary && inventory->GetItemCountInContainer(item, InventoryType.KeyItems) < quantity)
            return WaitForWindow(now, $"等待任务道具 {item} 满足交付数量 {quantity}。");

        var menu = Find("ContextIconMenu");
        if (fill.Window != window || fill.Slot != index || fill.Item != item)
        {
            fill = (window, index, item, now + 300, false);
            fillSince = now;
        }
        // Release a genuinely empty, unchanged Request only. A user-opened
        // picker, any placed item or a previous hand-in disqualifies recovery.
        if (EmptyRequestRetry(ordinary && deliveryMenu, Submitted || HandInAlreadySent?.Invoke() == true,
                menu != null, now - fillSince, slots) && selected is { } goal && Current(quest) &&
            Find("Request") == (AtkUnitBase*)request && ReadInput() == InputState.Clear)
        {
            const string reason = "交付格持续为空，退回后重新核对任务、职业及库存。";
            Problem(quest, goal, reason, now);
            cancellingEmpty = Dismiss((AtkUnitBase*)request, WindowExit.CancelRequest);
            return WaitForEvidence(reason);
        }
        if (menu == null)
        {
            if (now < fill.Next) return WaitForWindow(now, "正在核对任务道具与交付格。");
            fill = (window, index, item, now + 1800, true);
            agent->SelectTurnInSlot((ushort)index);
#if JOURNAL
            WayJournal.Note("打开任务交付格", $"任务 {quest.Id} 格 {index + 1}/{count} 道具 {item} 数量 {quantity}");
#endif
            return WaitForWindow(now, $"正在为第 {index + 1} 格选择任务道具。");
        }

        // Ignore menus that were already open, belong to another window or list ambiguous options.
        var options = agent->SelectedTurnInSlotItemOptions;
        var values = agent->SelectedTurnInSlotItemOptionValues;
        if (!fill.Opened || !ReadyDialogue(menu) || agent->SelectedTurnInSlot != index ||
            options < 1 || options > values.Length || menu->BlockedParentId != 0 && menu->BlockedParentId != window)
            return WaitForWindow(now, "等待确认当前交付格的可选物品。");
        int pick = -1;
        uint picked = 0;
        for (int i = 0; i < options; ++i)
        {
            var option = values[i].Value;
            if (option == null) continue;
            var id = option->GetItemId();
            if (ordinary)
            {
                if (id is 0 or >= 2000000 || id % 1000000 != item || option->IsCollectable() ||
                    option->GetQuantity() < quantity || slots[index].Special && !option->IsHighQuality()) continue;
                // Prefer a normal-quality option when either quality is accepted.
                if (pick >= 0 && option->IsHighQuality()) continue;
            }
            else if (!MatchingChoice(index, item, agent->SelectedTurnInSlot, options, id, window, menu->BlockedParentId))
                continue;
            pick = i;
            picked = id;
            if (!ordinary || !option->IsHighQuality()) break;
        }
        if (pick < 0)
            return WaitForWindow(now, "等待物品菜单与当前任务道具匹配。");

        // The native item picker expects the option index and the actual item identifier.
        AtkValue* args = stackalloc AtkValue[5]
        {
            new() { Type = AtkValueType.Int, Int = 0 }, new() { Type = AtkValueType.Int, Int = pick },
            new() { Type = AtkValueType.UInt, UInt = picked }, new() { Type = AtkValueType.UInt, UInt = 0 },
            new() { Type = AtkValueType.Int, Int = 0 }
        };
        fill = (window, index, item, now + 1300, false);
        filledAfterReturn = true;
        var returned = menu->FireCallback(5, args, true);
#if JOURNAL
        WayJournal.Note("请求放入任务道具", $"任务 {quest.Id} 格 {index + 1}/{count} 道具 {item} 数量 {quantity} " +
            $"选择 {pick + 1}/{options} 依据 {plan.Proof} 回调返回 {returned}");
#endif
        return WaitForWindow(now, $"已请求放入任务道具 {item}，等待游戏核对交付格。");
    }
}
