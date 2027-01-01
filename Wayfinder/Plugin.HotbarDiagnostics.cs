using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

public sealed partial class Plugin
{
    private static readonly string[] DiagnosticBars = ["_ActionBar", "_ActionBar01", "_ActionBar02", "_ActionBar03",
        "_ActionBar04", "_ActionBar05", "_ActionBar06", "_ActionBar07", "_ActionBar08", "_ActionBar09", "_ActionCross"];
    private long hotbarUntil = Environment.TickCount64 + 600_000;
    private long hotbarNext, hotbarReceipt, hotbarDrawAt, hotbarAfterStop, hotbarPoll;
    private int hotbarBlocks = -1;
    private long sampleEventAt;
    private (int Bar, int Map, uint First, uint Second, int Modal)? previousHud;
    private bool hotbarDisabled, hotbarStarted, hotbarRunning, hotbarHeld, hotbarCapture;
    private bool? hotbarGate;
    private int hotbarClicks;
    private string hotbarOverlay = "无";

    // Only read ImGui in Draw. Retain a category, never a window name, node or pointer.
    private unsafe void SampleHotbarOverlay()
    {
        var now = Environment.TickCount64;
        if (hotbarDisabled || now > hotbarUntil || hotbarClicks >= 24 && !hotbarHeld) return;
        try
        {
            hotbarDrawAt = now;
            hotbarCapture = ImGui.GetIO().WantCaptureMouse;
            hotbarGate = WindowCapture.Inhibited;
            var window = ImGui.GetCurrentContext().HoveredWindow.Handle;
            hotbarOverlay = window == null ? "无" : "其他";
            if (window == null) return;
            var root = window->RootWindow == null ? window : window->RootWindow;
            if (root->Name == null || root->NameBufLen <= 0) return;
            var name = new ReadOnlySpan<byte>(root->Name, Math.Min(root->NameBufLen, 192));
            var end = name.IndexOf((byte)0);
            if (end >= 0) name = name[..end];
            hotbarOverlay = name.IndexOf("LocalToolkit.WinMan.Expand."u8) >= 0 ? "角落三角" :
                name.IndexOf("Wayfinder"u8) >= 0 ? "WAYFINDER" : name.IndexOf("Sparrow"u8) >= 0 ? "SPARROW" :
                name.IndexOf("Dredgen"u8) >= 0 || name.IndexOf("LocalToolkit.Pvp"u8) >= 0 ? "DREDGEN" :
                name.IndexOf("LocalToolkit"u8) >= 0 ? "AETHER GHOST" : "其他";
        }
        catch (Exception e) { EndHotbarProbe(e); }
    }

    private void EndHotbarProbe(Exception e)
    {
        hotbarDisabled = true;
        log.Warning("[WAYFINDER] 热键栏观察已停用 {Error}", e.GetType().Name);
    }

