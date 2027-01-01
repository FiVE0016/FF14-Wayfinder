using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

internal sealed unsafe partial class QuestInteraction
{
    // The issuer can also run a shop, a recruitment desk or a dungeon
    // entrance. Never infer this from "occupied", the window layer or focus.
    // These are service agents, deliberately excluding status, maps and results.
    private static readonly AgentId[] OfferServices =
    [
        AgentId.DeepDungeonMenu, AgentId.DeepDungeonSaveData, AgentId.DeepDungeonHard,
        AgentId.DeepDungeonScore, AgentId.MJIEntrance, AgentId.AozContentBriefing,
        AgentId.GcArmyExpedition, AgentId.GcArmyTraining, AgentId.LeveQuest,
        AgentId.GrandCompanySupply, AgentId.GrandCompanyExchange, AgentId.Shop,
        AgentId.InclusionShop, AgentId.CollectablesShop, AgentId.ShopExchangeCoin,
        AgentId.FreeShop, AgentId.Repair
    ];

    internal sealed class OfferWindows
    {
        internal readonly HashSet<ushort> Before = [];
        internal uint Player;
        internal long Next;
        internal ushort Id;
        internal AgentId Service;
        internal uint Event;
        internal string Name { get; private set; } = "";
        internal bool Detected => Id != 0;
        internal bool Requested { get; private set; }
        internal bool Closed { get; private set; }
        private long found, gone;

        internal bool Observe(ushort id, AgentId service, string name, uint evt, long now)
        {
            if (Detected || id == 0 || Before.Contains(id) || !OfferServices.Contains(service) ||
                evt == 0 || evt >> 16 == (uint)EventHandlerContent.Quest ||
                string.IsNullOrEmpty(name) || name[0] == '_' || name is "Talk" or "JournalAccept" or
                    "JournalResult" or "Request" or "RequestItem" or "Trade" or "CutSceneSelectString" ||
                name.StartsWith("Select", StringComparison.Ordinal) || name.StartsWith("Input", StringComparison.Ordinal))
                return false;
            Id = id;
            Service = service;
            Name = name;
            Event = evt;
            found = now;
            return true;
        }

        internal bool Pending(long now) => Detected && !Closed && now - found is >= 0 and < 3000;
        internal bool Request(long now)
        {
            if (!Pending(now) || Requested || now - found < 400) return false;
            Requested = true;
            return true;
        }

        internal bool ReadBack(long now, bool visible)
        {
            if (!Detected || Closed) return false;
            if (visible) gone = 0;
            else if (gone == 0) gone = now;
            else if (now - gone >= 200) Closed = true;
            return Pending(now);
        }
    }

