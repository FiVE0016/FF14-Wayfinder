using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace LocalToolkit;

internal static unsafe class InventoryCloseButton
{
    internal static readonly string[] Panels = ["InventoryExpansion", "InventoryLarge", "Inventory"];

    internal static (bool Down, bool Up, Vector2 Local) NativeEdges()
    {
        var fw = ClientFramework.Instance();
        var ui = UIInputData.Instance();
        if (fw == null || ui == null || !fw->CursorInputs.IsGameWindowFocused) return default;
        ref var raw = ref fw->CursorInputs;
        ref var input = ref ui->CursorInputs;
        return (((raw.MouseButtonPressedFlags | input.MouseButtonPressedFlags) & MouseButtonFlags.LBUTTON) != 0,
            ((raw.MouseButtonReleasedFlags | input.MouseButtonReleasedFlags) & MouseButtonFlags.LBUTTON) != 0,
            new(raw.PositionX, raw.PositionY));
    }

    internal static AtkResNode* Collision(AtkUnitBase* unit, out bool enabled)
    {
        enabled = false;
        var window = unit->WindowNode;
        if (window == null || window->Component == null || AtkComponentBase.MemberFunctionPointers.GetComponentType == null ||
            window->Component->GetComponentType() != ComponentType.Window) return null;
        var node = Find(window->Component, 7);
        // Type is the raw ULD ID (1002 in all three CN layouts). The enum
        // value Component (10000) belongs to normalized GetNodeType().
        if (node == null || (ushort)node->Type < 1000) return null;
        var button = (AtkComponentButton*)((AtkComponentNode*)node)->Component;
        if (button == null || button->OwnerNode != (AtkComponentNode*)node || button->GetComponentType() != ComponentType.Button) return null;
        var hit = Find(&button->AtkComponentBase, 3);
        if (hit == null || hit->Type != NodeType.Collision) return null;
        enabled = Visible(&window->AtkResNode) && Visible(node) && button->IsEnabled;
        return hit;
    }

    internal static bool Contains(AtkResNode* hit, Vector2 local, float margin = 0)
    {
        if (hit == null) return false;
        var extent = new Vector2(hit->Width * hit->Transform.M11, hit->Height * hit->Transform.M22);
        var delta = local - new Vector2(hit->ScreenX, hit->ScreenY);
        return extent.X is > 0 and <= 256 && extent.Y is > 0 and <= 256 &&
            delta.X >= -margin && delta.Y >= -margin && delta.X < extent.X + margin && delta.Y < extent.Y + margin;
    }

    // CN inventory ULDs use different top-level window IDs (146/75/21).
    // Inside each Window, button 7 owns collision node 3. Read its transformed
    // bounds on demand so HUD scale, layout and window moves need no calibration.
    internal static string? HitTest(IGameGui gui, Vector2 mouse) => HitTest(gui, mouse, out _);

    internal static string? HitTest(IGameGui gui, Vector2 mouse, out nint collision)
    {
        collision = 0;
        var view = ImGui.GetMainViewport();
        var local = mouse - view.Pos;
        if (!(local.X >= 0 && local.Y >= 0 && local.X < view.Size.X && local.Y < view.Size.Y) ||
            gui.GameUiHidden || AtkComponentBase.MemberFunctionPointers.GetComponentType == null) return null;
        foreach (var name in Panels)
        {
            var addon = gui.GetAddonByName(name);
            if (addon.Address == 0 || !addon.IsReady || !addon.IsVisible) continue;
            var hit = Collision((AtkUnitBase*)addon.Address, out var enabled);
            if (!enabled || !Contains(hit, local)) continue;
            collision = (nint)hit;
            return name;
        }
        return null;
    }

    private static bool Visible(AtkResNode* node) => node != null && (node->NodeFlags & NodeFlags.Visible) != 0;

    // Query the game's own hit test without dispatching any mouse or UI event.
    internal static string Describe(AtkUnitBase* unit, AtkResNode* hit)
    {
        var window = unit->WindowNode;
        if (window == null || window->Component == null) return "无窗口组件";
        var node = Find(window->Component, 7);
        if (node == null || hit == null) return "无关闭按钮或碰撞节点";
        var ui = UIModule.Instance();
        var open = ui != null && ui->VirtualTable != null && ui->VirtualTable->IsInventoryOpen != null && ui->IsInventoryOpen();
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventory.Instance();
        var bound = agent != null && agent->VirtualTable != null && agent->VirtualTable->GetAddonId != null ? agent->GetAddonId() : 0;
        var registered = false;
        if (unit->CollisionNodeList != null && unit->CollisionNodeListCount <= 1024)
            for (int i = 0; i < unit->CollisionNodeListCount; ++i)
                if (unit->CollisionNodeList[i] == hit) { registered = true; break; }
        var center = new Vector2(hit->ScreenX + hit->Width * hit->Transform.M11 / 2,
            hit->ScreenY + hit->Height * hit->Transform.M22 / 2);
        var stage = AtkStage.Instance();
        var mgr = stage == null ? null : (AtkUnitManager*)stage->RaptureAtkUnitManager;
        var owner = "未查询";
        if (mgr != null && mgr->VirtualTable != null && mgr->VirtualTable->GetAddonCollision != null &&
            center.X is >= 0 and <= short.MaxValue && center.Y is >= 0 and <= short.MaxValue)
        {
            AddonCollision at = default;
            mgr->GetAddonCollision(&at, (short)center.X, (short)center.Y);
            owner = at.UnitBase == null ? "无" : at.UnitBase != unit ? at.UnitBase->NameString :
                (nint)at.CollisionNode == (nint)hit ? "原生关闭键" : $"背包其他节点 {((nint)at.CollisionNode == 0 ? 0 : at.CollisionNode->NodeId)}";
        }
        var root = unit->RootNode;
        var right = root->ScreenX + root->Width * root->Transform.M11 - center.X;
        var top = center.Y - root->ScreenY;
        return $"窗口 {window->NodeId}/{window->Type}，按钮 {node->NodeId}/{node->Type}，库存开启 {open}，绑定 {bound == unit->Id}，" +
            $"注册 {registered}，中心距右上 {right:F1}/{top:F1}，原生命中 {owner}，事件 {Events(hit)} / {Events(node)}";
    }

    private static string Events(AtkResNode* node)
    {
        var result = new List<string>();
        for (var e = node->AtkEventManager.Event; e != null && result.Count < 16; e = e->NextEvent)
            result.Add(e->State.EventType.ToString());
        return result.Count == 0 ? "无" : string.Join(",", result);
    }

    private static AtkResNode* Find(AtkComponentBase* component, uint id)
    {
        ref var layout = ref component->UldManager;
        if (layout.NodeList == null || layout.NodeListCount > 128) return null;
        for (int i = 0; i < layout.NodeListCount; i++)
        {
            var node = layout.NodeList[i];
            if (node != null && node->NodeId == id) return node;
        }
        return null;
    }
}