    private unsafe void CheckHotbarInput(long now)
    {
        if (hotbarDisabled) return;
        try
        {
            var running = Executing;
            var ended = hotbarRunning && !running;
            hotbarRunning = running;
            if (ended)
            {
                hotbarUntil = Math.Max(hotbarUntil, now + 30_000);
                hotbarClicks = 0;
                hotbarReceipt = 0;
                hotbarHeld = false;
                hotbarAfterStop = now + 2000;
            }
            if (flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                flags[ConditionFlag.LoggingOut])
            {
                hotbarReceipt = 0;
                hotbarHeld = false;
                previousHud = null;
                return;
            }
            // Observe state transitions even for a long-running sweep. Keep
            // the much more detailed click sampling in its short time window.
            if ((running || hotbarAfterStop != 0) && now >= sampleEventAt)
            {
                sampleEventAt = now + 100;
                ObserveHudTransition();
            }
            if (now > hotbarUntil) return;
            var game = Framework.Instance();
            var input = UIInputData.Instance();
            if (game == null || input == null) return;
            ref var raw = ref game->CursorInputs;
            ref var cursor = ref input->CursorInputs;
            ref var filtered = ref input->UIFilteredCursorInputs;
            static int Edge(MouseButtonFlags down, MouseButtonFlags up) =>
                ((down & MouseButtonFlags.LBUTTON) != 0 ? 1 : 0) | ((up & MouseButtonFlags.LBUTTON) != 0 ? 2 : 0);
            var a = Edge(raw.MouseButtonPressedFlags, raw.MouseButtonReleasedFlags);
            var b = Edge(cursor.MouseButtonPressedFlags, cursor.MouseButtonReleasedFlags);
            var c = Edge(filtered.MouseButtonPressedFlags, filtered.MouseButtonReleasedFlags);
            var edge = a | b | c;
            if (hotbarHeld && (raw.MouseButtonHeldFlags & MouseButtonFlags.LBUTTON) == 0 && edge == 0)
                hotbarHeld = false;
            var due = hotbarReceipt != 0 && now >= hotbarReceipt;
            var afterStop = hotbarAfterStop != 0 && now >= hotbarAfterStop;
            var snapshot = !hotbarStarted || ended || afterStop;
            var poll = now >= hotbarPoll;
            if (!snapshot && !poll && !due && (edge == 0 || !hotbarHeld && (now < hotbarNext || hotbarClicks >= 24))) return;
            var stage = AtkStage.Instance();
            if (stage == null) return;
            if (due)
            {
                hotbarReceipt = 0;
                log.Information("[WAYFINDER] 热键栏 #{N} 后续状态 {State}", hotbarClicks, HotbarState(stage));
            }
            if (!snapshot && !poll && edge == 0) return;
            hotbarPoll = now + 2000;
            var collision = stage->AtkCollisionManager;
            var hit = collision == null ? null : collision->IntersectingAddon;
            int shown = 0, blocked = 0, dragging = 0, target = -1;
            bool matched = false;
            for (int i = 0; i < DiagnosticBars.Length; i++)
            {
                var addon = gui.GetAddonByName(DiagnosticBars[i]);
                if (addon.IsNull || !addon.IsReady || !addon.IsVisible) continue;
                var bar = (AddonActionBarBase*)addon.Address;
                if (bar->Alpha == 0 || bar->RootNode == null) continue;
                shown++;
                if (bar->NumBlockingAddons != 0) blocked |= 1 << i;
                if (bar->DragDropInProgress) dragging |= 1 << i;
                var root = bar->RootNode;
                var x = raw.PositionX - root->ScreenX;
                var y = raw.PositionY - root->ScreenY;
                if (edge == 0 || hit != (AtkUnitBase*)bar && !(x >= 0 && y >= 0 && x < root->Width * root->Transform.M11 &&
                    y < root->Height * root->Transform.M22)) continue;
                if (target < 0 || hit == (AtkUnitBase*)bar)
                {
                    target = i;
                    matched = hit == (AtkUnitBase*)bar;
                }
            }
            if (snapshot)
            {
                hotbarStarted = true;
                if (afterStop) hotbarAfterStop = 0;
                log.Information("[WAYFINDER] 热键栏 {Phase} 可见 {Shown} 阻塞位 {Blocked} 拖拽位 {Drag} {State}",
                    ended ? "执行结束" : afterStop ? "结束后复核" : "首次观察", shown, blocked, dragging, HotbarState(stage));
            }
            if (snapshot || hotbarBlocks != blocked)
            {
                hotbarBlocks = blocked;
                DescribeHotbarBlocks(stage);
            }
            if (edge == 0 || target < 0 && !hotbarHeld) return;
            if (!hotbarHeld)
            {
                if (now < hotbarNext || hotbarClicks >= 24) return;
                hotbarClicks++;
                hotbarNext = now + 750;
            }
            hotbarHeld = (edge & 1) != 0 && (edge & 2) == 0;
            hotbarReceipt = now + 500;
            var owner = matched ? "本栏" : NativeUnitName(hit);
            var overlay = now - hotbarDrawAt is >= 0 and < 150
                ? $"{hotbarOverlay} 捕获 {hotbarCapture} 拦截 {hotbarGate}" : "未知";
            var detail = $"{(target < 0 ? "移出" : DiagnosticBars[target])} 三路按1松2 {a}/{b}/{c} " +
                $"焦点 {raw.IsGameWindowFocused} 命中 {owner} 近帧悬停 {overlay} 阻塞位 {blocked} 拖拽位 {dragging}";
            log.Information("[WAYFINDER] 热键栏 #{N} {Detail} {State}", hotbarClicks, detail, HotbarState(stage));
        }
        catch (Exception e) { EndHotbarProbe(e); }
    }

