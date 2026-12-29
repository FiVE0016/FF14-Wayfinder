using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Binding = Wayfinder.DutyUnlockRun.Key;

namespace Wayfinder;

internal sealed unsafe partial class QuestInteraction
{
    private DutyUnlockCatalog? catalog;
    private readonly DutyUnlockRun duties = new();
    internal IUnlockState? Unlocks { get; init; }
    internal ITargetManager? Targets { get; init; }
    internal bool Unlocking => duties.Active;
    internal void CancelUnlocks() => duties.Reset();

    private bool? Unlocked(uint instance)
    {
        if (Unlocks == null || Data == null ||
            Data.GetExcelSheet<InstanceContent>().GetRowOrDefault(instance) is not { } row) return null;
        return Unlocks.IsInstanceContentUnlocked(row);
    }

    private uint[] Handlers(IGameObject actor)
    {
        if (Data == null) return [];
        uint[] ids;
        if (actor.ObjectKind == ObjectKind.EventNpc &&
            Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(actor.BaseId) is { } npc)
            ids = npc.ENpcData.ToArray().Select(r => r.RowId).ToArray();
        else if (actor.ObjectKind == ObjectKind.EventObj &&
            Data.GetExcelSheet<EObj>().GetRowOrDefault(actor.BaseId) is { } obj)
            ids = [obj.Data.RowId];
        else return [];
        var result = new HashSet<uint>();
        foreach (var id in ids)
        {
            if (id >> 16 == 11) result.Add(id);
            if (id >> 16 != 13 || Data.GetExcelSheet<ArrayEventHandler>().GetRowOrDefault(id) is not { } group) continue;
            foreach (var entry in group.Data)
                if (entry.RowId >> 16 == 11) result.Add(entry.RowId);
        }
        return [.. result];
    }

