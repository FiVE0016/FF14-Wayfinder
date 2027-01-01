using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal static unsafe class RewardGear
{
    // EquippedItems indices. Keep the obsolete belt position, omit the soul crystal.
    private static sbyte[] Slots(EquipSlotCategory c) =>
    [
        c.MainHand, c.OffHand, c.Head, c.Body, c.Gloves, c.Waist, c.Legs, c.Feet,
        c.Ears, c.Neck, c.Wrists, c.FingerR, c.FingerL,
    ];

    internal static bool IsUpgrade(Item item, ExcelSheet<Item> items)
    {
        if (item.LevelItem.RowId == 0 || item.EquipSlotCategory.ValueNullable is not { } category ||
            InventoryManager.Addresses.Instance.Value == 0 ||
            InventoryManager.MemberFunctionPointers.GetInventoryContainer == null) return false;
        var manager = InventoryManager.Instance();
        if (manager == null) return false;
        var bag = manager->GetInventoryContainer(InventoryType.EquippedItems);
        var slots = Slots(category);
        if (bag == null || !bag->IsLoaded || bag->Items == null || bag->Size < slots.Length) return false;

        Span<uint> levels = stackalloc uint[slots.Length];
        levels.Clear();
        for (var i = 0; i < slots.Length; i++)
        {
            ref var gear = ref bag->Items[i];
            if (gear.IsSymbolic) return false;
            if (gear.ItemId == 0) continue;
            if (items.GetRowOrDefault(gear.ItemId) is not { } worn || worn.LevelItem.RowId == 0 ||
                worn.EquipSlotCategory.ValueNullable is not { RowId: > 0 } occupied) return false;
            if (item.IsUnique && worn.RowId == item.RowId) return false;
            levels[i] = worn.LevelItem.RowId;
            // A two-handed weapon or multi-piece armour can leave a blocked slot empty.
            var blocked = Slots(occupied);
            for (var j = 0; j < slots.Length; j++)
                if (blocked[j] < 0) levels[j] = worn.LevelItem.RowId;
        }
        return Improves(item.LevelItem.RowId, slots, levels);
    }

    internal static bool Improves(uint candidate, ReadOnlySpan<sbyte> slots, ReadOnlySpan<uint> levels)
    {
        if (candidate == 0 || slots.Length != levels.Length) return false;
        var better = false;
        for (var i = 0; i < slots.Length; i++)
        {
            // Rings can replace either finger. Negative entries must also be vacated.
            if (slots[i] < 0 && candidate <= levels[i]) return false;
            if (slots[i] > 0 && candidate > levels[i]) better = true;
        }
        return better;
    }
}