    private unsafe void ObserveHudTransition()
    {
        var stage = AtkStage.Instance();
        var ev = EventFramework.Instance();
        if (stage == null || ev == null) return;
        int Blocks(string name)
        {
            var addon = gui.GetAddonByName(name);
            return addon.IsNull || !addon.IsReady ? -1 : ((AtkUnitBase*)addon.Address)->NumBlockingAddons;
        }
        ref var filter = ref stage->Filter;
        var bar = Blocks("_ActionBar");
        var map = Blocks("_NaviMap");
        var first = ev->EventState1.EventId.Id;
        var second = ev->EventState2.EventId.Id;
        var modal = filter.NumActiveFilters + filter.NumActiveSystemFilters + filter.NumActiveScreenFrames;
        var state = (bar, map, first, second, modal);
        if (previousHud == state) return;
        previousHud = state;
        var talk = gui.GetAddonByName("Talk");
        var evidence = $"热键栏 {bar} 小地图 {map} 事件 {first}/{second} 遮罩 {modal} " +
            $"对白 {!talk.IsNull && talk.IsVisible} 菜单 {dialog.OfferListVisible} 执行 {Executing}";
        log.Information("[WAYFINDER] 界面输入变化 {Detail}", evidence);
#if JOURNAL
        WayJournal.Note("界面输入变化", evidence);
#endif
    }

    private static unsafe string NativeUnitName(AtkUnitBase* unit)
    {
        if (unit == null) return "无";
        var name = unit->NameString;
        return name.Length is > 0 and <= 48 && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_')
            ? name : "其他原生界面";
    }

