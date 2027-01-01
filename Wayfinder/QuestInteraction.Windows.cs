using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

internal enum WindowExit { Keep, Close, Panel, Back, No, CancelRequest, DeclineTrade, EndTalk, Inventory }

// The game can swap a menu and its underlying Talk without ending the
// interaction. Do not treat a change of window type as a new interaction.
internal readonly record struct ExitPage(uint First, uint Second, ulong Actor, int Scene,
    string Window, ushort Unit, int Content);

internal sealed class WindowExitWatch
{
    private readonly Dictionary<ExitPage,long> requested = [];
    private ExitPage? candidate;
    private long appeared, lastRequest, quiet;
    internal bool Pending => requested.Count != 0 || candidate != null;
    internal string? Waiting { get; private set; }

    internal void Interrupt()
    {
        candidate = null;
        Waiting = null;
    }

    private bool AlreadySent(ExitPage page, long now)
    {
        Waiting = null;
        if (!requested.TryGetValue(page, out var sent)) return false;
        if (now - sent >= 3000) Waiting = $"{page.Window} 仍在显示，已让出窗口操作。页面变化后自动继续。";
        return true;
    }

    internal bool Stable(ExitPage page, long now)
    {
        quiet = 0;
        if (AlreadySent(page, now)) return false;
        if (candidate != page)
        {
            candidate = page;
            appeared = now;
            return false;
        }
        return now - appeared >= 350;
    }

    internal bool Claim(ExitPage page, long now)
    {
        if (AlreadySent(page, now) || requested.Count != 0 && now - lastRequest < 650) return false;
        requested.Add(page, now);
        candidate = null;
        quiet = 0;
        lastRequest = now;
        return true;
    }

    internal void Observe(bool occupied, long now)
    {
        if (occupied) { quiet = 0; return; }
        Interrupt();
        if (quiet == 0) quiet = now;
        else if (now - quiet >= 450) Reset();
    }

    internal void Reset()
    {
        Interrupt();
        requested.Clear();
        quiet = appeared = lastRequest = 0;
    }
}

internal static class TaskWindows
{
    internal static bool ReceivesInput(bool dispatch, bool dragging, int blockers, bool ignores, bool allowed) =>
        dispatch && !dragging && blockers == 0 && !ignores && allowed;
    internal static readonly string[] Bags = ["Inventory", "InventoryLarge", "InventoryExpansion"];

    // Modal controls precede their underlying menu. Never synthesize Escape
    // or click through an arbitrary selection to get back to the field.
    internal static readonly string[] Names =
    [
        "SelectYesno", "SelectYesNo", "SelectOk", "InputString", "InputNumeric",
        "Request", "RequestItem", "Trade", "JournalAccept", "JournalResult",
        "SelectIconString", "SelectString", "SelectString2", "SelectIconString2",
        "Shop", "InclusionShop", "ShopExchangeCurrency", "ShopExchangeItem", "CurrencyExchange",
        "RetainerList", "HousingSelectBlock", "WorldTravelSelect", "TelepotTown", "Talk",
        "Teleport", "AreaMap", "JournalDetail", "Journal", "ContentsFinder", "ArmouryBoard",
        ..Bags, "Character", "ActionMenu", "MountNote"
    ];

    internal static WindowExit Action(string name,bool currentEvent,bool travelling)
    {
        if(!Names.Contains(name)) return WindowExit.Keep;
        if(name is "Teleport" or "AreaMap" or "Journal" or "JournalDetail" or "ContentsFinder" or
            "ArmouryBoard" or "Character" or "ActionMenu" or "MountNote") return WindowExit.Panel;
        if(travelling || currentEvent) return WindowExit.Keep;
        if(Bags.Contains(name)) return WindowExit.Inventory;
        return name switch
        {
            "SelectYesno" => WindowExit.No,
            "Request" => WindowExit.CancelRequest,
            "Trade" => WindowExit.DeclineTrade,
            "SelectString" or "SelectIconString" => WindowExit.Back,
            "Talk" => WindowExit.EndTalk,
            _ => WindowExit.Close
        };
    }
}

