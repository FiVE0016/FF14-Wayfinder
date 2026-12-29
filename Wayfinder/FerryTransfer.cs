using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using Lumina.Text.ReadOnly;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using AgentMap = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap;

namespace Wayfinder;

// Inspection is read-only. Activation follows either a failed route or an
// acknowledged caller-scoped stop. Only a failed route can hand off its
// already-open ticket. Never interact twice or retry payment.
internal sealed unsafe class FerryTransfer(IDataManager data, IObjectTable objects, IClientState client,
    ICondition flags, IGameGui gui, IPluginLog log)
{
    private FerryLeg? leg;
    private FerryTicket? ticket;
    private uint player;
    private uint balance;
    private ulong npc;
    private long start, still, sent, asked, confirmed, arrived;
    private nint question, handedOff, opened;
    internal void WindowShown(string name, nint address)
    {
        if (!Submitted || confirmed != 0 || observeOnly) return;
        if (name != "SelectYesno" || address == 0 || handedOff != 0 && handedOff != address ||
            opened != 0 && opened != address) observeOnly = true;
        else opened = address;
    }
    private bool observeOnly;
    internal void RetireWindow(nint address)
    {
        if (address != 0 && (address == handedOff || address == question || address == opened) && confirmed == 0)
            observeOnly = true;
    }
    private string? previousFailure;
    internal bool Diagnostics { get; set; } = true;
    internal Func<string, bool>? DailyEnabled { get; init; }
    internal Vector3 BoardingPoint { get; private set; }
    internal string Status { get; private set; } = "";
    internal bool Submitted => sent != 0;
    internal FerryLeg? Current => leg;
    internal bool TicketKnown(FerryLeg info) =>
        data.GetExcelSheet<Warp>().GetRowOrDefault(info.Warp) is { } warp &&
        data.GetExcelSheet<ENpcBase>().GetRowOrDefault(info.Npc) is { } owner &&
        data.GetExcelSheet<ENpcResident>().GetRowOrDefault(info.Npc) is { } npcRow &&
        FerryTicket.Resolve(info, npcRow, owner, warp, true) != null;
    internal bool AtDestination(Vector3 pos) => leg?.Reached(client.TerritoryType, pos) == true;

    internal void Reset()
    {
        leg = null;
        ticket = null;
        BoardingPoint = default;
        player = balance = 0;
        npc = 0;
        start = still = sent = asked = confirmed = arrived = 0;
        handedOff = question = opened = 0;
        observeOnly = false;
        Status = "";
    }

    private TravelState Pause(string reason)
    {
        Reset();
        Note(reason);
        return TravelState.Blocked;
    }

    private void Note(string reason)
    {
        if (Status == reason) return;
        Status = reason;
        if (Diagnostics) log.Information("[WAYFINDER] 渡船 · {Reason}", reason);
    }

    private bool Visible(string name)
    {
        var addon = gui.GetAddonByName(name);
        return !addon.IsNull && addon.IsVisible;
    }

    private bool OtherMenu() => Visible("Talk") || Visible("SelectString") || Visible("SelectIconString") ||
        Visible("SelectOk") || Visible("JournalResult") || Visible("JournalAccept") || Visible("Request") ||
        Visible("ContentsFinderConfirm") || Visible("Shop") || Visible("Teleport");

    private bool Unsafe() =>
        !client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.LoggingOut] || flags[ConditionFlag.InCombat] ||
        flags[ConditionFlag.Unconscious] || flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
        flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.RidingPillion] ||
        flags[ConditionFlag.OperatingSiegeMachine] || flags[ConditionFlag.TradeOpen];

    private bool Loading() => flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51];

    internal bool Occupied => flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
        flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.UsingChocoboTaxi];

    internal bool ClearDock()
    {
        if (Unsafe() || Loading() || Occupied || ManualInput() || gui.GameUiHidden ||
            flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || OtherMenu() || Visible("SelectYesno"))
            return false;
        var fw = EventFramework.Instance();
        return fw != null && fw->EventState1.EventId.Id is not (>= 0x20000 and <= 0x2FFFF) &&
            fw->EventState2.EventId.Id is not (>= 0x20000 and <= 0x2FFFF);
    }

    internal bool Begin(string report, string message, bool paidAllowed, long now, nint existingWindow = 0,
        ushort shownArea = 0, bool passive = false)
    {
        if (leg != null) return false;
        Reset();
        if (Unsafe() || Loading() || client.TerritoryType is 0 or > ushort.MaxValue ||
            string.IsNullOrEmpty(report) || previousFailure == report ||
            FerryPolicy.Parse(report, message, existingWindow == 0 ? (ushort)client.TerritoryType : shownArea,
                DateTimeOffset.UtcNow, existingWindow != 0, passive) is not { } info) return false;
        if (existingWindow != 0)
        {
            var ui = gui.GetAddonByName("SelectYesno");
            passive |= ui.IsNull || ui.Address != existingWindow || client.TerritoryType != info.Territory ||
                objects.LocalPlayer is { } actor && info.Reached(client.TerritoryType, actor.Position);
        }
        if (!Inspect(info, paidAllowed, out var dock, allowArrival: existingWindow == 0,
                existingWindow: existingWindow, passive: passive)) return false;
        previousFailure = report;
        Take(info, dock, now);
        if (existingWindow != 0)
        {
            handedOff = existingWindow;
            observeOnly = passive;
            sent = now; // already interacted through MTR; only audit this one question
            Note(passive ? $"原窗口已变化，仅等待{dock.Ticket.Destination}实际落点，不再确认。" :
                $"原行程已释放，正在复核已打开的{dock.Ticket.Destination}船票，{info.Gil} 金币。");
        }
        return true;
    }

    internal bool Inspect(FerryLeg info, bool paidAllowed, out FerryDock dock, bool allowArrival = false, nint existingWindow = 0, bool passive = false)
    {
        dock = null!;
        if (leg != null || Unsafe() || Loading() ||
            client.TerritoryType != info.Territory && (!passive || client.TerritoryType != info.DestinationZone) ||
            objects.LocalPlayer is not { IsDead: false, EntityId: not 0 } me ||
            data.GetExcelSheet<Warp>().GetRowOrDefault(info.Warp) is not { } warp ||
            data.GetExcelSheet<ENpcBase>().GetRowOrDefault(info.Npc) is not { } owner ||
            data.GetExcelSheet<ENpcResident>().GetRowOrDefault(info.Npc) is not { } npcRow ||
            FerryTicket.Resolve(info, npcRow, owner, warp, paidAllowed) is not { } fare) return false;
        if (passive || info.Reached(client.TerritoryType, me.Position))
        {
            if (!passive && !allowArrival) return false;
            dock = new(me.EntityId, 0, default, 0, fare);
            return true;
        }
        if (!info.AtSource(me.Position) || me.IsCasting || !Funds(info, out var funds)) return false;
        if (existingWindow == 0)
        {
            if (!ClearDock()) return false;
        }
        else
        {
            var addon = gui.GetAddonByName("SelectYesno");
            if (addon.IsNull || addon.Address != existingWindow || addon.Name != "SelectYesno" || ManualInput()) return false;
        }
        foreach (var obj in objects)
        {
            if (obj.BaseId != info.Npc || existingWindow == 0 && !obj.IsTargetable || obj.ObjectKind != ObjectKind.EventNpc ||
                obj.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue || obj.Address == 0 ||
                !(Vector3.DistanceSquared(info.Source, obj.Position) <= 9)) continue;
            if (dock != null) { dock = null!; return false; }
            dock = new(me.EntityId, obj.GameObjectId, obj.Position, funds, fare);
        }
        return dock != null;
    }

    internal void Take(FerryLeg info, FerryDock dock, long now)
    {
        Reset();
        leg = info;
        ticket = dock.Ticket;
        player = dock.Player;
        balance = dock.Balance;
        npc = dock.Npc;
        BoardingPoint = dock.Point;
        start = now;
        Note($"已核对航线 {info.Warp}，船员 {info.Npc}，目的地 {ticket.Destination}，报价 {ticket.Gil} 金币。");
    }

    internal static bool Funds(FerryLeg info, out uint gil)
    {
        gil = 0;
        if (info.Gil == 0) return true;
        var bag = InventoryManager.Instance();
        if (bag == null || InventoryManager.MemberFunctionPointers.GetGil == null) return false;
        gil = bag->GetGil();
        return info.Affordable(gil);
    }

    private static bool ManualInput()
    {
        var input = UIInputData.Instance();
        const MouseButtonFlags buttons = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        return input == null || (input->CursorInputs.MouseButtonHeldFlags & buttons) != 0 ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_OK);
    }

    private TicketSource TicketOrigin(FerryLeg info, GameObject* boat, nint current, long now, out string detail)
    {
        var fw = EventFramework.Instance();
        detail = "事件服务不可用";
        if (fw == null)
            return FerryPolicy.Source(info.Warp, 0, 0, false, false, current, handedOff, opened, now - sent);
        var a = fw->EventState1;
        var b = fw->EventState2;
        var scene = fw->SceneGameObjectId.Id;
        var foreign = scene != npc && scene is not (0 or 0xE0000000 or ulong.MaxValue) &&
            objects.SearchById(scene)?.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj;
        var npcMatch = scene == npc || a.ObjectId.Id == npc || b.ObjectId.Id == npc;
        var busy = flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
                   flags[ConditionFlag.Occupied];
        var warpMatch = a.EventId.Id == info.Warp || b.EventId.Id == info.Warp;
        var linked = npcMatch && (busy || warpMatch) ||
            handedOff != 0 && busy && warpMatch && TargetSystem.Instance() != null && TargetSystem.Instance()->Target == boat;
        if (!linked && EventFramework.MemberFunctionPointers.GetEventHandlerById != null)
        {
            var handler = fw->GetEventHandlerById(info.Warp);
            linked = handler != null && handler->Info.EventId.Id == info.Warp &&
                (handler->SceneGameObject == boat || handler->EventGameObject == boat) &&
                (warpMatch || busy && handler->Scene == fw->Scene && handler->SceneGameObject == boat);
        }
        detail = $"事件 {a.EventId.Id}/{b.EventId.Id}，关联船员 {npcMatch}，其他场景对象 {foreign}，占用 {busy}";
        return FerryPolicy.Source(info.Warp, a.EventId.Id, b.EventId.Id, foreign, linked,
            current, handedOff, opened, now - sent);
    }

    internal TravelState Poll(long now)
    {
        if (leg is not { } info || ticket is not { } fare) return TravelState.Blocked;
        if (Unsafe() || now - start > 90_000)
            return Pause("场景变化或候船超时，已停止，不再次购票。");
        if (Loading() || objects.LocalPlayer is not { } me)
        {
            if (sent == 0) return Pause("交互前场景变化，未购票。");
            Note("正在转场，等待核实渡船落点。");
            return TravelState.Waiting;
        }
        if (sent != 0 && confirmed == 0 && (client.TerritoryType != info.Territory ||
            handedOff != 0 && !Visible("SelectYesno"))) observeOnly = true;
        if (me.EntityId != player || me.IsDead || client.TerritoryType != info.Territory &&
            (confirmed == 0 && !observeOnly || client.TerritoryType != info.DestinationZone))
            return Pause("角色或所在地图变化。");
        if (AtDestination(me.Position))
        {
            if (arrived == 0) arrived = now;
            if (now - arrived < 650) return TravelState.Waiting;
            if (Occupied || gui.GameUiHidden || Visible("SelectYesno") ||
                flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78])
            {
                if (now - arrived > 15000) return Pause($"已到{fare.Destination}，交通交互未结束，未重复购票。");
                Note($"已到{fare.Destination}，等待交通交互结束后再继续。");
                return TravelState.Waiting;
            }
            Note($"已核实抵达{fare.Destination}，未重复请求。");
            return TravelState.Arrived;
        }
        arrived = 0;
        if (confirmed != 0)
            return now - confirmed < 45_000 ? TravelState.Waiting : Pause("未核实渡船落点，不重复支付。");

        if (observeOnly)
        {
            if (now - sent > 15_000) return Pause("原窗口已关闭，未观察到原航线落点，未再次付款。");
            Note("原窗口已关闭或更换，等待核对实际落点，不重复确认。");
            return TravelState.Waiting;
        }
        if (ManualInput()) return Pause("检测到手动确认或鼠标输入，交还船票操作。");
        if (!info.AtSource(me.Position) || OtherMenu() || gui.GameUiHidden || flags[ConditionFlag.Mounted] ||
            flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] || flags[ConditionFlag.InFlight] ||
            flags[ConditionFlag.MountOrOrnamentTransition] || flags[ConditionFlag.WatchingCutscene] ||
            flags[ConditionFlag.WatchingCutscene78] || flags[ConditionFlag.Casting] || me.IsCasting ||
            objects.SearchById(npc) is not { ObjectKind: ObjectKind.EventNpc } obj ||
            obj.BaseId != info.Npc || obj.GameObjectId != npc || obj.Address == 0 ||
            sent == 0 && !obj.IsTargetable || !(Vector3.DistanceSquared(obj.Position, BoardingPoint) <= 1) ||
            !(Vector3.Distance(me.Position, obj.Position) <= (handedOff != 0 ? 8f : 3.5f)))
            return Pause("船员、距离或窗口状态不符，保留手动操作。");
        if (!Funds(info, out var current) || balance != current) return Pause("余额变化或低于保留额度，未重复购票。");
        if (sent == 0)
        {
            if (!ClearDock()) return Pause("现场已有对话或交通事件，不接管。");
            var map = AgentMap.Instance();
            if (map == null || map->IsPlayerMoving) { still = 0; return TravelState.Waiting; }
            if (still == 0) still = now;
            if (now - still < 900) return TravelState.Waiting;
            var boat = (GameObject*)obj.Address;
            var service = TargetSystem.Instance();
            if (service == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null ||
                boat->GetGameObjectId().Id != npc || !boat->GetIsTargetable()) return Pause("船员交互入口不可用。");
            sent = now;
            service->InteractWithObject(boat, false);
            Note("已提交一次船员交互，等待核实目的地和票价。");
            return TravelState.Waiting;
        }
        if (now - sent > 9000) return Pause("没有收到可验证的船票确认，未重复点击。");
        var dlg = gui.GetAddonByName("SelectYesno");
        if (dlg.IsNull || !dlg.IsVisible || dlg.Name != "SelectYesno")
        {
            if (asked != 0) observeOnly = true;
            return TravelState.Waiting;
        }
        if (handedOff != 0 && dlg.Address != handedOff || question != 0 && dlg.Address != question)
        {
            observeOnly = true;
            return TravelState.Waiting;
        }
        var unit = (AtkUnitBase*)dlg.Address;
        var dialog = (AddonSelectYesno*)unit;
        if (!unit->IsReady || unit->UiFlagsHideCount != 0 || unit->Alpha == 0 ||
            dialog->PromptText == null) return TravelState.Waiting;
        var text = dialog->PromptText->NodeText.AsSpan();
        if (text.Length == 0) return TravelState.Waiting;
        if (text.Length > 1024 || !fare.Exact(new ReadOnlySeStringSpan(text).ToString()))
            return Pause("弹窗与国服航线或票价不符，不点确认。");
        var source = TicketOrigin(info, (GameObject*)obj.Address, dlg.Address, now, out var detail);
        if (source is TicketSource.Missing or TicketSource.Conflict)
            return source == TicketSource.Missing && now - sent < 2500 ? TravelState.Waiting :
                Pause($"船票来源缺失或冲突，未付款。{detail}。");
        if (asked == 0)
        {
            asked = now;
            question = dlg.Address;
            var proof = source == TicketSource.Route ? "本次 MTR 行程交还的原票" :
                source == TicketSource.Interaction ? "本次船员交互新开的船票" : "游戏事件";
            Note($"已匹配{proof}，{fare.Destination} {fare.Gil} 金币。{detail}。");
            return TravelState.Waiting;
        }
        var yes = dialog->YesButton;
        var enabled = yes != null && yes->IsEnabled && yes->OwnerNode != null && yes->OwnerNode->AtkResNode.IsVisible();
        if (!FerryPolicy.TryConsume(ref confirmed, asked, now,
            DailyEnabled?.Invoke("FasterTerritoryTransport") == true, enabled)) return TravelState.Waiting;
        // Same SelectYesno callback as the local route provider.
        unit->FireCallbackInt(0);
        Note($"已提交一次前往{fare.Destination}的确认，报价 {fare.Gil} 金币，等待实际抵达。");
        return TravelState.Waiting;
    }
}