    // Verify native block counts and any child that explicitly claims a
    // blocked parent. A count alone cannot identify the window responsible.
    private unsafe void DescribeHotbarBlocks(AtkStage* stage)
    {
        var manager = stage->RaptureAtkUnitManager;
        if (manager == null) return;
        ref var all = ref manager->AllLoadedUnitsList;
        var units = all.Entries;
        if (all.Count == 0 || all.Count > units.Length) return;
        var bars = new List<string>();
        var links = new List<string>();
        var others = new List<string>();
        var filters = new List<string>();
        var pending = new List<string>();
        int visible = 0, blocked = 0, invisible = 0, hiddenBlocks = 0;
        ref var filter = ref stage->Filter;
        for (var i = 0; i < all.Count; i++)
        {
            var unit = units[i].Value;
            if (unit == null) continue;
            if (!unit->IsVisible) { invisible++; if (unit->NumBlockingAddons > 0) hiddenBlocks++; }
            else { visible++; if (unit->NumBlockingAddons > 0) blocked++; }
            var name = NativeUnitName(unit);
            if (unit->IsVisible && unit->EnableFilter) filters.Add(name);
            if (name is "DeepDungeonMenu" or "DeepDungeonSaveData" or "DeepDungeonHard" or "Talk" or
                "SelectString" or "SelectIconString" or "SelectYesno" or "JournalAccept" or "JournalResult" or
                "ContextMenu" or "ContextIconMenu" or "Request" or "Filter" or "FilterSystem")
                pending.Add($"{name}#{unit->Id}={unit->NumBlockingAddons}/{(byte)unit->VisibilityState}/{(byte)unit->AppliedVisibilityState}/{unit->HostId}");
            if (!unit->IsVisible && unit->BlockedParentId == 0) continue;
            if (unit->BlockedParentId != 0 && links.Count < 20)
                links.Add($"{name}#{unit->Id}→{unit->BlockedParentId} 可见{unit->IsVisible}");
            if (unit->IsVisible)
            {
                if (!DiagnosticBars.Contains(name) && name is not ("_NaviMap" or "_MainCommand" or
                    "_ParameterWidget" or "_ToDoList" or "_BagWidget" or "_DTR" or "ChatLog")) continue;
                var ignore = unit->VirtualTable != null && unit->VirtualTable->ShouldIgnoreInputs != null &&
                    unit->ShouldIgnoreInputs();
                var pass = AtkStage.FilterStruct.MemberFunctionPointers.CanAddonReceiveInput != null &&
                    filter.CanAddonReceiveInput(unit);
                var target = DiagnosticBars.Contains(name) ? bars : others;
                target.Add($"{name}#{unit->Id}={unit->NumBlockingAddons}/{unit->UiFlagsHideCount}/{(ignore ? 1 : 0)}/{(pass ? 1 : 0)}");
            }
        }
        log.Information("[WAYFINDER] 热键栏原生核对 UI {Flags} 编辑 {Edit} 焦点 {Focus} 栏号=阻塞/隐藏/忽略输入/过滤放行 {Bars} 关联 {Links}",
            manager->UiFlags, manager->IsEditingHudLayout, NativeUnitName(manager->FocusedAddon),
            string.Join(' ', bars), links.Count == 0 ? "无" : string.Join(' ', links));
        if (hotbarBlocks == 0) return;
        var ui = RaptureAtkModule.Instance();
        var inv = AgentInventoryContext.Instance();
        var state = $"过滤 普通{filter.NumActiveFilters} 系统{filter.NumActiveSystemFilters} 边框{filter.NumActiveScreenFrames} " +
            $"附加{filter.AdditionalFilterAddonId} 持有窗 {string.Join(' ', filters)} 物品菜单阻塞源{(inv == null ? 0 : inv->BlockingAddonId)} " +
            $"原生状态 {manager->Flags} 就绪 {ui != null && ui->IsHudInitialized} 输入 {ui != null && ui->EnableUiInput} " +
            $"阻塞/可见 {blocked}/{visible} 阻塞/隐藏 {hiddenBlocks}/{invisible}";
        log.Information("[WAYFINDER] 热键栏模态核对 {State}", state);
        log.Information("[WAYFINDER] 原生同屏核对 {Detail}", string.Join(' ', others));
        log.Information("[WAYFINDER] 原生对话核对 阻塞/显示/已应用/宿主 {Detail}", string.Join(' ', pending));
    }

    private unsafe string HotbarState(AtkStage* stage)
    {
        var ev = EventFramework.Instance();
        var act = ActionManager.Instance();
        var scene = ev == null ? "未知" : $"{ev->EventState1.EventId.Id}/{ev->EventState2.EventId.Id} 场景 {ev->Scene}";
        var action = act == null ? "未知" : $"瞄准 {act->AreaTargetingActionId} 排队 {act->ActionQueued} " +
            $"动画锁 {act->AnimationLock:F2} 请求/回执序号 {act->LastUsedActionSequence}/{act->LastHandledActionSequence}";
        return $"派发 {stage->CanDispatchEvents} 拖拽 {stage->DragDropManager.IsDragging} " +
            $"占用 {flags[ConditionFlag.Occupied]}/{flags[ConditionFlag.OccupiedInEvent]}/" +
            $"{flags[ConditionFlag.OccupiedInQuestEvent]} 事件 {scene} {action}";
    }
}
