using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal static unsafe class QuestRewards
{
    internal readonly record struct Option(uint Item, uint Amount, uint Icon, bool Wearable, bool Coin,
        bool OwnedUnique = false);

    // The displayed slots and the sheet must describe the same ordered list.
    // Never select an index computed from a filtered inventory list.
    internal static int Pick(ReadOnlySpan<Option> options, uint unavailable = 0)
    {
        if (options.Length is < 1 or > 5) return -1;
        int best = -1, score = -1;
        for (var i = 0; i < options.Length; i++)
        {
            var o = options[i];
            if (o.Item == 0 || o.Amount == 0 || o.Icon == 0) return -1;
            if (o.OwnedUnique || (unavailable & (1u << i)) != 0) continue;
            var rank = o.Wearable ? 2 : o.Coin ? 1 : 0;
            if (rank <= score) continue;
            score = rank;
            best = i;
        }
        return best;
    }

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

    // Only dispatch a MouseClick already registered on the live canvas.
    // Fixed rewards have different event parameters. Keep callback data local
    // to this frame and let the caller verify the next frame's Complete button.
    private static AtkEvent* FindClick(AtkComponentJournalCanvas* canvas, int slot)
    {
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
                    ev->Param == 7u + slot) return ev;
        }
        return null;
    }

    internal readonly record struct Selection(uint Quest, uint Window, uint Job, long At, uint Tried)
    {
        internal bool Matches(uint quest, uint window, uint job) =>
            Quest == quest && Window == window && Job == job && job != 0;
        internal bool Another(long now, bool ready, bool enabled) =>
            Tried != 0 && ready && !enabled && now - At >= 6000;
    }

    internal static bool TrySelect(AddonJournalResult* result, Quest quest, IDataManager data,
        uint jobId, uint tried, out uint selected, out string reason)
    {
        selected = 0;
        reason = "奖励窗口尚未就绪。";
        if (result == null || !result->IsReady || result->AtkValues == null || result->AtkValuesCount < 98 ||
            result->CompleteButton == null || result->UiFlagsHideCount != 0 || result->Alpha == 0 ||
            quest.OptionalItemReward.Count != 5 || quest.OptionalItemCountReward.Count != 5) return false;
        if (result->CompleteButton->IsEnabled)
        {
            reason = "已有可提交的奖励选择，保留当前选择。";
            return true;
        }
        var canvas = result->AtkComponentJournalCanvas268;
        if (canvas == null || canvas->OwnerNode == null || !canvas->OwnerNode->AtkResNode.IsVisible() ||
            canvas->OwnerNode->Component != (AtkComponentBase*)canvas) return false;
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
            var option = new Option(id, quantity, item.Icon, Wearable(item, jobId, state->CurrentLevel), Coin(item), taken);
            if (!Matches(option, shown, Read(values[88 + i]), Read(values[93 + i]))) return false;
            options[count++] = option;
        }
        // A slot can be fully readable but unavailable for selection. Keep
        // its original slot number and rank the other verified candidates.
        var unavailable = tried;
        for (var i = 0; i < count; i++)
            if (FindClick(canvas, i) == null) unavailable |= 1u << i;
        var index = Pick(options[..count], unavailable);
        if (index < 0) { reason = "没有可领取的可选奖励。"; return false; }
        var click = FindClick(canvas, index);
        if (click == null) { reason = "未找到对应奖励的可见点击事件。"; return false; }
        reason = $"已请求选择第 {index + 1} 项奖励，等待游戏确认。";
        selected = 1u << index;
        AtkEventData input = default;
        canvas->ReceiveEvent(AtkEventType.MouseClick, (int)click->Param, click, &input);
        return true;
    }
}
