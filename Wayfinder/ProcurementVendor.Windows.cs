using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

internal sealed unsafe partial class ProcurementVendor
{
    private AtkUnitBase* Find(string name)
    {
        var ui = gui.GetAddonByName(name);
        return ui.IsNull || !ui.IsVisible || ui.Name != name ? null : (AtkUnitBase*)ui.Address;
    }

    private static bool Ready(AtkUnitBase* unit) =>
        unit != null && unit->IsReady && unit->UiFlagsHideCount == 0 && unit->Alpha != 0 &&
        unit->RootNode != null && unit->RootNode->IsVisible();

    private GameObject* LiveActor()
    {
        if (actor == 0 || client.TerritoryType != active.Zone ||
            objects.SearchById(actor) is not { Address: not 0 } obj || obj.BaseId != active.Npc ||
            obj.GameObjectId != actor) return null;
        return (GameObject*)obj.Address;
    }

    private bool Linked(uint id) => id != 0 && (id == active.Shop || id == active.Path.Entry || id == active.Path.Via);

    private bool OwnsScene()
    {
        var fw = EventFramework.Instance();
        if (fw == null || LiveActor() == null) return false;
        var a = fw->EventState1;
        var b = fw->EventState2;
        return (Linked(a.EventId.Id) && (a.ObjectId.Id == actor || fw->SceneGameObjectId.Id == actor)) ||
               (Linked(b.EventId.Id) && (b.ObjectId.Id == actor || fw->SceneGameObjectId.Id == actor));
    }

    private ShopEventHandler* Handler(AtkUnitBase* shop)
    {
        var npc = LiveActor();
        if (npc == null || shop == null) return null;
        var proxy = ShopEventHandler.AgentProxy.Instance();
        if (proxy == null || proxy->Handler == null || proxy->AddonId != 0 && proxy->AddonId != shop->Id) return null;
        var handler = proxy->Handler;
        return handler->SceneGameObject == npc || handler->EventGameObject == npc || OwnsScene() ? handler : null;
    }

    private Result Menu(AtkUnitBase* panel, bool icon, long now)
    {
        if (!Ready(panel)) return Result.Waiting;
        var popup = icon ? &((AddonSelectIconString*)panel)->PopupMenu.PopupMenu :
            &((AddonSelectString*)panel)->PopupMenu.PopupMenu;
        var list = popup->List;
        if (list == null) return Result.Waiting;
        var count = list->GetItemCount();
        if (count is < 1 or > 32) return Result.Waiting;
        var npc = LiveActor();
        if (npc == null) return Skip("商人已离开。");
        var selector = EventHandlerSelector.Instance();
        var choice = -1;
        var eventId = 0u;
        if (selector != null && selector->Target == npc && selector->AddonId == panel->Id &&
            selector->OptionsCount > 0 && selector->OptionsCount <= selector->Options.Length)
        {
            // GlobalIndex belongs to this live menu. LocalIndex and ENpcData
            // slots also include entries hidden by unlocks and other events.
            foreach (ref var option in selector->Options[..selector->OptionsCount])
            {
                if (option.Handler == null || !Linked(option.Handler->Info.EventId.Id)) continue;
                if (choice != -1 || (uint)option.GlobalIndex >= (uint)count)
                    return Skip("商店入口重复或菜单行号不匹配。");
                choice = option.GlobalIndex;
                eventId = option.Handler->Info.EventId.Id;
            }
        }
        else if (OwnsScene())
        {
            // A nested TopicSelect may own its own popup instead of the NPC
            // selector. Match one exact localized shop or category title.
            for (var i = 0; i < count; i++)
            {
                var p = popup->EntryNames != null && popup->EntryCount == count
                    ? popup->EntryNames[i].Value : null;
                if (p == null && list->ItemRendererList != null) p = list->GetItemLabel(i).Value;
                if (p == null) continue;
                var line = MemoryHelper.ReadSeStringNullTerminated((nint)p).TextValue.Trim();
                if (line.Length == 0 || line != active.Path.Label && line != active.Path.Menu) continue;
                if (choice != -1) return Skip("当前菜单有多个同名入口。");
                choice = i;
                eventId = line == active.Path.Label ? active.Shop : active.Path.Entry;
            }
        }
        if (choice < 0) return Wait("正在核对商人菜单入口。");
        if (list->GetItemDisabledState(choice)) return Skip("该商店尚未解锁。");
        if (!menus.Add(HashCode.Combine(panel->Id, eventId, count, choice))) return Result.Waiting;
        next = now + 350;
        AtkValue pick = new() { Type = AtkValueType.Int, Int = choice };
        panel->FireCallback(1, &pick, true);
        Note("选择商店入口", $"商人 {active.Npc} 事件 {eventId} 菜单第 {choice + 1} 行");
        return Wait("等待商人打开商品列表。");
    }

