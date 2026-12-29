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
        uint quest, byte stage, uint issuer, ulong gameObject, ushort emote, bool manualOrBlocked)
    {
        if (manualOrBlocked || expectedOwner == 0 || currentOwner != expectedOwner ||
            !client.IsLoggedIn || client.IsPvP || territory == 0 || client.TerritoryType != territory ||
            quest is <= 0x10000 or > 0x1FFFF || stage == 0 || issuer is < 1000000 or >= 2000000 ||
            gameObject is 0 or 0xE0000000 or ulong.MaxValue || emote == 0 ||
            flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || flags[ConditionFlag.Mounted] ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.OccupiedInQuestEvent] ||
            flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.OccupiedInCutSceneEvent] || flags[ConditionFlag.InFlight] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
            data.GetExcelSheet<Emote>().GetRowOrDefault(emote) is not { } action || action.Name.IsEmpty ||
            objects.LocalPlayer is not { Address: not 0, IsDead: false, IsCasting: false } player ||
            expectedActor == 0 || expectedActor != player.EntityId ||
            objects.SearchById(gameObject) is not { Address: not 0, IsTargetable: true, ObjectKind: ObjectKind.EventNpc } actor ||
            actor.BaseId != issuer || actor.GameObjectId != gameObject ||
            !(Vector3.DistanceSquared(actor.Position, player.Position) <= 3.5f * 3.5f)) return false;

        var journal = QuestManager.Instance();
        var events = EventFramework.Instance();
        if (journal == null || events == null || events->EventState1.EventId.Id != 0 ||
            events->EventState2.EventId.Id != 0) return false;
        bool found = false;
        foreach (ref readonly var work in journal->NormalQuests)
            if (work.QuestId == (ushort)quest && work.Sequence == stage) { found = true; break; }
        if (!found || EmoteManager.Addresses.Instance.Value == 0 ||
            EmoteManager.MemberFunctionPointers.CanExecuteEmote == null ||
            EmoteManager.MemberFunctionPointers.ExecuteEmote == null ||
            Option.Addresses.StaticVirtualTable.Value == 0) return false;
        var manager = EmoteManager.Instance();
        if (manager == null || !manager->CanExecuteEmote(emote)) return false;
        var raw = (GameObject*)actor.Address;
        var target = raw->GetGameObjectId();
        if (target.Id != gameObject || !raw->GetIsTargetable()) return false;
        Option options = new()
        {
            VirtualTable = Option.StaticVirtualTablePointer,
            TargetId = target,
            DisableLogMessage = true
        };
        return options.VirtualTable != null && options.DisableLogMessage && manager->ExecuteEmote(emote, &options);
    }
}
