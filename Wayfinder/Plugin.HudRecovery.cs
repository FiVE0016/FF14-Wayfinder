using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly HudRecovery hudRecovery = new();
    private readonly HudSample[] hudSamples = new HudSample[HudRecovery.Names.Length];
    private long nextHudSample, hudVerifyAt, hudNoticeAt;
    private bool hudUnavailable, hudLogged;
    private HudKey[]? hudVerify;
    private HudOwner hudVerifyOwner;

    private void ResetHudRecovery()
    {
        hudRecovery.Reset();
        hudVerify = null;
        hudVerifyOwner = default;
        nextHudSample = hudVerifyAt = 0;
    }

    private unsafe void UpdateHudRecovery(long now)
    {
        if (hudUnavailable) return;
        if (!options.RecoverHudInput)
        {
            if (nextHudSample != 0) ResetHudRecovery();
            return;
        }
        if (now < nextHudSample) return;
        nextHudSample = now + 250;
        try
        {
            var phase = SampleHud(now, out var owner, out var stage, out int count);
            if (hudVerify != null && (owner != hudVerifyOwner || phase != HudPhase.Clear || now >= hudVerifyAt))
            {
                var same = owner == hudVerifyOwner && phase == HudPhase.Clear;
                var ok = same;
                if (same)
                {
                    var access = new NativeHudAccess(stage);
                    foreach (var key in hudVerify) ok &= access.Usable(key);
                }
                log.Information("[WAYFINDER] 界面输入延迟回读 {Result}", !same ? "场景或占用变化，跳过" :
                    ok ? "原窗口均允许输入" : "状态已变化，不再写入");
                hudVerify = null;
                hudVerifyOwner = default;
            }
            var decision = hudRecovery.Observe(now, owner, phase, hudSamples.AsSpan(0, count));
            if (decision == HudDecision.Armed && !hudLogged && options.Diagnostics)
            {
                hudLogged = true;
                log.Information("[WAYFINDER] 界面输入观察已就绪，确认 {Count} 个常驻窗口可用", count);
            }
            if (decision == HudDecision.Candidate && options.Diagnostics && now >= hudNoticeAt)
            {
                hudNoticeAt = now + 30000;
                log.Information("[WAYFINDER] 交互结束后 {Count} 个原窗口仍有单层阻塞，等待连续空闲复核",
                    hudRecovery.Targets.Length);
            }
            if (decision != HudDecision.Restore) return;

            // Re-scan the entire UI, including non-target windows, just before
            // writing. Consume this observation even if the new scan fails.
            var targets = hudRecovery.Targets.ToArray();
            var fresh = SampleHud(Environment.TickCount64, out var current, out stage, out int size, final: true);
            var confirmed = hudRecovery.Confirm(current, fresh, hudSamples.AsSpan(0, size));
            hudRecovery.Reset();
            if (!confirmed || !options.RecoverHudInput || disposed) return;
            if (!HudRepair.Apply(targets, new NativeHudAccess(stage)))
            {
                log.Warning("[WAYFINDER] 界面输入复核未通过，撤销本次改动，停止本轮恢复");
                return;
            }
            hotbarPoll = 0;
            hudVerify = targets;
            hudVerifyOwner = owner;
            hudVerifyAt = now + 500;
            log.Information("[WAYFINDER] 已解除 {Count} 个原窗口的单层残留阻塞，即时回读均允许输入", targets.Length);
        }
        catch (Exception error)
        {
            hudUnavailable = true;
            ResetHudRecovery();
            log.Warning("[WAYFINDER] 本次加载已停用界面输入恢复 {Error}", error.GetType().Name);
        }
    }

    private unsafe HudPhase SampleHud(long now, out HudOwner owner, out AtkStage* stage, out int count, bool final = false)
    {
        count = 0;
        owner = default;
        stage = null;
        if (!client.IsLoggedIn || !identity.IsLoaded || identity.ContentId == 0 || client.TerritoryType == 0 ||
            client.IsPvP || client.IsGPosing || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
            flags[ConditionFlag.InDeepDungeon] || flags[ConditionFlag.InCombat] ||
            objects.LocalPlayer is not { IsDead: false } player) return HudPhase.Reset;

        stage = AtkStage.Instance();
        var ui = RaptureAtkModule.Instance();
        var ev = EventFramework.Instance();
        var inv = AgentInventoryContext.Instance();
        var actions = ActionManager.Instance();
        if (stage == null || ui == null || ev == null || inv == null || actions == null ||
            !ui->IsHudInitialized || ui->UIScene != GameUIScene.GameMain || ui->UIMode != GameUIMode.Normal ||
            AtkStage.FilterStruct.MemberFunctionPointers.CanAddonReceiveInput == null ||
            AtkUnitManager.MemberFunctionPointers.GetAddonById == null) return HudPhase.Reset;
        var mgr = stage->RaptureAtkUnitManager;
        if (mgr == null || mgr->IsEditingHudLayout || (mgr->Flags & AtkUnitManagerFlags.InGame) == 0 ||
            (mgr->Flags & AtkUnitManagerFlags.UnitListsChanged) != 0) return HudPhase.Reset;
        owner = new(identity.ContentId, client.TerritoryType, player.ClassJob.RowId, (nint)mgr);

        // Only an actual native interaction may establish the origin of a
        // lock. Other activity can delay recovery but never supply that proof.
        bool occupied = ev->EventState1.EventId.Id != 0 || ev->EventState2.EventId.Id != 0 ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.OccupiedInEvent];
        ref var filter = ref stage->Filter;
        bool busy = !occupied && (ev->Scene != -1 || InMovie || dialog.InEvent || gui.GameUiHidden ||
            !ui->EnableUiInput || !stage->CanDispatchEvents || stage->DragDropManager.IsDragging ||
            mgr->IsUiFading || mgr->UiFlags != UiFlags.None || (mgr->Flags & AtkUnitManagerFlags.UiHidden) != 0 ||
            mgr->FocusedAddon != null || inv->BlockingAddonId != 0 || filter.NumActiveFilters != 0 ||
            filter.NumActiveSystemFilters != 0 || filter.NumActiveScreenFrames != 0 || filter.AdditionalFilterAddonId != 0 ||
            player.IsCasting || actions->AreaTargetingActionId != 0 || actions->ActionQueued || actions->AnimationLock > 0 ||
            flags[ConditionFlag.Occupied30] || flags[ConditionFlag.Occupied33] || flags[ConditionFlag.Occupied38] ||
            flags[ConditionFlag.Occupied39] || flags[ConditionFlag.OccupiedSummoningBell] || flags[ConditionFlag.TradeOpen] ||
            flags[ConditionFlag.UsingHousingFunctions] || flags[ConditionFlag.EditingPortrait] ||
            flags[ConditionFlag.EditingStrategyBoard] || flags[ConditionFlag.SystemError] ||
            flags[ConditionFlag.Performing] || now < typingUntil ||
            (final || hudRecovery.Tracking) && (dialog.RecoveryWindow || dialog.ReadInput() != QuestInteraction.InputState.Clear));

        ref var all = ref mgr->AllLoadedUnitsList;
        var entries = all.Entries;
        if (all.Count == 0 || all.Count > entries.Length) return HudPhase.Reset;
        for (int i = 0; i < all.Count; ++i)
        {
            var unit = entries[i].Value;
            if (unit == null) continue;
            if (unit->BlockedParentId != 0 || unit->IsVisible && unit->EnableFilter) busy = true;
            if ((!unit->IsVisible || unit->Alpha == 0) && !occupied) continue;
            var name = HudName(unit);
            var target = HudTarget(name);
            if (target == null)
            {
                if (unit->IsVisible && (!PassiveHud(name) || unit->NumBlockingAddons != 0)) busy = true;
                continue;
            }
            var key = KeyOf(unit, target);
            // Events can temporarily hide HUD units. Observe the same objects
            // only, and require full visibility again for all idle samples.
            if (occupied && !hudRecovery.Targets.Contains(key)) continue;
            if (!unit->IsReady || unit->RootNode == null || unit->VirtualTable == null ||
                unit->VirtualTable->ShouldIgnoreInputs == null || count == hudSamples.Length) return HudPhase.Reset;
            if (!occupied && !StableHud(unit)) busy = true;
            hudSamples[count++] = new(key, unit->NumBlockingAddons, unit->ShouldIgnoreInputs(),
                !occupied && filter.CanAddonReceiveInput(unit));
        }
        return occupied ? HudPhase.Occupied : busy ? HudPhase.Pause : HudPhase.Clear;
    }

    private static readonly byte[][] HudNames = Array.ConvertAll(HudRecovery.Names, System.Text.Encoding.ASCII.GetBytes);
    private static unsafe ReadOnlySpan<byte> HudName(AtkUnitBase* unit)
    {
        var name = unit->Name;
        var end = name.IndexOf((byte)0);
        return end < 0 ? name : name[..end];
    }

    private static string? HudTarget(ReadOnlySpan<byte> name)
    {
        for (int i = 0; i < HudNames.Length; i++)
            if (name.SequenceEqual(HudNames[i])) return HudRecovery.Names[i];
        return null;
    }

    // These may coexist with the HUD but are never candidates for a write.
    private static bool PassiveHud(ReadOnlySpan<byte> name) =>
        name.StartsWith("ChatLogPanel_"u8) || name.SequenceEqual("ChatLog"u8) || name.StartsWith("JobHud"u8) ||
        name.SequenceEqual("NamePlate"u8) || name.SequenceEqual("CastBarEnemy"u8) || name.SequenceEqual("ScreenLog"u8) ||
        name.SequenceEqual("_DTR"u8) || name.SequenceEqual("_ScreenText"u8) || name.SequenceEqual("CursorAddon"u8) ||
        name.EndsWith("_Overlay_Back"u8) || name.SequenceEqual("Tooltip"u8) ||
        name.SequenceEqual("ActionDetail"u8) || name.SequenceEqual("ItemDetail"u8);

    private static unsafe HudKey KeyOf(AtkUnitBase* unit, string name) =>
        new(name, unit->Id, (nint)unit, (nint)unit->RootNode, unit->ParentId, unit->HostId);

    private static unsafe bool StableHud(AtkUnitBase* unit) =>
        unit->IsReady && unit->IsVisible && unit->Alpha != 0 && unit->UiFlagsHideCount == 0 && unit->RootNode != null &&
        unit->VisibilityState == unit->AppliedVisibilityState &&
        (unit->VisibilityState & AtkUnitBaseVisibilityState.TransitionComplete) != 0 &&
        (unit->VisibilityState & AtkUnitBaseVisibilityState.Hide) == 0;

    private readonly unsafe struct NativeHudAccess(AtkStage* stage) : IHudAccess
    {
        private AtkUnitBase* Lookup(HudKey key)
        {
            var manager = (AtkUnitManager*)stage->RaptureAtkUnitManager;
            var unit = manager == null ? null : manager->GetAddonById(key.Id);
            return unit != null && (nint)unit == key.Instance && HudTarget(HudName(unit)) == key.Name &&
                KeyOf(unit, key.Name) == key ? unit : null;
        }
        private AtkUnitBase* Check(HudKey key, byte blocks)
        {
            var unit = Lookup(key);
            return unit != null && StableHud(unit) && unit->BlockedParentId == 0 && !unit->EnableFilter &&
                unit->NumBlockingAddons == blocks && unit->VirtualTable != null && unit->VirtualTable->ShouldIgnoreInputs != null &&
                unit->ShouldIgnoreInputs() == (blocks != 0) && stage->Filter.CanAddonReceiveInput(unit) ? unit : null;
        }
        public bool Ready(HudKey key) => Check(key, 1) != null;
        public bool Usable(HudKey key) => Check(key, 0) != null;
        public bool Release(HudKey key)
        {
            var unit = Check(key, 1);
            if (unit == null) return false;
            unit->NumBlockingAddons--;
            return true;
        }
        public void Undo(HudKey key)
        {
            var unit = Lookup(key);
            if (unit != null && unit->NumBlockingAddons == 0) unit->NumBlockingAddons++;
        }
    }
}