internal sealed unsafe partial class QuestInteraction
{
    // Verify the event rather than treating every Occupied flag as a ferry
    // or every NPC menu as dialogue belonging to the selected quest.
    internal bool TaskEvent(uint quest,ulong target)
    {
        if(quest is <=0x10000 or >0x1ffff) return false;
        var native=OfferEvent();
        if(native!=0) return native==quest;
        if(active?.Id==quest || Conditions?[ConditionFlag.OccupiedInQuestEvent]==true) return true;
        if(target is 0 or 0xE0000000 or ulong.MaxValue) return false;
        var fw=EventFramework.Instance();
        return fw!=null && (fw->SceneGameObjectId.Id==target || fw->EventState1.ObjectId.Id==target ||
            fw->EventState2.ObjectId.Id==target);
    }

    private long inspectAt,closeAgain;
    private readonly WindowExitWatch exits = new();
    internal string? ExitWait => exits.Waiting;
    internal void ObserveWindowExit(long now)
    {
        if (exits.Pending)
            exits.Observe(InEvent || Find("Talk") != null || OfferListVisible, now);
    }
    private bool waitingForWindow;
    private (string Name,uint Id) lastClose;
    internal void ResetWindows()
    {
        exits.Reset();
        lastClose=default;
        waitingForWindow=false;
        inspectAt=closeAgain=0;
    }

    internal bool ClearWindows(long now,uint quest,ulong target,bool travelling,out string? closed)
    {
        closed=null;
        if(now<inspectAt) return waitingForWindow;
        inspectAt=now+160;
        waitingForWindow=false;
        bool? current=null;
        foreach(var name in TaskWindows.Names)
        {
            var unit=Find(name);
            if(unit==null) continue;
            current??=TaskEvent(quest,target);
            var action=TaskWindows.Action(name,current.Value,travelling);
            if(action==WindowExit.Keep)
            {
                // The event runner owns this foreground window. A disabled
                // journal or map underneath it must not preempt the runner.
                exits.Interrupt();
                return false;
            }
            if(action==WindowExit.Inventory && now<inventoryBackoff) continue;
            waitingForWindow=true;
            if(ReadInput()!=InputState.Clear) { exits.Interrupt(); return true; }
            if(!ReadyDialogue(unit) || unit->Id==0 || !CanDismiss(unit))
            {
                exits.Interrupt();
                if (action == WindowExit.Inventory) inventoryBackoff = now + 2500;
                if (action is WindowExit.Inventory or WindowExit.Panel)
                    return waitingForWindow = false;
                return true;
            }
            var key=(name,(uint)unit->Id);
            if(key==lastClose && now<closeAgain) return true;
            if(Find(name)!=unit || !ReadyDialogue(unit) || !CanDismiss(unit)) return true;
            if (action is WindowExit.Back or WindowExit.EndTalk)
            {
                if (!ExitIdentity(unit, action, out var page)) { exits.Interrupt(); return true; }
                if (!exits.Stable(page, now)) return true;
            }
            bool sent=action==WindowExit.Inventory ? RequestInventoryClose(name,unit,now) : Dismiss(unit,action);
            if(action==WindowExit.Inventory && !sent && !WatchingInventory)
            {
                // A modal, unavailable agent or concurrent layout change must
                // not keep the task runner inside the window scan forever.
                inventoryBackoff=now+2500;
                waitingForWindow=false;
                continue;
            }
            lastClose=key;
            closeAgain=now+(sent?1100:360);
            inspectAt=now+300;
            if(sent) closed=name;
            return true;
        }
        lastClose=default;
        return waitingForWindow;
    }

