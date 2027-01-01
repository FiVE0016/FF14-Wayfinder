using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace LocalToolkit;

internal enum CrystalPage { None, Root, District, Ward, WorldList }
internal enum DepartureStep { Waiting, Ready, Reuse, Stopped }

// This stage runs only between an explicit departure and the first travel action.
// Once the itinerary takes over it must never dismiss its own payment or travel UI.
internal sealed class DepartureSweep(long start)
{
    private readonly HashSet<(string, uint)> cancelled = [];
    private long next, clearAt;
    internal string Status { get; private set; } = "";
    internal CrystalPage Page { get; private set; }

    internal static CrystalPage Match(string window, bool housing, bool sameHub, int root, int district) =>
        !sameHub ? CrystalPage.None : window switch
        {
            "HousingSelectBlock" when housing => CrystalPage.Ward,
            "WorldTravelSelect" when !housing => CrystalPage.WorldList,
            "SelectString" when root == 1 && district == 0 => CrystalPage.Root,
            "SelectString" when housing && root == 0 && district == 1 => CrystalPage.District,
            _ => CrystalPage.None
        };

    internal DepartureStep Tick(long now, string? window, uint id, bool ready, CrystalPage page,
        bool occupied, out bool cancel)
    {
        cancel = false;
        if (now - start >= 20_000)
        {
            Status = window == null ? "等待游戏结束交互超时，未提交旅行。" : $"游戏仍显示 {window}，未提交旅行。";
            return DepartureStep.Stopped;
        }
        if (now < next) return DepartureStep.Waiting;
        if (window == null)
        {
            if (occupied)
            {
                clearAt = 0;
                Status = "等待游戏结束当前交互。";
                return DepartureStep.Waiting;
            }
            if (clearAt == 0 && Status.Length != 0) clearAt = now + 250;
            return now >= clearAt ? DepartureStep.Ready : DepartureStep.Waiting;
        }
        clearAt = 0;
        if (!ready || id == 0)
        {
            Status = $"等待 {window} 就绪。";
            return DepartureStep.Waiting;
        }
        if (page != CrystalPage.None)
        {
            Page = page;
            return DepartureStep.Reuse;
        }
        if (cancelled.Add((window, id)))
        {
            cancel = true;
            next = now + 320;
            Status = window switch
            {
                "Trade" => "正在取消交易，结束后出发。",
                "SelectYesno" => "正在取消原确认框，关闭后出发。",
                "Talk" => "正在结束当前对话，结束后出发。",
                _ => $"正在关闭 {window}，关闭后出发。"
            };
        }
        return DepartureStep.Waiting;
    }

    internal void NotReady(string window, uint id) => cancelled.Remove((window, id));
}

internal sealed unsafe partial class WorldVisitMenu
{
    private static readonly string[] DepartureWindows =
    [
        "SelectYesno", "Request", "Trade", "SelectOk", "JournalAccept", "JournalResult",
        "SelectIconString", "Shop", "InclusionShop", "ShopExchangeCurrency", "ShopExchangeItem",
        "TelepotTown", "HousingSelectBlock", "WorldTravelSelect", "SelectString", "Talk"
    ];

