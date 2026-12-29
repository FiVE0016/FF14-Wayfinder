using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MapMarker = Lumina.Excel.Sheets.MapMarker;
using WorldMap = Lumina.Excel.Sheets.Map;

namespace Wayfinder;

// Only used for ranking landing points. The map marker has no height and does not
// describe a walkable tile. Resume navigation from the actual player after loading.
internal sealed record AetheryteQuote(uint Id, byte SubIndex, ushort Territory, Vector3 Position,
    uint Cost, string Name, ushort Origin, uint Owner);

internal sealed unsafe class AetheryteTravel(IDataManager data, IObjectTable objects,
    IClientState client, ICondition flags, IGameGui gui)
{
    private Dictionary<uint, Site>? sites;
    internal sealed record Site(uint Id, ushort Territory, Vector3 Position, string Name);

    internal static Dictionary<uint, Site> Index(ExcelSheet<Aetheryte> crystals, SubrowExcelSheet<MapMarker> markers)
    {
        Dictionary<uint, Site> result = [];
        foreach (var crystal in crystals)
        {
            if (!crystal.IsAetheryte || crystal.Invisible || crystal.RowId == 0 ||
                crystal.Territory.RowId is 0 or > ushort.MaxValue || crystal.Map.RowId == 0 ||
                crystal.Map.ValueNullable is not WorldMap map || map.TerritoryType.RowId != crystal.Territory.RowId ||
                map.MapMarkerRange == 0 || map.SizeFactor == 0 ||
                crystal.PlaceName.ValueNullable?.Name.ToString() is not { Length: > 0 } label ||
                markers.GetRowOrDefault(map.MapMarkerRange) is not { } group) continue;

            Vector3? point = null;
            foreach (var marker in group)
            {
                if (marker.DataType != 3 || marker.DataKey.RowId != crystal.RowId) continue;
                if (point.HasValue) { point = null; break; }
                point = new Vector3((marker.X - 1024) * 100f / map.SizeFactor - map.OffsetX, 0,
                    (marker.Y - 1024) * 100f / map.SizeFactor - map.OffsetY);
            }
            if (point is { } p && Math.Abs(p.X) < 10000 && Math.Abs(p.Z) < 10000)
                result.Add(crystal.RowId, new(crystal.RowId, (ushort)crystal.Territory.RowId, p, label));
        }
        return result;
    }

    internal static AetheryteQuote? Quote(in TeleportInfo entry, Site site, uint owner, ushort origin, bool unlocked)
    {
        // Ordinary aetherytes only. No apartment, estate, shared or secondary destinations.
        if (!unlocked || owner is 0 or 0xE0000000 || origin == 0 || entry.AetheryteId != site.Id ||
            entry.TerritoryId != site.Territory || entry.SubIndex != 0 || entry.Ward != 0 || entry.Plot != 0 ||
            entry.GilCost > 999_999_999) return null;
        return new(site.Id, entry.SubIndex, site.Territory, site.Position, entry.GilCost, site.Name, origin, owner);
    }

    private bool Unstable => !client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.LoggingOut] ||
        flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
        flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95];

    // Framework thread only. Like IAetheryteList, refresh native prices but do it exactly
    // once per planning request, not once for every item. No native references escape.
    internal AetheryteQuote[] Read()
    {
        if (Unstable || objects.LocalPlayer is not { } player || client.TerritoryType is 0 or > ushort.MaxValue ||
            Telepo.StaticAddressPointers.pInstance == null || Telepo.MemberFunctionPointers.UpdateAetheryteList == null)
            return [];
        var travel = Telepo.Instance();
        var state = UIState.Instance();
        if (travel == null || state == null || travel->ActiveTeleportRequest) return [];
        sites ??= Index(data.GetExcelSheet<Aetheryte>(), data.GetSubrowExcelSheet<MapMarker>());
        var owner = player.EntityId;
        var origin = (ushort)client.TerritoryType;
        travel->UpdateAetheryteList();
        ref var entries = ref travel->TeleportList;
        if (entries.First == null || entries.Last < entries.First || entries.Last > entries.End ||
            entries.Count is < 1 or > 1024) return [];

        var quotes = new List<AetheryteQuote>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            ref readonly var info = ref entries[i];
            if (!sites.TryGetValue(info.AetheryteId, out var site) ||
                info.AetheryteId >= state->UnlockedAetherytes.Length * 8) continue;
            if (Quote(in info, site, owner, origin, state->IsAetheryteUnlocked(info.AetheryteId)) is { } quote)
                quotes.Add(quote);
        }
        return quotes.ToArray();
    }

    private bool Visible(string name)
    {
        var ui = gui.GetAddonByName(name);
        return !ui.IsNull && ui.IsVisible;
    }

    internal bool ConfirmPending => Visible("SelectYesno") || Visible("SelectOk") ||
        Visible("SelectYesNo") || Visible("ContentsFinderConfirm");

    internal static bool Verify(AetheryteQuote planned, ReadOnlySpan<AetheryteQuote> fresh, uint maxCost)
    {
        if (planned.Cost > maxCost || planned.SubIndex != 0 || planned.Owner is 0 or 0xE0000000 ||
            planned.Origin == 0 || planned.Id == 0 || planned.Territory == 0) return false;
        var found = false;
        foreach (var item in fresh)
        {
            if (item.Id != planned.Id || item.SubIndex != planned.SubIndex) continue;
            if (found || item != planned) return false;
            found = true;
        }
        return found;
    }

    // Submit once. The caller owns the timeout and observes transfer independently.
    // No confirmation callbacks, ticket overrides, chat commands or fallback casts.
    internal bool TryTeleport(AetheryteQuote quote, uint maxCost, out string reason)
    {
        reason = "角色状态、手动操作或已有窗口阻止传送。";
        if (Unstable || gui.GameUiHidden || flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || flags[ConditionFlag.Occupied] ||
            flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
            flags[ConditionFlag.InFlight] || flags[ConditionFlag.Mounted] || flags[ConditionFlag.RidingPillion] ||
            flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] ||
            flags[ConditionFlag.MountOrOrnamentTransition] || flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] ||
            objects.LocalPlayer is not { IsDead: false, IsCasting: false } player || player.EntityId != quote.Owner ||
            client.TerritoryType != quote.Origin || ConfirmPending || Visible("Teleport") || Visible("Talk") ||
            Visible("SelectString") || Visible("SelectIconString") || Visible("JournalResult")) return false;

        var map = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
        if (map == null || map->IsPlayerMoving) return false;
        reason = "未确认传送接口或传送费用超过限制。";
        if (quote.Cost > maxCost || Telepo.MemberFunctionPointers.Teleport == null) return false;
        if (quote.Cost > 0)
        {
            var bag = InventoryManager.Instance();
            if (bag == null || InventoryManager.MemberFunctionPointers.GetGil == null || bag->GetGil() < quote.Cost)
            {
                reason = "金币余额不足或无法核实余额，未请求传送。";
                return false;
            }
        }
        reason = "目的地、解锁状态或实时报价变化，未请求传送。";
        if (!Verify(quote, Read(), maxCost)) return false;
        var travel = Telepo.Instance();
        if (travel == null || travel->ActiveTeleportRequest) return false;
        reason = "游戏未接受传送请求，未自动重试。";
        if (!travel->Teleport(quote.Id, quote.SubIndex)) return false;
        reason = $"已请求传送至{quote.Name}，报价 {quote.Cost} 金币，等待确认。";
        return true;
    }
}