    // An ordinary quest, another speaker or a conflicting event invalidates
    // the menu even if one of its captions happens to match a real duty.
    private bool ResolveUnlock(ulong player, uint area, out Binding binding, out DutyOption[] options)
    {
        binding = default;
        options = [];
        var fw = EventFramework.Instance();
        if (fw == null || Data == null || !InEvent || objects.LocalPlayer is not { } me) return false;
        var a = fw->EventState1;
        var b = fw->EventState2;
        var scene = fw->SceneGameObjectId.Id;
        uint first = a.EventId.Id, second = b.EventId.Id;
        if (first >> 16 == 1 || second >> 16 == 1) return false;
        var target = Targets?.Target?.GameObjectId ?? 0;
        Span<ulong> sources = [scene, a.ObjectId.Id, b.ObjectId.Id, target];
        for (var i = 0; i < sources.Length; i++)
        {
            var id = sources[i];
            if (id is 0 or 0xE0000000 or ulong.MaxValue || sources[..i].Contains(id) ||
                objects.SearchById(id) is not { } npc || npc.Address == 0 ||
                npc.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj) ||
                !(Vector3.DistanceSquared(me.Position, npc.Position) <= 64) ||
                OtherActor(scene, id) || OtherActor(a.ObjectId.Id, id) || OtherActor(b.ObjectId.Id, id)) continue;
            var linked = scene == id || a.ObjectId.Id == id || b.ObjectId.Id == id;
            foreach (var evt in Handlers(npc))
            {
                if (first >> 16 == 11 && first != evt || second >> 16 == 11 && second != evt ||
                    Data.GetExcelSheet<CustomTalk>().GetRowOrDefault(evt) is not { } script) continue;
                var direct = first == evt || second == evt;
                if (!direct && !Handler(fw, evt, npc.Address, linked) &&
                    !(first == 0 && second == 0 && (linked || target == id))) continue;
                catalog ??= new DutyUnlockCatalog(Data.GetExcelSheet<OpenContent>(),
                    i => Data.GetExcelSheet<InstanceContent>().GetRowOrDefault(i));
                var set = catalog.For(script);
                if (set.Length == 0) continue;
                if (binding != default) return false;
                binding = new(player, area, npc.GameObjectId, npc.BaseId, evt);
                options = set;
            }
        }
        return binding != default;
    }

    private bool ReadDutyMenu(AtkUnitBase* icon, AtkUnitBase* text, out string[] labels, out uint disabled,
        out int hash)
    {
        disabled = 0;
        if (ReadMenu(icon, text, null, out labels, out _, out hash, out _) < 1) return false;
        var list = icon != null ? ((AddonSelectIconString*)icon)->PopupMenu.PopupMenu.List :
            ((AddonSelectString*)text)->PopupMenu.PopupMenu.List;
        if (list == null || list->GetItemCount() != labels.Length) return false;
        for (var i = 0; i < labels.Length; ++i)
            if (list->GetItemDisabledState(i)) disabled |= 1u << i;
        hash = HashCode.Combine(hash, disabled, (nint)icon, (nint)text);
        return true;
    }

    private bool ConfirmUnlock(long now, Binding binding)
    {
        var duty = duties.Pending;
        if (duty == default || duties.Confirmed || binding != duties.Owner || !StoryWindow) return false;
        var window = Find("SelectYesno");
        if (window == null) return false;
        var question = NodeText(((AddonSelectYesno*)window)->PromptText);
        if (question != $"要开放{duty.Duty}吗？" && question != $"要解锁{duty.Duty}吗？") return false;
        if (!duties.Stable(binding, duty.Instance, HashCode.Combine((nint)window, question), now)) return true;
        if (ReadInput() != InputState.Clear || !StoryWindow || Find("SelectYesno") != window ||
            Unlocked(duty.Instance) != false || question != NodeText(((AddonSelectYesno*)window)->PromptText))
            return true;
        duties.Confirmed = PressButton(window, ((AddonSelectYesno*)window)->YesButton);
        if (!duties.Confirmed) duties.Pause();
        return true;
    }

    // Called only while the quest executor, acceptance watcher and transport
    // are idle. Never open the first conversation or touch duty registration.
    internal bool PollUnlock(ulong player, uint area, long now, bool allowRepeat)
    {
        if (duties.Active && (duties.Owner.Player != player || duties.Owner.Area != area || duties.Expired(now)))
        { duties.Reset(); return false; }
        if (duties.Pending is { Instance: > 0 } pending && duties.Observe(pending.Instance, Unlocked(pending.Instance), now))
        {
            if (Diagnostics?.Invoke() == true)
                log.Information("[WAYFINDER] 游戏已确认副本解锁，副本 {Duty}，实例 {Instance}。", pending.Finder, pending.Instance);
        }
        if (!InEvent)
        {
            duties.Pause();
            if (!duties.Active) return false;
            var owner = duties.Owner;
            if (!allowRepeat || gui.GameUiHidden || RecoveryWindow || Targets?.Target is { } target &&
                target.GameObjectId != owner.Actor || ReadInput() != InputState.Clear)
            { duties.Reset(); return false; }
            if (duties.Reopen(false, now))
            {
                var npc = objects.SearchById(owner.Actor);
                var system = TargetSystem.Instance();
                var kind = npc?.ObjectKind == ObjectKind.EventObj ? GoalKind.Interact : GoalKind.Talk;
                if (npc == null || npc.BaseId != owner.Base || !Handlers(npc).Contains(owner.Event) ||
                    !ResolveTarget(new(owner.Base, owner.Actor, "", (ushort)area, npc.Position, kind, 100, "解锁续项"),
                        out var live, out _) || system == null || TargetSystem.MemberFunctionPointers.InteractWithObject == null)
                { duties.Reset(); return false; }
                system->InteractWithObject(live, false);
                if (Diagnostics?.Invoke() == true)
                    log.Information("[WAYFINDER] 本次菜单还有可解锁项目，重新与原对象交互，事件 {Event}。", owner.Event);
                return true;
            }
            return false;
        }
        duties.Reopen(true, now);
        var icon = Find("SelectIconString");
        var text = Find("SelectString");
        var window = icon != null ? icon : text;
        var blocker = AcceptanceBlocker();
        if (Find("CutSceneSelectString") != null || icon != null && text != null ||
            blocker != null && (blocker != "SelectYesno" || duties.Pending == default) ||
            window == null && blocker == null || ReadInput() != InputState.Clear)
        { duties.Pause(); return false; }
        if (!ResolveUnlock(player, area, out var binding, out var options))
        { duties.Pause(); return false; }
        if (duties.Active && binding != duties.Owner) duties.Reset();
        if (blocker == "SelectYesno") return ConfirmUnlock(now, binding);
        if (!ReadyDialogue(window) || !ReadDutyMenu(icon, text, out var labels, out var disabled, out var hash))
        { duties.Pause(); return false; }
        if (!options.Any(o => labels.Contains(o.Label)))
        { duties.Pause(); return false; } // e.g. an actual story question after the selection
        if (duties.Pending != default) return true;
        bool? State(uint id) => duties.Sent(id) ? true : Unlocked(id);
        var row = DutyUnlockCatalog.Pick(options, labels, disabled, State, out var choice);
        if (row < 0) { duties.Pause(); return true; }
        if (!duties.Stable(binding, choice.Instance, hash, now)) return true;
        var more = DutyUnlockCatalog.Pick(options, labels, disabled | (1u << row), State, out _) >= 0;
        if (!InEvent || ReadInput() != InputState.Clear || AcceptanceBlocker() != null ||
            Find("SelectString") != text || Find("SelectIconString") != icon || !ReadyDialogue(window) ||
            !ResolveUnlock(player, area, out var still, out _) || still != binding ||
            !ReadDutyMenu(icon, text, out var fresh, out var mask, out var check) || hash != check ||
            DutyUnlockCatalog.Pick(options, fresh, mask, State, out var next) != row || next != choice ||
            !duties.Begin(binding, choice, more, now))
        { duties.Pause(); return true; }
        Free.Pause();
        if (!SubmitMenu(window, null, row)) { duties.Reset(); return true; }
        if (Diagnostics?.Invoke() == true)
            log.Information("[WAYFINDER] 已请求解锁副本 {Duty}，事件 {Event}，菜单第 {Index} 项，等待游戏确认。",
                choice.Finder, binding.Event, row + 1);
        return true;
    }
}