    // An underlying Talk/menu can still be drawn while a filter or child
    // dialog owns input. Only the top interactable window may be retired.
    private static bool CanDismiss(AtkUnitBase* unit)
    {
        var stage = AtkStage.Instance();
        if (stage == null || unit == null || unit->VirtualTable == null ||
            unit->VirtualTable->ShouldIgnoreInputs == null) return false;
        ref var filter = ref stage->Filter;
        bool allowed = AtkStage.FilterStruct.MemberFunctionPointers.CanAddonReceiveInput != null
            ? filter.CanAddonReceiveInput(unit)
            : filter.NumActiveFilters == 0 && filter.NumActiveSystemFilters == 0 &&
              filter.NumActiveScreenFrames == 0 && filter.AdditionalFilterAddonId == 0;
        return TaskWindows.ReceivesInput(stage->CanDispatchEvents, stage->DragDropManager.IsDragging,
            unit->NumBlockingAddons, unit->ShouldIgnoreInputs(), allowed);
    }

    // The native inventory controller owns all three layouts. Closing the addon
    // alone can leave that controller and the visible window out of sync.
    private readonly record struct Bag(string Name, ushort Id, nint Address)
    {
        internal bool Matches(AtkUnitBase* unit) =>
            unit != null && Address == (nint)unit && Id != 0 && Id == unit->Id;
    }

    private readonly record struct InventoryCheck(Bag Bag, long At, string Origin, bool Before);
    private InventoryCheck? inventoryCheck;
    private long inventoryBackoff, inventoryPoll, inventoryReport;
    internal bool WatchingInventory => inventoryCheck != null;
    internal void CancelInventoryObservation() => inventoryCheck = null;

    private static UIModule* InventoryUi()
    {
        var ui = UIModule.Instance();
        return ui == null || ui->VirtualTable == null || ui->VirtualTable->IsInventoryOpen == null ||
            ui->VirtualTable->CloseInventory == null ? null : ui;
    }

    private bool OtherBag(string name)
    {
        foreach (var layout in TaskWindows.Bags)
            if (layout != name && Find(layout) != null) return true;
        return false;
    }

    private bool InventoryBlocked(AtkUnitBase* unit)
    {
        if (!ReadyDialogue(unit) || unit->NumBlockingAddons != 0 || InEvent || Accepting || UnsafeScene())
            return true;
        var stage = AtkStage.Instance();
        if (stage == null || stage->DragDropManager.IsDragging) return true;
        foreach (var name in Protected)
            if (Find(name) != null) return true;
        return Find("ContextMenu") != null || Find("ContextIconMenu") != null || Find("RetainerList") != null;
    }

    private bool RequestInventoryClose(string name, AtkUnitBase* unit, long now)
    {
        if (inventoryCheck != null) return false;
        if (OtherBag(name) || InventoryBlocked(unit))
        {
            InventoryLog(now, $"{name} · 任务自动关闭未提交 · 正在交互、拖拽或切换布局", false);
            return false;
        }
        var ui = InventoryUi();
        if (ui == null)
        {
            InventoryLog(now, $"{name} · 任务自动关闭未提交 · 库存控制器未就绪", true);
            return false;
        }
        var bag = new Bag(name, unit->Id, (nint)unit);
        var open = ui->IsInventoryOpen();
        if (!CloseBag(ui, bag, open, out var route))
        {
            InventoryLog(now, $"{name} · 任务自动关闭未提交 · 库存开启 {open}，未能核实窗口代理", true);
            return false;
        }
        inventoryCheck = new(bag, now, "任务自动关闭 · " + route, open);
        inventoryPoll = now + 60;
        return true;
    }

