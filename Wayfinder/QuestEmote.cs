using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Option = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.PlayEmoteOption;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal static unsafe class QuestEmote
{
    internal static bool TrySend(IObjectTable objects, IClientState client, ICondition flags,
        IDataManager data, ulong expectedOwner, ulong currentOwner, uint expectedActor, ushort territory,
        QuestEntry quest, Objective goal, out string reason)
    {
        reason = "执行角色、地图或任务目标已变化";
        if (expectedOwner == 0 || currentOwner != expectedOwner ||
            !client.IsLoggedIn || client.IsPvP || territory == 0 || client.TerritoryType != territory ||
            quest.Id is <= 0x10000 or > 0x1FFFF || quest.Sequence == 0 ||
            goal is not { Kind: GoalKind.Emote, Emote: { } action } || !Expedition.CanAct(goal, territory) ||
            objects.LocalPlayer is not { Address: not 0, IsDead: false, IsCasting: false } player ||
            expectedActor == 0 || expectedActor != player.EntityId) return false;
        reason = "战斗、骑乘、转场或交互占用";
        if (flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || flags[ConditionFlag.Mounted] ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
            flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.OccupiedInCutSceneEvent] || flags[ConditionFlag.InFlight] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95]) return false;

        reason = "任务阶段已变化或游戏事件尚未结束";
        var journal = QuestManager.Instance();
        var events = EventFramework.Instance();
        if (journal == null || events == null || events->EventState1.EventId.Id != 0 ||
            events->EventState2.EventId.Id != 0) return false;
        bool found = false;
        foreach (ref readonly var work in journal->NormalQuests)
            if (work.QuestId == (ushort)quest.Id && work.Sequence == quest.Sequence) { found = true; break; }
        if (!found) return false;
        reason = "动作数据或游戏接口不可用";
        if (data.GetExcelSheet<Emote>().GetRowOrDefault(action.Id) is not { } row || row.Name.ToString() != action.Name ||
            EmoteManager.Addresses.Instance.Value == 0 || EmoteManager.MemberFunctionPointers.CanExecuteEmote == null ||
            EmoteManager.MemberFunctionPointers.ExecuteEmote == null || Option.Addresses.StaticVirtualTable.Value == 0) return false;
        var manager = EmoteManager.Instance();
        reason = "游戏当前不允许使用该动作";
        if (manager == null || !manager->CanExecuteEmote(action.Id)) return false;

        // Unselected area emotes must not inherit a player or enemy target.
        ulong target = 0xE0000000;
        if (action.Aim == EmoteAim.Point)
        {
            reason = "角色尚未站进本阶段的动作触发区";
            if (!action.InRange(player.Position, goal.Position)) return false;
        }
        else
        {
            var kind = action.Aim == EmoteAim.Scenery ? ObjectKind.EventObj : ObjectKind.EventNpc;
            reason = goal.AmbiguousEmote
                ? "同一位置有多个相同的可选对象" : "任务对象暂未出现、不可选或已改变";
            if (goal.ObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
                objects.SearchById(goal.ObjectId) is not { Address: not 0, IsTargetable: true } actor ||
                actor.ObjectKind != kind || actor.BaseId != goal.DataId || actor.GameObjectId != goal.ObjectId) return false;
            var raw = (GameObject*)actor.Address;
            target = raw->GetGameObjectId().Id;
            if (target != goal.ObjectId || !raw->GetIsTargetable()) return false;
            reason = "目标已移动或超出动作范围";
            if (!action.InRange(player.Position, actor.Position)) return false;
        }
        Option options = new()
        {
            VirtualTable = Option.StaticVirtualTablePointer,
            TargetId = target,
            DisableLogMessage = true
        };
        reason = "游戏没有受理动作请求";
        return options.VirtualTable != null && options.DisableLogMessage && manager->ExecuteEmote(action.Id, &options);
    }
}
