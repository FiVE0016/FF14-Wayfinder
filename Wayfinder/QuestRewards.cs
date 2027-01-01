using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal static unsafe class QuestRewards
{
    internal enum Policy { Smart, Coins, Gear, Value, Manual }
    internal readonly record struct Option(uint Item, uint Amount, uint Icon, bool Wearable, bool Coin,
        bool OwnedUnique = false, bool Upgrade = false, uint ItemLevel = 0, uint UnitPrice = 0)
    {
        internal ulong Value => (ulong)UnitPrice * Amount;
    }

    // Keep original indices even when a slot is unavailable. Equal scores retain display order.
    internal static int Pick(ReadOnlySpan<Option> options, uint unavailable = 0, Policy policy = Policy.Gear)
    {
        if (policy == Policy.Manual || options.Length is < 1 or > 5) return -1;
        var best = -1;
        (int Tier, ulong Score, ulong Value) high = default;
        for (var i = 0; i < options.Length; i++)
        {
            var o = options[i];
            if (o.Item == 0 || o.Amount == 0 || o.Icon == 0) return -1;
            if (o.OwnedUnique || (unavailable & (1u << i)) != 0) continue;
            var tier = policy switch
            {
                Policy.Value => 0,
                Policy.Coins when o.Coin => 4,
                Policy.Gear when o.Wearable => 3,
                _ when o.Wearable && o.Upgrade => 2,
                _ when o.Coin => 1,
                _ => 0,
            };
            var score = (tier, tier is 2 or 3 ? o.ItemLevel : o.Value, o.Value);
            if (best >= 0 && score.CompareTo(high) <= 0) continue;
            high = score;
            best = i;
        }
        return best;
    }

    internal static string Reason(Policy policy, Option option) => policy switch
    {
        Policy.Value => $"整组商店售价 {option.Value} 金币",
        Policy.Gear when option.Wearable => $"当前职业可用，装等 {option.ItemLevel}",
        _ when option.Upgrade => $"同部位可提升到装等 {option.ItemLevel}",
        _ when option.Coin => "可出售的亚拉戈货币",
        _ => $"其他候选中商店售价最高，整组 {option.Value} 金币",
    };

    internal static bool Coin(Item item) => item.RowId is 5823 or 5824 or 5825 or 5826 or 27994 &&
        item.PriceLow > 0 && item.ItemUICategory.RowId == 61;

    internal static bool Wearable(Item item, uint job, int level)
    {
        if (item.EquipSlotCategory.RowId == 0 || item.LevelEquip > level || item.EquipRestriction.RowId != 1 ||
            item.ClassJobCategory.ValueNullable is not { } c) return false;
        return job switch
        {
            1 => c.GLA, 2 => c.PGL, 3 => c.MRD, 4 => c.LNC, 5 => c.ARC, 6 => c.CNJ, 7 => c.THM,
            8 => c.CRP, 9 => c.BSM, 10 => c.ARM, 11 => c.GSM, 12 => c.LTW, 13 => c.WVR, 14 => c.ALC,
            15 => c.CUL, 16 => c.MIN, 17 => c.BTN, 18 => c.FSH, 19 => c.PLD, 20 => c.MNK, 21 => c.WAR,
            22 => c.DRG, 23 => c.BRD, 24 => c.WHM, 25 => c.BLM, 26 => c.ACN, 27 => c.SMN, 28 => c.SCH,
            29 => c.ROG, 30 => c.NIN, 31 => c.MCH, 32 => c.DRK, 33 => c.AST, 34 => c.SAM, 35 => c.RDM,
            36 => c.BLU, 37 => c.GNB, 38 => c.DNC, 39 => c.RPR, 40 => c.SGE, 41 => c.VPR, 42 => c.PCT,
            _ => false,
        };
    }

    private static uint Read(AtkValue v) => v.Type switch
    {
        AtkValueType.UInt => v.UInt,
        AtkValueType.Int when v.Int >= 0 => (uint)v.Int,
        AtkValueType.Undefined or AtkValueType.Null => 0,
        _ => uint.MaxValue,
    };

    internal static bool Matches(Option o, uint item, uint icon, uint amount) =>
        o.Amount != 0 && o.Icon != 0 && item is > 0 and < 2000000 && item % 1000000 == o.Item &&
        icon is > 0 and < 2000000 && icon % 1000000 == o.Icon && amount == o.Amount;

    // JournalResult routes optional reward events to its journal canvas, not necessarily
    // to an individual icon. Validate the type rather than assuming a fixed UI layout.
    internal static AtkComponentJournalCanvas* Canvas(AddonJournalResult* result)
    {
        var layout = &result->AtkUnitBase.UldManager;
        if (layout->NodeList != null && layout->NodeListCount > 7)
        {
            var node = layout->NodeList[7];
            if (node != null && (int)node->Type >= 1000 && node->IsVisible())
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null && component->OwnerNode == (AtkComponentNode*)node &&
                    component->GetComponentType() == ComponentType.JournalCanvas)
                    return (AtkComponentJournalCanvas*)component;
            }
        }
        var typed = result->AtkComponentJournalCanvas268;
        return typed != null && typed->OwnerNode != null && typed->OwnerNode->AtkResNode.IsVisible() &&
            typed->OwnerNode->Component == (AtkComponentBase*)typed ? typed : null;
    }

    internal static int SlotEvent(int count, int slot) =>
        count is >= 1 and <= 5 && slot >= 0 && slot < count ? 7 + slot : -1;

    internal static uint Available(int count, uint registered, bool canvasReady) =>
        !canvasReady || count is < 1 or > 5 ? 0 : registered == 0 ? (1u << count) - 1 : registered & ((1u << count) - 1);

    private static AtkEvent* FindClick(AtkComponentJournalCanvas* canvas, int slot, out AtkResNode* owner)
    {
        owner = null;
        var nodes = canvas->UldManager.NodeList;
        var length = canvas->UldManager.NodeListCount;
        if (nodes == null || length is < 1 or > 1024 || slot is < 0 or >= 5) return null;
        for (var i = 0; i < length; i++)
        {
            var node = nodes[i];
            if (node == null || !node->IsVisible()) continue;
            var ev = node->AtkEventManager.Event;
            for (var j = 0; ev != null && j < 48; j++, ev = ev->NextEvent)
                if (ev->Listener == (AtkEventListener*)canvas && ev->State.EventType == AtkEventType.MouseClick &&
                    ev->Param == 7u + slot)
                {
                    owner = node;
                    return ev;
                }
        }
        return null;
    }

    private static AtkResNode* FindIcon(AtkComponentJournalCanvas* canvas, uint icon)
    {
        var nodes = canvas->UldManager.NodeList;
        var count = canvas->UldManager.NodeListCount;
        if (nodes == null || count is < 1 or > 1024) return null;
        AtkResNode* found = null;
        for (var i = 0; i < count; ++i)
        {
            var node = nodes[i];
            if (node == null || (int)node->Type < 1000 || !node->IsVisible()) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Icon) continue;
            var slot = (AtkComponentIcon*)component;
            if (slot->IconId % 1000000 != icon) continue;
            if (found != null) return null; // duplicated icon cannot identify a slot
            found = node;
        }
        return found;
    }

    internal static bool ReadOptions(AddonJournalResult* result, Quest quest, IDataManager data,
        uint jobId, out Option[] list, out string reason)
    {
        list = [];
        reason = "奖励窗口尚未就绪。";
        if (result == null || !result->IsReady || result->AtkValues == null || result->AtkValuesCount < 98 ||
            result->CompleteButton == null || result->UiFlagsHideCount != 0 || result->Alpha == 0 ||
            quest.OptionalItemReward.Count != 5 || quest.OptionalItemCountReward.Count != 5) return false;
        if (Canvas(result) == null) return false;
        var state = PlayerState.Addresses.Instance.Value == 0 ? null : PlayerState.Instance();
        if (state == null || state->CurrentClassJobId != jobId || jobId == 0) return false;
        var items = data.GetExcelSheet<Item>();
        Span<Option> options = stackalloc Option[5];
        var count = 0;
        var values = result->AtkValues;
        reason = "奖励列表、数量或图标与当前任务不一致。";
        for (var i = 0; i < options.Length; i++)
        {
            var id = quest.OptionalItemReward[i].RowId;
            var amount = quest.OptionalItemCountReward[i];
            var shown = Read(values[82 + i]);
            if (id == 0)
            {
                if (amount != 0 || shown != 0) return false;
                continue;
            }
            if (i != count || items.GetRowOrDefault(id) is not { } item) return false;
            var displayed = Read(values[93 + i]);
            // A few CN quest rows carry a zero quantity for coins. Accept only a
            // positive bounded amount supplied by this exact live reward slot.
            var quantity = (uint)amount;
            if (quantity == 0 && Coin(item) && displayed is > 0 and <= 999) quantity = displayed;
            var taken = false;
            if (item.IsUnique)
            {
                var manager = InventoryManager.Addresses.Instance.Value == 0 ? null : InventoryManager.Instance();
                taken = manager == null || InventoryManager.MemberFunctionPointers.GetInventoryItemCount == null ||
                    manager->GetInventoryItemCount(id, false, true, true) != 0 ||
                    manager->GetInventoryItemCount(id, true, true, true) != 0;
            }
            var wearable = Wearable(item, jobId, state->CurrentLevel);
            var option = new Option(id, quantity, item.Icon, wearable, Coin(item), taken,
                wearable && !taken && RewardGear.IsUpgrade(item, items), item.LevelItem.RowId, item.PriceLow);
            if (!Matches(option, shown, Read(values[88 + i]), displayed))
            {
                reason = $"第 {i + 1} 项奖励待核实，清单 {id}×{quantity}，界面 {shown}×{displayed}。";
                return false;
            }
            options[count++] = option;
        }
        if (count == 0) return false;
        list = options[..count].ToArray();
        reason = "";
        return true;
    }

    // Check the live list on every frame, including after a manual selection.
    internal static bool SameList(AddonJournalResult* result, Option[] options)
    {
        if (result->AtkValues == null || result->AtkValuesCount < 98 || options.Length is < 1 or > 5) return false;
        for (var i = 0; i < 5; ++i)
        {
            var id = Read(result->AtkValues[82 + i]);
            if (i >= options.Length) { if (id != 0) return false; }
            else if (!Matches(options[i], id, Read(result->AtkValues[88 + i]), Read(result->AtkValues[93 + i])))
                return false;
        }
        return true;
    }

    internal readonly record struct View(uint Clickable, uint Checked, bool Enabled, int Button, int[] Slots, uint Registered = 0, int Panel = 0);

    private static void Appearance(ref HashCode hash, AtkResNode* n)
    {
        hash.Add(n->NodeId);
        hash.Add(n->IsVisible());
        hash.Add(n->Color.A);
        hash.Add(n->MultiplyRed);
        hash.Add(n->MultiplyGreen);
        hash.Add(n->MultiplyBlue);
        hash.Add(n->AddRed);
        hash.Add(n->AddGreen);
        hash.Add(n->AddBlue);
    }

    // The CN canvas may paint a selection frame rather than expose a radio button.
    // Track slot-local changes, not changes anywhere on the screen or the enabled bit alone.
    internal static View Observe(AddonJournalResult* result, Option[] options)
    {
        var count = options.Length;
        var canvas = Canvas(result);
        if (canvas == null) return new(0, 0, false, 0, new int[count]);
        var button = result->CompleteButton;
        var face = new HashCode();
        Appearance(ref face, &button->OwnerNode->AtkResNode);
        uint registered = 0, chosen = 0;
        var panel = new HashCode();
        var slots = new int[count];
        var nodes = canvas->UldManager.NodeList;
        var length = canvas->UldManager.NodeListCount;
        if (nodes == null || length is < 1 or > 1024) return new(0, 0, false, 0, slots);
        for (var j = 0; j < length; ++j)
        {
            var child = nodes[j];
            if (child == null || !child->IsVisible()) continue;
            panel.Add(child->NodeId);
            panel.Add(child->X);
            panel.Add(child->Y);
        }
        for (var i = 0; i < count; ++i)
        {
            if (FindClick(canvas, i, out var node) != null) registered |= 1u << i;
            else node = FindIcon(canvas, options[i].Icon);
            if (node == null) continue;
            if ((int)node->Type >= 1000)
            {
                var radio = node->GetAsAtkComponentRadioButton();
                var check = node->GetAsAtkComponentCheckBox();
                if (radio != null && radio->IsSelected || check != null && check->IsChecked) chosen |= 1u << i;
            }
            var hash = new HashCode();
            Appearance(ref hash, node);
            var x = node->ScreenX + node->Width * 0.5f * result->Scale;
            var y = node->ScreenY + node->Height * 0.5f * result->Scale;
            for (var j = 0; j < length; ++j)
            {
                var nearby = nodes[j];
                if (nearby == null || nearby == node || nearby->Width is < 8 or > 88 || nearby->Height is < 8 or > 88) continue;
                var dx = nearby->ScreenX + nearby->Width * 0.5f * result->Scale - x;
                var dy = nearby->ScreenY + nearby->Height * 0.5f * result->Scale - y;
                if (MathF.Abs(dx) < 20 * result->Scale && MathF.Abs(dy) < 20 * result->Scale)
                    Appearance(ref hash, nearby);
            }
            slots[i] = hash.ToHashCode();
        }
        return new(Available(count, registered, true), chosen, button->IsEnabled, face.ToHashCode(), slots,
            registered, panel.ToHashCode());
    }

    internal static bool Select(AddonJournalResult* result, Option[] options, int slot)
    {
        var param = SlotEvent(options.Length, slot);
        var canvas = Canvas(result);
        if (param < 0 || canvas == null || options[slot].OwnedUnique || !SameList(result, options)) return false;
        var click = FindClick(canvas, slot, out _);
        AtkEvent local = default;
        if (click == null)
        {
            var stage = AtkStage.Instance();
            if (stage == null) return false;
            local.Listener = (AtkEventListener*)canvas;
            local.Target = &stage->AtkEventTarget;
            local.Param = (uint)param;
            local.State.EventType = AtkEventType.MouseClick;
            click = &local;
        }
        AtkEventData input = default;
        canvas->ReceiveEvent(AtkEventType.MouseClick, param, click, &input);
        return true;
    }
}