    private void Advance(AtkUnitBase* talk)
    {
        var stage = AtkStage.Instance();
        if (stage == null) return;
        AtkEvent click = new()
        {
            Listener = (AtkEventListener*)talk, Target = &stage->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)0x84 }
        };
        AtkEventData args = default;
        var page = Text(((AddonTalk*)talk)->AtkTextNode228);
        if (page.Length == 0) return;
        foreach (var type in new[] { AtkEventType.MouseDown, AtkEventType.MouseClick, AtkEventType.MouseUp })
        {
            if (Find("Talk") != talk || !Ready(talk) || Text(((AddonTalk*)talk)->AtkTextNode228) != page) break;
            talk->ReceiveEvent(type, 0, &click, &args);
        }
    }

    private static string Text(AtkTextNode* node)
    {
        if (node == null) return "";
        var bytes = node->NodeText.AsSpan();
        return bytes.Length is > 0 and <= 2048 ? new ReadOnlySeStringSpan(bytes).ToString().Trim() : "";
    }

    private Result Pending(Offer offer, int quantity, uint limit, long now)
    {
        if (confirmed || active != offer || client.TerritoryType != active.Zone ||
            now - submitted > 6000 || quantity < SubmittedQuantity || active.Price > limit) return Result.Submitted;
        var yes = (AddonSelectYesno*)Find("SelectYesno");
        if (yes == null) return now - submitted < 1500 ? Result.Waiting : Result.Submitted;
        if (!Ready((AtkUnitBase*)yes) || yes->YesButton == null || !yes->YesButton->IsEnabled ||
            yes->YesButton->OwnerNode == null || !yes->YesButton->OwnerNode->AtkResNode.IsVisible())
            return Result.Waiting;
        if (!OurPrompt(yes) || !Affordable(SubmittedQuantity))
            return Wait("确认内容与本次购买不符，等待回读。");
        confirmed = true;
        yes->FireCallbackInt(0);
        Note("确认金币商店购买", $"物品 {active.Item} 数量 {SubmittedQuantity} 总价 {(ulong)active.Price * (uint)SubmittedQuantity}");
        Status = "已确认购买，等待背包更新。";
        return Result.Submitted;
    }

    private bool OurPrompt(AddonSelectYesno* yes)
    {
        var handler = Handler(Find("Shop"));
        if (handler == null || handler->WaitingForSellConfirm || handler->IsTradingWithRetainer ||
            !Match(handler, out var visible, out var actual) || shownIndex != visible || actual != itemIndex ||
            handler->TransactionType != 1 || handler->TransactionItemId != active.Item ||
            handler->TransactionItemCount != SubmittedQuantity || handler->BuyItemIndex != actual)
            return false;
        var prompt = Text(yes->PromptText);
        if (prompt.Length == 0) return false;
        var name = data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(active.Item).Name.ToString();
        var total = (ulong)active.Price * (uint)SubmittedQuantity;
        if (ExactPrompt(prompt, name, SubmittedQuantity, total)) return true;
        // Equipment and bait can instead display a fixed suitability warning
        // without item parameters. The live transaction above is mandatory.
        var warnings = data.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
        foreach (var id in new uint[] { 1939, 1962, 1979, 4937 })
            if (warnings.GetRowOrDefault(id)?.Text.ToString().Trim() == prompt) return true;
        return false;
    }

    internal static bool ExactPrompt(string text, string name, int count, ulong total)
    {
        if (name.Length == 0 || count is < 1 or > 99 || total == 0) return false;
        var clean = text.Replace(",", "").Replace("，", "").Replace("\uE049", "").Replace(" ", "");
        return clean == $"确定要以{total}的价格购买{name}×{count}吗？" ||
            clean == $"确定要以{total}金币的价格购买{name}×{count}吗？";
    }

    internal void Stop()
    {
        try
        {
            if (actor == 0) return;
            var yes = (AddonSelectYesno*)Find("SelectYesno");
            if (yes != null && SubmittedQuantity != 0 && !confirmed && OurPrompt(yes)) yes->FireCallbackInt(1);
            var shop = Find("Shop");
            if (Handler(shop) != null) shop->Close(true);
            else
            {
                var selector = EventHandlerSelector.Instance();
                foreach (var name in new[] { "SelectString", "SelectIconString", "Talk" })
                {
                    var panel = Find(name);
                    if (panel != null && (OwnsScene() || selector != null && selector->AddonId == panel->Id &&
                        selector->Target != null && selector->Target == LiveActor()))
                    { panel->Close(true); break; }
                }
            }
        }
        catch (Exception error) { log.Warning(error, "[采购] 未能关闭本次商店界面。"); }
        finally
        {
            active = default;
            actor = 0;
            submitted = started = next = 0;
            SubmittedQuantity = 0;
            confirmed = false;
            menus.Clear();
        }
    }
}
