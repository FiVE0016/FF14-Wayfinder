using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MapMarker = Lumina.Excel.Sheets.MapMarker;
using WorldMap = Lumina.Excel.Sheets.Map;

namespace Wayfinder;

// Only used for ranking landing points. The map marker has no height and does not
// describe a walkable tile. Resume navigation from the actual player after loading.
internal sealed record AetheryteQuote(uint Id, byte SubIndex, ushort Territory, Vector3 Position,
    uint Cost, string Name, ushort Origin, uint Owner)
{
    // Kept only with the in-memory quote. Not a waypoint or a saved favorite.
    internal ulong EstateId { get; init; }
}

internal enum Residence { None, Personal, Company, Apartment }

internal sealed unsafe class AetheryteTravel(IDataManager data, IObjectTable objects,
    IClientState client, ICondition flags, IGameGui gui, IPartyList party)
{
    // The ordinary party list excludes cross-world groups. Do not depend
    // on loaded character objects, distance or who currently leads the party.
    internal static bool Grouped(int members, bool alliance, int crossWorld) =>
        alliance || members is < 0 or > 1 || crossWorld is < 0 or > 1;

    internal bool InParty
    {
        get
        {
            if (party.GroupManagerAddress == 0) return true;
            var crossWorld = InfoProxyCrossRealm.MemberFunctionPointers.IsCrossRealmParty != null &&
                InfoProxyCrossRealm.IsCrossRealmParty();
            var count = !crossWorld ? 0 : InfoProxyCrossRealm.MemberFunctionPointers.GetPartyMemberCount == null
                ? -1 : InfoProxyCrossRealm.GetPartyMemberCount();
            return Grouped(party.Length, party.IsAlliance, count);
        }
    }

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

    internal readonly record struct Shard(uint Id, byte Group, Vector2 Point);
    private readonly Dictionary<ushort, Shard[]> networks = [];

    // Small crystals have no Map reference. Their marker is keyed by
    // AethernetName, whereas a main crystal is keyed by its Aetheryte ID.
    internal static Shard[] Network(ushort area, ExcelSheet<Aetheryte> crystals, ExcelSheet<WorldMap> maps,
        SubrowExcelSheet<MapMarker> markers)
    {
        var nodes = crystals.Where(c => c.Territory.RowId == area && c.AethernetGroup != 0 &&
            c.RowId != 0 && !c.Invisible && (c.IsAetheryte || c.AethernetName.RowId != 0)).ToArray();
        if (nodes.Length < 2) return [];
        Dictionary<uint, Shard> result = [];
        foreach (var map in maps)
        {
            if (map.TerritoryType.RowId != area || map.MapMarkerRange == 0 || map.SizeFactor == 0 ||
                markers.GetRowOrDefault(map.MapMarkerRange) is not { } group) continue;
            foreach (var marker in group)
            {
                if (marker.DataType is not (3 or 4)) continue;
                foreach (var node in nodes)
                {
                    if (node.IsAetheryte != (marker.DataType == 3) ||
                        (node.IsAetheryte ? node.RowId : node.AethernetName.RowId) != marker.DataKey.RowId) continue;
                    var point = new Vector2((marker.X - 1024) * 100f / map.SizeFactor - map.OffsetX,
                        (marker.Y - 1024) * 100f / map.SizeFactor - map.OffsetY);
                    result.TryAdd(node.RowId, new(node.RowId, node.AethernetGroup, point));
                }
            }
        }
        return result.Values.ToArray();
    }

    // Only a prefilter. MTR decides between walking and a free hop using
    // its travel graph, real exits, attunements and time estimates.
    internal static bool FasterNetwork(ReadOnlySpan<Shard> unlocked, Vector3 player, Vector3 target)
    {
        var start = new Vector2(player.X, player.Z);
        var end = new Vector2(target.X, target.Z);
        var direct = Vector2.Distance(start, end);
        const float transfer = 3 * 6; // MTR's 3 second hop at normal running speed.
        foreach (var from in unlocked)
        foreach (var to in unlocked)
            if (from.Id != to.Id && from.Group == to.Group &&
                Vector2.Distance(start, from.Point) + transfer + Vector2.Distance(to.Point, end) < direct)
                return true;
        return false;
    }

    internal bool FasterNetwork(ushort area, Vector3 player, Vector3 target)
    {
        if (area == 0 || client.TerritoryType != area || Unstable) return false;
        if (!networks.TryGetValue(area, out var nodes))
            networks[area] = nodes = Network(area, data.GetExcelSheet<Aetheryte>(), data.GetExcelSheet<WorldMap>(),
                data.GetSubrowExcelSheet<MapMarker>());
        if (nodes.Length < 2) return false;
        var state = UIState.Instance();
        if (state == null) return false;
        Span<Shard> unlocked = nodes.Length <= 64 ? stackalloc Shard[nodes.Length] : new Shard[nodes.Length];
        var count = 0;
        foreach (var node in nodes)
            if (node.Id < state->UnlockedAetherytes.Length * 8 && state->IsAetheryteUnlocked(node.Id))
                unlocked[count++] = node;
        return FasterNetwork(unlocked[..count], player, target);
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
    internal AetheryteQuote[] Read() => ReadList(false);

    // Housing aetherytes have no ordinary map marker or unlock bit. The
    // game's current Telepo list is authoritative, including the sub-index.
    internal static Residence HouseKind(uint id, byte subIndex, ushort territory)
    {
        var personal = (id, territory) is (59, 339) or (60, 340) or (61, 341) or (97, 641) or (165, 979);
        var company = (id, territory) is (56, 339) or (57, 340) or (58, 341) or (96, 641) or (164, 979);
        if (subIndex == 128 && (personal || company)) return Residence.Apartment;
        if (subIndex != 0) return Residence.None;
        return personal ? Residence.Personal : company ? Residence.Company : Residence.None;
    }

    internal static AetheryteQuote? HouseQuote(in TeleportInfo entry, uint owner, ushort origin)
    {
        if (entry.IsSharedHouse || entry.EstateType == EstateType.SharedEstate ||
            entry.GilCost > 999_999_999 || origin == 0 || owner is 0 or 0xE0000000) return null;
        var kind = HouseKind(entry.AetheryteId, entry.SubIndex, entry.TerritoryId);
        if (kind == Residence.None || entry.IsApartment != (kind == Residence.Apartment)) return null;
        var name = kind == Residence.Company ? "部队房屋" : kind == Residence.Personal ? "个人房屋" : "个人公寓";
        return new(entry.AetheryteId, entry.SubIndex, entry.TerritoryId, Vector3.Zero,
            entry.GilCost, name, origin, owner) { EstateId = entry.HouseId.Id };
    }

    internal AetheryteQuote[] ReadList(bool includeHousing)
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
            if (HouseKind(info.AetheryteId, info.SubIndex, info.TerritoryId) != Residence.None)
            {
                if (includeHousing && HouseQuote(in info, owner, origin) is { } home) quotes.Add(home);
                continue;
            }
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
        if (planned.Cost > maxCost || planned.SubIndex != 0 &&
            HouseKind(planned.Id, planned.SubIndex, planned.Territory) != Residence.Apartment ||
            planned.Owner is 0 or 0xE0000000 ||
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
        var house = HouseKind(quote.Id, quote.SubIndex, quote.Territory);
        if (!Verify(quote, ReadList(house != Residence.None), maxCost)) return false;
        var travel = Telepo.Instance();
        if (travel == null || travel->ActiveTeleportRequest) return false;
        reason = "组队时不使用可能向队友发送邀请的大水晶传送。";
        if (InParty) return false;
        reason = "游戏未接受传送请求，未自动重试。";
        // Only the synchronous native Teleport action belongs to this caller.
        // Deferred acknowledgements still use the travel receipt policy.
        using (PluginActionScope.Enter((uint)ActionType.Action,5))
            if (!travel->Teleport(quote.Id, quote.SubIndex)) return false;
        reason = $"已请求传送至{quote.Name}，报价 {quote.Cost} 金币，等待确认。";
        return true;
    }
}
