using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

internal enum WindowExit { Keep, Close, Panel, Back, No, CancelRequest, DeclineTrade, EndTalk }

internal static class TaskWindows
{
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
        "Inventory", "InventoryLarge", "InventoryExpansion", "Character", "ActionMenu", "MountNote"
    ];

    internal static WindowExit Action(string name,bool currentEvent,bool travelling)
    {
        if(!Names.Contains(name)) return WindowExit.Keep;
        if(name is "Teleport" or "AreaMap" or "Journal" or "JournalDetail" or "ContentsFinder" or
            "ArmouryBoard" or "Character" or "ActionMenu" or "MountNote") return WindowExit.Panel;
        if(travelling || currentEvent) return WindowExit.Keep;
        return name switch
        {
            "SelectYesno" => WindowExit.No,
            "Request" => WindowExit.CancelRequest,
            "Trade" => WindowExit.DeclineTrade,
            "Inventory" or "InventoryLarge" or "InventoryExpansion" => WindowExit.Panel,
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
    private bool waitingForWindow;
    private (string Name,uint Id) lastClose;
    internal void ResetWindows()
    {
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
            if(action==WindowExit.Keep) continue;
            waitingForWindow=true;
            if(!ReadyDialogue(unit) || unit->Id==0 || ReadInput()!=InputState.Clear) return true;
            var key=(name,(uint)unit->Id);
            if(key==lastClose && now<closeAgain) return true;
            if(Find(name)!=unit || !ReadyDialogue(unit)) return true;
            bool sent=Dismiss(unit,action);
            lastClose=key;
            closeAgain=now+(sent?1100:360);
            inspectAt=now+300;
            if(sent) closed=name;
            return true;
        }
        lastClose=default;
        return false;
    }

    private bool Dismiss(AtkUnitBase* unit,WindowExit action)
    {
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
            case WindowExit.Back:
                unit->FireCallbackInt(-1);
                return true;
            case WindowExit.EndTalk:
                if(EndOtherTalk()) return true;
                goto case WindowExit.Close;
            case WindowExit.Panel:
                unit->Close(true);
                return true;
            case WindowExit.Close:
                unit->FireCloseCallback();
                return true;
            default: return false;
        }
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