    private bool CloseBag(UIModule* ui, Bag bag, bool open, out string route)
    {
        route = "库存接口";
        var agent = AgentInventory.Instance();
        if (agent == null || agent->VirtualTable == null || agent->VirtualTable->GetAddonId == null) return false;
        var bound = agent->GetAddonId();
        if (bound != 0 && bound != bag.Id || !bag.Matches(Find(bag.Name))) return false;
        if (open) ui->CloseInventory();
        else
        {
            // A visible orphan can survive an older addon-only close. Never
            // hide another panel or issue a toggle that could reopen a bag.
            if (bound != bag.Id || agent->VirtualTable->Hide == null) return false;
            route = "库存状态错位，通知原窗口代理";
            agent->Hide();
        }
        return true;
    }

    internal void ObserveInventory(long now, bool available)
    {
        if (!available)
        {
            CancelInventoryObservation();
            return;
        }
        if (inventoryCheck is not { } check || now < inventoryPoll) return;
        inventoryPoll = now + 80;
        var ui = InventoryUi();
        if (ui == null) { inventoryCheck = null; return; }
        var unit = Find(check.Bag.Name);
        var open = ui->IsInventoryOpen();
        var other = OtherBag(check.Bag.Name);
        var changed = other || unit != null && !check.Bag.Matches(unit);
        var closed = unit == null && !other && !open;
        if (!closed && !changed && now - check.At < 1050) return;
        inventoryCheck = null;
        if (!closed && !changed) inventoryBackoff = now + 5000;
        var result = closed ? "已核实关闭" : changed ? "窗口已更换，结束观察" : "未核实关闭";
        var detail = $"{check.Bag.Name} · {check.Origin} · {result} · 库存开启 {check.Before} → {open} · 窗口可见 {unit != null}";
        InventoryLog(now, detail, !closed && !changed);
    }

    private void InventoryLog(long now, string detail, bool fault)
    {
        if (now < inventoryReport && detail == lastInventoryReport) return;
        lastInventoryReport = detail;
        inventoryReport = now + (fault ? 2500 : 400);
        if (Diagnostics?.Invoke() != false) log.Information("[WAYFINDER] 背包回读 · {Detail}", detail);
#if JOURNAL
        global::JourneyJournal.Note("背包回读", detail, fault, source: "Wayfinder");
#endif
    }

    private string? lastInventoryReport;

    private bool ExitIdentity(AtkUnitBase* unit, WindowExit action, out ExitPage page)
    {
        page = default;
        var fw = EventFramework.Instance();
        if (fw == null || unit == null || unit->Id == 0 || Find("CutSceneSelectString") != null ||
            Find("ContextMenu") != null || Find("ContextIconMenu") != null || UnsafeScene()) return false;
        var name = unit->NameString;
        if (Find(name) != unit) return false;
        int hash;
        if (action == WindowExit.EndTalk)
        {
            if (name != "Talk" || !InEvent || !ResumeTalk) return false;
            hash = PageHash((AddonTalk*)unit);
            if (hash == 0) return false;
        }
        else
        {
            if (name is not ("SelectString" or "SelectIconString") || Blocker() != null ||
                Find("JournalResult") != null || Find(name == "SelectString" ? "SelectIconString" : "SelectString") != null)
                return false;
            // An unreadable list is never proof for a selection. The existing
            // timed-out return path may still back out of this exact menu.
            hash = ReadOfferList(unit, name == "SelectIconString", out _)?.Hash ?? 0;
        }
        var first = fw->EventState1;
        var second = fw->EventState2;
        var actor = fw->SceneGameObjectId.Id;
        if (actor is 0 or 0xE0000000 or ulong.MaxValue)
            actor = first.EventId.Id != 0 ? first.ObjectId.Id : second.ObjectId.Id;
        page = new(first.EventId.Id, second.EventId.Id, actor, fw->Scene, name, unit->Id, hash);
        return true;
    }

