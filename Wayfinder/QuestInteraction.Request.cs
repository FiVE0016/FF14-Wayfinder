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

    internal enum RequestProof { None, Event, TalkAndItems, QuestItems }
    internal enum RequestStep { Wait, Fill, Submit }
    internal readonly record struct Need(uint Item, int Quantity, uint Quest);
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

    private RequestPlan ReadRequest(QuestEntry quest, Objective goal, AddonRequest* request,
        uint first, uint second, ulong scene, bool enabled, out int fingerprint)
    {
        var state = UIState.Instance();
        var count = state == null ? 0 : (int)state->NpcTrade.Requests.Count;
        var entries = request->EntryCount;
        var items = Data?.GetExcelSheet<Lumina.Excel.Sheets.EventItem>();
        Span<Need> needs = stackalloc Need[count is >= 1 and <= 5 ? count : 0];
        var hash = new HashCode();
        hash.Add(request->AtkUnitBase.Id);
        hash.Add(entries);
        hash.Add(count);
        for (var i = 0; i < needs.Length; ++i)
        {
            ref readonly var item = ref state->NpcTrade.Requests.Items[i];
            var owner = item.ItemId is >= 2000000 and < 3000000
                ? items?.GetRowOrDefault(item.ItemId)?.Quest.RowId ?? 0 : 0;
            needs[i] = new(item.ItemId, item.RequiredQuantity, owner);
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
        var snapshot = HashCode.Combine(fingerprint, first, second, conflict, plan.Proof, enabled);
        if (requestSnapshot != snapshot)
        {
            requestSnapshot = snapshot;
            var detail = $"任务 {quest.Id} 阶段 {quest.Sequence} 事件 {first}/{second} 窗口格 {entries} 清单格 {count} " +
                $"交付人 {goal.DataId}/{end} 冲突 {conflict} 依据 {plan.Proof} 可提交 {enabled} " +
                string.Join(" ", needs.ToArray().Select(n => $"道具 {n.Item}×{n.Quantity} 归属 {n.Quest}"));
            if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 交付核验 {Detail}", detail);
#if JOURNAL
            WayJournal.Note("交付核验", detail, plan.Proof == RequestProof.None);
#endif
        }
        return plan;
    }

    private DialogState FillQuestItems(QuestEntry quest, AddonRequest* request, int count, long now)
    {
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
            slots[i] = new(need.ItemId, need.RequiredQuantity, placed->GetItemId(),
                need.WantHQ || need.WantCollectible || need.MinCollectibility > 0 || need.WantMateriaFilledSlots > 0);
        }
        var index = NextKeySlot(slots);
        if (index < 0)
        {
            fill = default;
            return WaitForWindow(now, "等待游戏确认物品放齐，自动填入仅适用于任务道具。");
        }
        var (item, quantity, _, _) = slots[index];
        if (inventory->GetItemCountInContainer(item, InventoryType.KeyItems) < quantity)
            return WaitForWindow(now, $"等待任务道具 {item} 满足交付数量 {quantity}。");

        var menu = Find("ContextIconMenu");
        if (fill.Window != window || fill.Slot != index || fill.Item != item)
            fill = (window, index, item, now + 300, false);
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
        if (!fill.Opened || !ReadyDialogue(menu) || agent->SelectedTurnInSlotItemOptions != 1)
            return WaitForWindow(now, "等待确认交付格的唯一任务道具。");
        var option = agent->SelectedTurnInSlotItemOptionValues[0].Value;
        if (option == null || !MatchingChoice(index, item, agent->SelectedTurnInSlot,
                agent->SelectedTurnInSlotItemOptions, option->GetItemId(), window, menu->BlockedParentId))
            return WaitForWindow(now, "等待物品菜单与当前任务道具匹配。");

        // The native item picker expects the option index and the actual item identifier.
        AtkValue* args = stackalloc AtkValue[5]
        {
            new() { Type = AtkValueType.Int, Int = 0 }, new() { Type = AtkValueType.Int, Int = 0 },
            new() { Type = AtkValueType.UInt, UInt = item }, new() { Type = AtkValueType.UInt, UInt = 0 },
            new() { Type = AtkValueType.Int, Int = 0 }
        };
        fill = (window, index, item, now + 1300, false);
        filledAfterReturn = true;
        menu->FireCallback(5, args, true);
#if JOURNAL
        WayJournal.Note("请求放入任务道具", $"任务 {quest.Id} 格 {index + 1}/{count} 道具 {item} 数量 {quantity}");
#endif
        return WaitForWindow(now, $"已请求放入任务道具 {item}，等待游戏核对交付格。");
    }
}
