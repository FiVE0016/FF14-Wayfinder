using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Quote = Wayfinder.ProcurementPolicy.Quote;

namespace Wayfinder;

internal sealed unsafe class ProcurementMarket(IDataManager data, IObjectTable objects, IGameGui gui)
{
    internal readonly record struct Board(ushort Zone, uint Id, Vector3 Point);

    private readonly Dictionary<ushort, Board[]> locations = [];
    private Board[] Boards(ushort zone)
    {
        if (locations.TryGetValue(zone, out var list)) return list;
        var bg = data.GetExcelSheet<TerritoryType>().GetRow(zone).Bg.ToString();
        var split = bg.LastIndexOf('/');
        if (split < 0) return [];
        var path = "bg/" + bg[..(split + 1)] + "planlive.lgb";
        if (!QuestReader.ValidQuestLayout(data.GetFile(path)?.Data) || data.GetFile<LgbFile>(path) is not { } map)
            return [];
        var names = data.GetExcelSheet<EObjName>();
        List<Board> found = [];
        foreach (var layer in map.Layers)
        foreach (var obj in layer.InstanceObjects)
        {
            if (obj.Object is not LayerCommon.EventInstanceObject e ||
                names.GetRowOrDefault(e.ParentData.BaseId)?.Singular.ToString() != "市场布告板") continue;
            var v = obj.Transform.Translation;
            var point = new Vector3(v.X, v.Y, v.Z);
            if (Expedition.Valid(point)) found.Add(new(zone, e.ParentData.BaseId, point));
        }
        return locations[zone] = found.ToArray();
    }

    // World visits terminate at one of the three capitals. Use live layout
    // positions, including alternate boards in the same market district.
    internal Board? Nearest(ushort here, Vector3 player, bool remote, HashSet<Board> excluded)
    {
        foreach (ushort area in new ushort[] { 129, 131, 133 }.OrderByDescending(z => z == here))
        {
            if (!remote && area != here) continue;
            foreach (var board in Boards(area).Where(b => !excluded.Contains(b))
                         .OrderBy(b => Vector3.DistanceSquared(b.Point, area == here ? player : default)))
                return board;
        }
        return null;
    }

    private long opened, queried;
    private uint item;
    internal bool Submitted { get; private set; }
    internal string Status { get; private set; } = "";
    private bool Shown(string name)
    {
        var unit = gui.GetAddonByName(name);
        return !unit.IsNull && unit.IsVisible && unit.Name == name;
    }
    private bool Visible
    {
        get
        {
            var agent = AgentItemSearch.Instance();
            return agent != null && agent->IsAgentActive() && Shown("ItemSearch");
        }
    }

    internal void Close()
    {
        var ours = opened != 0;
        opened = queried = item = 0;
        Submitted = false;
        if (ours && Visible) AgentItemSearch.Instance()->Hide();
    }

    // A null result means the native search is still in progress. No listing
    // identifiers or seller details leave this method.
    internal bool? Tick(Board board, uint id, Quote expected, int missing, bool hqOnly, int cap, uint gil, long now)
    {
        if (Submitted) return true;
        if (expected.World == 0 || objects.LocalPlayer?.CurrentWorld.RowId != expected.World)
            return Fail("当前服务器与挂牌服务器不符。");
        if (opened == 0)
        {
            if (Shown("ItemSearch") || Shown("SelectYesno")) return Fail("已有其他市场或确认窗口。");
            if (objects.LocalPlayer is not { } player) return null;
            var service = TargetSystem.Instance();
            if (service == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null)
                return Fail("无法开启市场布告板。");
            foreach (var obj in objects)
            {
                if (obj.ObjectKind != ObjectKind.EventObj || obj.BaseId != board.Id || !obj.IsTargetable ||
                    obj.Address == 0 || Vector3.DistanceSquared(board.Point, obj.Position) > 16 ||
                    Vector3.DistanceSquared(player.Position, obj.Position) > 16) continue;
                var native = (GameObject*)obj.Address;
                if (native->GetGameObjectId().Id != obj.GameObjectId) continue;
                opened = now;
                item = id;
                service->InteractWithObject(native, false);
                Status = "正在打开市场布告板。";
                return null;
            }
            return Fail("落点附近未找到市场布告板。");
        }
        if (id != item || now - opened > 12000) return Fail("未收到本次市场搜索的完整结果。");
        if (!Visible) return queried == 0 ? null : Fail("市场窗口已关闭。");
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->WaitingForListings) return null;
        if (queried == 0)
        {
            proxy->ClearListData();
            if (proxy->ListingCount != 0) return Fail("上次市场搜索尚未清空。");
            proxy->SearchItemId = id;
            queried = now;
            Status = "正在核对本服实时挂牌。";
            if (!proxy->RequestData()) return Fail("市场没有受理查询。");
            return null;
        }
        if (proxy->SearchItemId != id) return Fail("市场搜索内容已改变。");
        if (now - queried < 500 || proxy->ListingCount == 0) return null;
        var rows = proxy->Listings;
        if (proxy->ListingCount > rows.Length || Shown("SelectYesno"))
            return Fail("市场列表或交互状态已改变。");
        int best = -1;
        long ceiling = Math.Min(expected.Total, gil);
        for (int i = 0; i < proxy->ListingCount; ++i)
        {
            ref readonly var row = ref rows[i];
            if (row.ItemId != id || row.ListingId == 0 || row.RetainerId == 0 || row.UnitPrice == 0 ||
                row.Quantity != expected.Quantity || row.IsHqItem != expected.Hq || row.IsSellingAsSet ||
                row.IsMannequin) continue;
            long cost = (long)row.UnitPrice * row.Quantity + row.TotalTax;
            if (cost > ceiling || !(expected with { Total = cost }).Within(missing, cap, hqOnly)) continue;
            ceiling = cost;
            best = i;
        }
        if (best < 0) return Fail("挂牌已售出、涨价、数量或品质不符。");
        if (InfoProxyItemSearch.MemberFunctionPointers.SetLastPurchasedItem == null ||
            InfoProxyItemSearch.MemberFunctionPointers.SendPurchaseRequestPacket == null)
            return Fail("当前客户端无法提交市场购买。");
        fixed (MarketBoardListing* row = &rows[best])
        {
            if (!proxy->SetLastPurchasedItem(row)) return Fail("市场未接受所选挂牌。");
            var order = proxy->LastPurchasedMarketboardItem;
            if (!order.Present || order.ListingId != row->ListingId || order.RetainerId != row->RetainerId ||
                order.ContainerIndex != row->ContainerIndex || order.TownId != row->TownId ||
                order.ItemId != id || order.Quantity != expected.Quantity || order.IsHqItem != expected.Hq ||
                order.UnitPrice != row->UnitPrice || order.TotalTax != row->TotalTax ||
                (long)order.UnitPrice * order.Quantity + order.TotalTax != ceiling)
                return Fail("成交前核对挂牌失败。");
            Submitted = true;
            Status = proxy->SendPurchaseRequestPacket()
                ? $"市场购买已提交，含税合计 {ceiling} 金币。"
                : "未确认市场是否受理，等待背包回执。";
            return true;
        }
    }

    private bool Fail(string reason) { Status = reason; return false; }
}