    // Record only the visible IDs immediately before RequestOffer. A failed
    // snapshot must never be interpreted as an empty screen.
    internal OfferWindows CaptureOfferWindows()
    {
        var result = new OfferWindows();
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null || InEvent ||
            objects.LocalPlayer is not { EntityId: > 0 } player) return result;
        ref var loaded = ref stage->RaptureAtkUnitManager->AllLoadedUnitsList;
        var units = loaded.Entries;
        if (loaded.Count == 0 || loaded.Count > units.Length) return result;
        for (var i = 0; i < loaded.Count; ++i)
        {
            var unit = units[i].Value;
            if (unit != null && unit->IsVisible) result.Before.Add(unit->Id);
        }
        result.Player = player.EntityId;
        return result;
    }

    private uint IssuerService(OfferSession step, uint player)
    {
        var target = step.Issuer.ObjectId;
        if (!InEvent || Active || step.Submitted || step.Selected || step.Yielded ||
            target is 0 or 0xE0000000 or ulong.MaxValue || step.Issuer.DataId != step.Quest.Issuer ||
            objects.LocalPlayer is not { } me || me.EntityId != player ||
            objects.SearchById(target) is not { ObjectKind: ObjectKind.EventNpc, Address: not 0 } npc ||
            npc.GameObjectId != target || npc.BaseId != step.Quest.Issuer ||
            !(Vector3.DistanceSquared(me.Position, npc.Position) <= 64)) return 0;
        var fw = EventFramework.Instance();
        if (fw == null) return 0;
        var a = fw->EventState1;
        var b = fw->EventState2;
        var scene = fw->SceneGameObjectId.Id;
        if (a.EventId.ContentId == EventHandlerContent.Quest || b.EventId.ContentId == EventHandlerContent.Quest ||
            OtherActor(scene, target) || OtherActor(a.ObjectId.Id, target) || OtherActor(b.ObjectId.Id, target))
            return 0;
        var ev = a.EventId.Id != 0 ? a.EventId : b.EventId;
        if (ev.Id == 0 || a.EventId.Id != 0 && b.EventId.Id != 0 && a.EventId.Id != b.EventId.Id)
            return 0;
        var linked = scene == target || a.ObjectId.Id == target || b.ObjectId.Id == target;
        // A CustomTalk can omit its scene object. Only a handler present on
        // this exact issuer is sufficient in that case.
        if (ev.ContentId == EventHandlerContent.CustomTalk)
            return Handlers(npc).Contains(ev.Id) ? ev.Id : 0;
        return linked && ev.ContentId is EventHandlerContent.DeepDungeon or EventHandlerContent.Shop or
            EventHandlerContent.GrandCompanyShop or EventHandlerContent.SpecialShop or EventHandlerContent.InclusionShop or
            EventHandlerContent.CollectablesShop or EventHandlerContent.GuildLeveAssignment or
            EventHandlerContent.CompanyLeveOfficer ? ev.Id : 0;
    }

    private static ushort ServiceAddon(AgentModule* module, AgentId service)
    {
        var agent = module->GetAgentByInternalId(service);
        if (agent == null || agent->VirtualTable == null || agent->VirtualTable->GetAddonId == null ||
            agent->VirtualTable->IsAgentActive == null || !agent->IsAgentActive()) return 0;
        var id = agent->GetAddonId();
        return id is > 0 and <= ushort.MaxValue ? (ushort)id : (ushort)0;
    }

    // true holds this offer for one frame. On false, Detected distinguishes
    // an unrelated service from the normal offer path. Closed is read back,
    // never inferred from sending the native window's own close callback.
    internal bool RetireOfferWindow(OfferWindows? baseline, OfferSession step, long now, out string? info)
    {
        info = null;
        if (baseline is not { Player: > 0 } b || b.Closed || b.Detected && !b.Pending(now)) return false;
        if (now < b.Next) return b.Detected;
        b.Next = now + 120;
        if (!b.Detected && (!InEvent || OfferListVisible || Find("Talk") != null ||
            Find("JournalAccept") != null || Find("JournalResult") != null)) return false;
        if (UnsafeScene() || Conditions?[ConditionFlag.InDeepDungeon] == true ||
            AtkUnitManager.MemberFunctionPointers.GetAddonById == null ||
            AgentModule.MemberFunctionPointers.GetAgentByInternalId == null) return b.Detected;
        var stage = AtkStage.Instance();
        var module = AgentModule.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null || module == null || module->Initialized == 0)
            return b.Detected;
        var mgr = (AtkUnitManager*)stage->RaptureAtkUnitManager;
        if (!b.Detected)
        {
            var evt = IssuerService(step, b.Player);
            if (evt == 0) return false;
            foreach (var service in OfferServices)
            {
                var id = ServiceAddon(module, service);
                if (id == 0 || b.Before.Contains(id)) continue;
                var panel = mgr->GetAddonById(id);
                if (panel == null || panel->Id != id || !panel->IsVisible || !ReadyDialogue(panel) ||
                    !b.Observe(id, service, panel->NameString, evt, now)) continue;
                info = $"发放人打开了服务窗口 {b.Name}，正在核实退出条件。";
                return true;
            }
            return false;
        }
        var unit = mgr->GetAddonById(b.Id);
        var visible = unit != null && unit->Id == b.Id && unit->IsVisible && unit->NameString == b.Name;
        if (!b.ReadBack(now, visible))
        {
            if (b.Closed) info = $"已确认服务窗口 {b.Name} 退出。";
            return false;
        }
        if (!visible || b.Requested || !ReadyDialogue(unit) || !CanDismiss(unit) ||
            unit->VirtualTable == null || unit->VirtualTable->FireCloseCallback == null ||
            stage->DragDropManager.IsDragging || ReadInput() != InputState.Clear ||
            mgr->FocusedAddon != null && mgr->FocusedAddon != unit && mgr->FocusedAddon->IsVisible ||
            Find("Talk") != null || OfferListVisible || Find("CutSceneSelectString") != null ||
            Find("JournalResult") != null || Protected.Any(n => n != b.Name && Find(n) != null) ||
            Find("ContextMenu") != null || Find("ContextIconMenu") != null ||
            IssuerService(step, b.Player) != b.Event || ServiceAddon(module, b.Service) != b.Id ||
            mgr->GetAddonById(b.Id) != unit || !b.Request(now)) return true;
        // The callback can synchronously destroy the addon. No pointer is read
        // after this call or retained for the next update.
        var before = HudInputSample();
        unit->FireCloseCallback();
        if (Diagnostics?.Invoke() == true)
            log.Information("[WAYFINDER] 服务窗口退出核对 {Window} 事件 {Event} 热键栏阻塞 {Before}→{After}",
                b.Name, b.Event, before, HudInputSample());
        info = $"已请求退出服务窗口 {b.Name}，等待游戏确认。";
        return true;
    }
}