    private bool Dismiss(AtkUnitBase* unit,WindowExit action)
    {
        if (!ReadyDialogue(unit) || !CanDismiss(unit) || ReadInput() != InputState.Clear) return false;
        if (action is WindowExit.Back or WindowExit.EndTalk)
        {
            if (!ExitIdentity(unit, action, out var page) || !exits.Claim(page, Environment.TickCount64))
                return false;
            // Claim before dispatch: a menu callback can synchronously close
            // its addon, swap scenes or reveal the existing Talk underneath.
            var before = HudInputSample();
            bool sent;
            if (action == WindowExit.Back) sent = unit->FireCallbackInt(-1);
            else
            {
                // Never force-close Talk on behalf of a service event. End a
                // verified DefaultTalk, otherwise use the normal page path.
                sent = EndOtherTalk() || Advance(unit, page.Content);
            }
            if (Diagnostics?.Invoke() == true)
                log.Information("[WAYFINDER] 退出核对 {Window} 事件 {First}/{Second} 场景 {Scene} 返回 {Sent} 热键栏阻塞 {Before}→{After}",
                    page.Window, page.First, page.Second, page.Scene, sent, before, HudInputSample());
            return sent;
        }
        switch(action)
        {
            case WindowExit.No: return CancelControl(unit,((AddonSelectYesno*)unit)->NoButton);
            case WindowExit.CancelRequest: return CancelControl(unit,((AddonRequest*)unit)->CancelButton);
            case WindowExit.DeclineTrade:
                var manager=InventoryManager.Instance();
                if(manager==null || InventoryManager.MemberFunctionPointers.RefuseTrade==null ||
                    (int)manager->TradeLocalState is <2 or >5 || manager->TradePartnerEntityId is 0 or 0xE0000000)
                    return false;
                manager->RefuseTrade();
                return true;
            case WindowExit.Panel:
                unit->Close(true);
                return true;
            case WindowExit.Close:
                unit->FireCloseCallback();
                return true;
            default: return false;
        }
    }

    private int HudInputSample()
    {
        var bar = Find("_ActionBar");
        return bar == null ? -1 : bar->NumBlockingAddons;
    }

    private bool EndOtherTalk()
    {
        if(EventFramework.MemberFunctionPointers.GetEventHandlerById==null) return false;
        var fw=EventFramework.Instance();
        if(fw==null) return false;
        var a=fw->EventState1;
        var b=fw->EventState2;
        if(a.EventId.Id!=0 && b.EventId.Id!=0 && a.EventId.Id!=b.EventId.Id) return false;
        var ev=a.EventId.Id!=0?a:b;
        if(ev.EventId.ContentId!=EventHandlerContent.DefaultTalk) return false;
        var id=fw->SceneGameObjectId.Id;
        if(id is 0 or 0xE0000000 or ulong.MaxValue) id=ev.ObjectId.Id;
        if(objects.SearchById(id) is not {Address:not 0,ObjectKind:ObjectKind.EventNpc} npc) return false;
        var handler=fw->GetEventHandlerById(ev.EventId.Id);
        if(handler==null || handler->Info.EventId.Id!=ev.EventId.Id || handler->Scene!=fw->Scene ||
            (nint)handler->EventGameObject!=npc.Address && (nint)handler->SceneGameObject!=npc.Address ||
            handler->VirtualTable==null || handler->VirtualTable->CancelInteraction==null) return false;
        handler->CancelInteraction();
        return true;
    }

    private static bool CancelControl(AtkUnitBase* unit,AtkComponentButton* button)
    {
        if(button==null || !button->IsEnabled || button->OwnerNode==null ||
            !button->OwnerNode->AtkResNode.IsVisible()) return false;
        var evt=button->OwnerNode->AtkResNode.AtkEventManager.Event;
        for(int i=0;evt!=null && i<16;i++,evt=evt->NextEvent)
        {
            if(evt->Listener!=(AtkEventListener*)unit ||
               evt->State.EventType is not (AtkEventType.ButtonClick or AtkEventType.MouseClick)) continue;
            unit->ReceiveEvent(evt->State.EventType,(int)evt->Param,evt,null);
            return true;
        }
        return false;
    }
}