    // An object can lose IsTargetable while its own event is active.
    private bool AtOpenCrystal(IGameObject obj) =>
        objects.LocalPlayer is { Address: not 0 } me && obj.Address != 0 &&
        Vector3.DistanceSquared(obj.Position, me.Position) <= 18 * 18 &&
        ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address)->GetGameObjectId().Id == obj.GameObjectId;

    internal DepartureStep Prepare(DepartureSweep sweep, uint hub, bool housing, long now)
    {
        var occupied = flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.TradeOpen];
        foreach (var window in DepartureWindows)
        {
            var box = Visible(window);
            if (box == null) continue;
            var id = (uint)box->Id;
            var ready = Ready(box) && Visible(window, 2) == null && !gui.GameUiHidden;
            var page = CrystalPage.None;
            if (ready && hub != 0 && !flags[ConditionFlag.TradeOpen])
            {
                int root = 0, district = 0;
                if (window == "SelectString")
                {
                    var menu = &((AddonSelectString*)box)->PopupMenu.PopupMenu;
                    ready = menu->List != null && menu->EntryNames != null && menu->EntryCount is >= 1 and <= 32;
                    var main = data.GetExcelSheet<RawRow>(name: "transport/Aetheryte")
                        .GetRow(housing ? 2u : 3u).ReadStringColumn(1).ToString().Trim();
                    var sub = housing ? data.GetExcelSheet<Addon>().GetRow(6349).Text.ToString().Trim() : "";
                    for (int i = 0; ready && i < menu->EntryCount; ++i)
                    {
                        var name = menu->EntryNames[i].Value;
                        if (name == null) { ready = false; break; }
                        var text = MemoryHelper.ReadSeStringNullTerminated((nint)name).TextValue.Trim();
                        if (text.Length != 0 && text == main) root++;
                        if (text.Length != 0 && text == sub) district++;
                    }
                }
                page = DepartureSweep.Match(window, housing, true, root, district);
            }
            var result = sweep.Tick(now, window, id, ready, page, occupied, out var cancel);
#if JOURNAL
            if (cancel) JourneyJournal.Note("出发前请求关闭窗口", window switch
            {
                "Trade" => "拒绝交易", "Talk" => "结束交互", "SelectYesno" => "取消原确认",
                "Request" => "取消原请求", _ => "关闭原菜单"
            });
#endif
            if (cancel && !Dismiss(window, box)) sweep.NotReady(window, id);
            return result;
        }
        return sweep.Tick(now, null, 0, false, CrystalPage.None, occupied, out _);
    }

    private bool Dismiss(string window, AtkUnitBase* box)
    {
        if (Visible(window) != box || !Ready(box)) return false;
        switch (window)
        {
            case "SelectYesno": return CancelButton(box, ((AddonSelectYesno*)box)->NoButton);
            case "Request": return CancelButton(box, ((AddonRequest*)box)->CancelButton);
            case "Trade":
                var manager = InventoryManager.Instance();
                if (manager == null || InventoryManager.MemberFunctionPointers.RefuseTrade == null ||
                    (int)manager->TradeLocalState is < 2 or > 5 || manager->TradePartnerEntityId is 0 or 0xE0000000)
                    return false;
                manager->RefuseTrade();
                return true;
            case "SelectString":
            case "SelectIconString":
                box->FireCallbackInt(-1);
                return true;
            case "Talk":
                if (CancelTalk()) return true;
                goto default;
            default:
                box->FireCloseCallback();
                return true;
        }
    }

    // A click inside Talk advances the script. Cancel the current NPC event instead.
    private bool CancelTalk()
    {
        if (EventFramework.Addresses.Instance.Value == 0 ||
            EventFramework.MemberFunctionPointers.GetEventHandlerById == null) return false;
        var fw = EventFramework.Instance();
        if (fw == null) return false;
        var first = fw->EventState1;
        var second = fw->EventState2;
        if (first.EventId.Id != 0 && second.EventId.Id != 0 && first.EventId.Id != second.EventId.Id)
            return false;
        var state = first.EventId.Id != 0 ? first : second;
        if (state.EventId.ContentId != EventHandlerContent.DefaultTalk) return false;
        var id = fw->SceneGameObjectId.Id;
        if (id is 0 or 0xE0000000 or ulong.MaxValue) id = state.ObjectId.Id;
        if (objects.SearchById(id) is not { Address: not 0, ObjectKind: Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc } npc)
            return false;
        var handler = fw->GetEventHandlerById(state.EventId.Id);
        if (handler == null || handler->Info.EventId.Id != state.EventId.Id || handler->Scene != fw->Scene ||
            (nint)handler->EventGameObject != npc.Address && (nint)handler->SceneGameObject != npc.Address ||
            handler->VirtualTable == null || handler->VirtualTable->CancelInteraction == null) return false;
        handler->CancelInteraction();
        return true;
    }

    private static bool CancelButton(AtkUnitBase* box, AtkComponentButton* button)
    {
        if (button == null || !button->IsEnabled || button->OwnerNode == null ||
            !button->OwnerNode->AtkResNode.IsVisible()) return false;
        var evt = button->OwnerNode->AtkResNode.AtkEventManager.Event;
        for (var i = 0; evt != null && i < 16; i++, evt = evt->NextEvent)
        {
            if (evt->Listener != (AtkEventListener*)box ||
                evt->State.EventType is not (AtkEventType.ButtonClick or AtkEventType.MouseClick)) continue;
            box->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, null);
            return true;
        }
        return false;
    }
}
