using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly ITargetManager combatTargets;
    private readonly FieldCombatPolicy combatPolicy = new();
    private FieldRotation? fieldRotation;
    private FieldFight? fight;
    private (uint Id, byte Sequence, ushort Territory) combatStage;
    private uint[] enemyBases = [];
    private long nextCombatScan, skipEnemyUntil;
    private ulong skipEnemy;

    // Keep identifiers only. A dead or despawned actor can be replaced between frames.
    private sealed class FieldFight(uint player, uint territory, uint job, ulong enemy, long now)
    {
        internal readonly uint Player = player, Territory = territory, Job = job;
        internal readonly ulong Enemy = enemy;
        internal long Progress = now, NextAttack, LastEngaged;
        internal uint Hp = uint.MaxValue;
        internal bool Borrowed, AutoAttack, Pursuing;
        internal ulong Previous;
    }

    private bool FieldAvailable() =>
        Executing && (options.AutoEncounter || options.AutoFieldCombat) &&
        (!run.Active || run.Mode != RouteMode.Lead) &&
        client.IsLoggedIn && !client.IsPvP && client.TerritoryType is > 0 and <= ushort.MaxValue &&
        identity.IsLoaded && identity.ContentId != 0 && identity.ContentId == ExecutionOwner &&
        !flags[ConditionFlag.LoggingOut] && !flags[ConditionFlag.BetweenAreas] &&
        !flags[ConditionFlag.BetweenAreas51] && !flags[ConditionFlag.Unconscious] &&
        !flags[ConditionFlag.BoundByDuty] && !flags[ConditionFlag.BoundByDuty56] &&
        !flags[ConditionFlag.BoundByDuty95] && !flags[ConditionFlag.InDeepDungeon] &&
        !flags[ConditionFlag.Crafting] && !flags[ConditionFlag.Gathering] && !flags[ConditionFlag.Fishing] &&
        !flags[ConditionFlag.TradeOpen] && !flags[ConditionFlag.PlayingMiniGame] && !flags[ConditionFlag.RolePlaying] &&
        !flags[ConditionFlag.CarryingItem] && !flags[ConditionFlag.CarryingObject] && !flags[ConditionFlag.Occupied] &&
        !InMovie && !dialog.InEvent && !nav.ManualMovement && !ride.InWater &&
        !crystals.ConfirmPending && !ferry.Occupied && !ride.Restricted;

    private Objective? CombatSite(bool engaged)
    {
        if (!options.AutoFieldCombat || !run.Active || recovery.Pending || chosen == 0 || run.QuestId != chosen ||
            selected is not { } quest || quest.Id != chosen || zone != client.TerritoryType ||
            run.State is not (Journey.Planning or Journey.Travelling or Journey.AwaitProgress or Journey.Verifying)) return null;
        var goal = run.Locked ?? (goals.Length == 1 ? goals[0] : null);
        if (goal == null || !Expedition.CanAct(goal, zone) || !run.Current(quest, reader.ReadProgress(quest))) return null;
        // Interactions may spawn a second wave, but never authorise a fresh pull.
        if (goal is not { Kind: GoalKind.Fight, DataId: 0, ObjectId: 0 } &&
            !(engaged && goal.Kind is GoalKind.Talk or GoalKind.Interact or GoalKind.Visit)) return null;
        var key = (quest.Id, quest.Sequence, zone);
        if (combatStage != key)
        {
            enemyBases = reader.EnemyBaseIds(quest, zone);
            combatStage = key;
        }
        return enemyBases.Length != 0 ? goal : null;
    }

    private static bool LiveEnemy(IBattleNpc npc) =>
        npc is { ObjectKind: ObjectKind.BattleNpc, Address: not 0, IsDead: false, IsTargetable: true, CurrentHp: > 0 } &&
        npc.GameObjectId is not (0 or 0xE0000000 or ulong.MaxValue) &&
        (npc.StatusFlags & StatusFlags.Hostile) != 0 && Expedition.Valid(npc.Position);

    private static unsafe bool AttackAllowed(IPlayerCharacter player, IBattleNpc npc, out bool inRange)
    {
        inRange = false;
        if (ActionManager.MemberFunctionPointers.CanUseActionOnTarget == null ||
            ActionManager.MemberFunctionPointers.GetActionInRangeOrLoS == null) return false;
        foreach (var effect in npc.StatusList)
            if (effect.StatusId is 3 or 926 or 3466) return false;
        var id = FieldCombatPolicy.RangedAttack(player.ClassJob.RowId) ? 8u : 7u;
        if (!ActionManager.CanUseActionOnTarget(id, (GameObject*)npc.Address)) return false;
        inRange = ActionManager.GetActionInRangeOrLoS(id, (GameObject*)player.Address, (GameObject*)npc.Address) == 0;
        return true;
    }

    private static unsafe bool OwnEnmity(uint entity)
    {
        var ui = UIState.Instance();
        if (ui == null || entity is 0 or 0xE0000000) return false;
        var entries = ui->Hater.Haters;
        var count = ui->Hater.HaterCount;
        if (count < 1 || count > entries.Length) return false;
        foreach (ref readonly var entry in entries[..count])
            if (entry.EntityId == entity) return true;
        return false;
    }

    private IBattleNpc? FieldEnemy(IPlayerCharacter player, Objective? site, bool engaged, long now,
        out bool inRange, out bool questEnemy)
    {
        IBattleNpc? best = null;
        inRange = questEnemy = false;
        var score = float.MaxValue;
        foreach (var obj in objects)
        {
            if (obj is not IBattleNpc npc || !LiveEnemy(npc) ||
                npc.GameObjectId == skipEnemy && now < skipEnemyUntil) continue;
            var quest = site != null && enemyBases.Contains(npc.BaseId);
            var distance = Vector3.Distance(player.Position, npc.Position);
            var reason = FieldCombatPolicy.Classify(options.AutoEncounter, engaged,
                (npc.StatusFlags & StatusFlags.InCombat) != 0, npc.TargetObjectId == player.GameObjectId,
                quest, distance, quest ? Vector3.Distance(site!.Position, npc.Position) : float.PositiveInfinity,
                quest && engaged && OwnEnmity(npc.EntityId));
            if (reason == FieldOpponent.None) continue;
            // Never switch a healthy target just because another mob moved closer.
            var rank = npc.GameObjectId == fight?.Enemy ? -1 : distance;
            if (rank >= score || !AttackAllowed(player, npc, out var ready)) continue;
            score = rank;
            best = npc;
            inRange = ready;
            questEnemy = quest;
        }
        return best;
    }

    // Called after character ownership, manual movement and instance checks, before
    // normal movement and interaction. Live quest progress remains the only completion signal.
    private bool UpdateCombat(long now)
    {
        fieldRotation?.RetryRelease(now);
        if (!FieldAvailable() || objects.LocalPlayer is not { IsDead: false, CurrentHp: > 0, Address: not 0,
                ClassJob.IsValid: true } actor || !Expedition.Valid(actor.Position))
        {
            if (fight != null) ResetCombat();
            combatPolicy.ClearRide();
            return false;
        }
        var engaged = flags[ConditionFlag.InCombat];
        if (fight is { } current && (current.Player != actor.EntityId || current.Territory != client.TerritoryType ||
            current.Job != actor.ClassJob.RowId || combatTargets.SoftTarget != null ||
            (current.Borrowed || current.AutoAttack || fieldRotation?.Active == true) &&
                combatTargets.Target?.GameObjectId != current.Enemy))
            return FinishCombat(now, "战斗目标或角色状态变化。", engaged);
        if (fight == null && !engaged) fieldRotation?.End(reset: true);
        // Keep the riding path on every frame, including the frames between
        // enemy scans. Otherwise the normal travel guard would stop it.
        if (fight == null && engaged && options.AutoEncounter && ride.Mounted &&
            combatPolicy.KeepRiding(now, actor.Position, ride.Flying, nav.Running))
        {
            Note("沿骑乘路线继续前进，优先脱离途中仇恨。");
            return true;
        }
        if (!engaged || !ride.Mounted) combatPolicy.ClearRide();
        if (now < nextCombatScan) return fight != null;
        nextCombatScan = now + 140;
        if (ride.Transition) return fight != null;
        var site = CombatSite(engaged);
        if (ride.Flying || actor.ClassJob.Value.Role == 0 || combatTargets.SoftTarget != null ||
            site == null && !(engaged && options.AutoEncounter))
            return FinishCombat(now, "战斗结束，重新核对任务。", engaged);

        var enemy = FieldEnemy(actor, site, engaged, now, out var inRange, out var questEnemy);
        if (enemy == null)
            return FinishCombat(now, "已无可确认的战斗目标。", engaged);
        if (fight is { } prior && prior.Enemy != enemy.GameObjectId)
            return FinishCombat(now, "正在重选已确认的敌人。", engaged);
        if (fight == null)
        {
            if (actor.IsCasting || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]) return false;
            fight = new(actor.EntityId, client.TerritoryType, actor.ClassJob.RowId, enemy.GameObjectId, now);
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            ride.Reset();
            Note(questEnemy ? $"已确认本阶段讨伐目标 {enemy.BaseId}。" : $"途中遭遇攻击，准备应战 {enemy.BaseId}。");
        }
        var f = fight;
        if (enemy.CurrentHp < f.Hp) f.Progress = now;
        f.Hp = enemy.CurrentHp;
        if (now - f.Progress >= 30_000)
        {
            skipEnemy = f.Enemy;
            skipEnemyUntil = now + 15000;
            var defer = !engaged && BatchActive && run.Active && !recovery.Pending && !UnsettledTravel;
            FinishCombat(now, "暂时无法接近或伤害目标，重新核对路线。", engaged, defer);
            if (defer) FinishBatchItem(now, false, "本阶段战斗目标持续不可达。");
            return true;
        }
        if (nav.Stopping && nav.AwaitStop(now) != TravelState.Arrived) return true;
        if (ride.Mounted)
        {
            var change = ride.DismountForCombat(now);
            if (change == TravelState.Blocked)
            {
                ride.Reset();
                nextCombatScan = now + 1250;
            }
            Note(ride.Status);
            return true;
        }

        if (engaged) f.LastEngaged = now;
        else if (!FieldCombatPolicy.RetainRotation(options.RestoreRotation, now, f.LastEngaged, questEnemy))
            fieldRotation?.End(reset: f.LastEngaged == 0);
        if (actor.IsCasting || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]) return true;
        if (!inRange)
        {
            var distance = Vector3.Distance(actor.Position, enemy.Position);
            var radius = FieldCombatPolicy.ApproachRadius(actor.ClassJob.RowId, enemy.HitboxRadius);
            // A close enemy may still be behind terrain. Request a closer stand.
            if (distance <= radius) radius = Math.Max(.5f, distance * .6f);
            f.Pursuing = true;
            var move = nav.Move(actor.Position, enemy.Position, radius, now, approach: true);
            if (move == TravelState.Blocked) nextCombatScan = now + 1200;
            Note(move == TravelState.Blocked ? nav.Status : "正在接近已确认的战斗目标。");
            return true;
        }
        if (f.Pursuing)
        {
            nav.StopForInteraction(now);
            f.Pursuing = false;
            return true;
        }
        if (!nav.FreeForInteraction(now)) return true;
        if (!StartFieldAttack(actor, enemy, f, now)) return true;
        // A normal attack starts the encounter. Do not turn on a rotation
        // while out of combat merely because a hostile actor is nearby.
        if (engaged)
        {
            fieldRotation ??= new(pi, log);
            fieldRotation.Engage(now);
            Note(fieldRotation.Status);
        }
        else Note("已向指定任务目标发起普攻，等待交战。");
        return true;
    }

    private unsafe bool StartFieldAttack(IPlayerCharacter actor, IBattleNpc enemy, FieldFight f, long now)
    {
        var ui = UIState.Instance();
        var manager = ActionManager.Instance();
        if (ui == null || manager == null || manager->ActionQueued || manager->AreaTargetingActionId != 0 ||
            combatTargets.SoftTarget != null || !LiveEnemy(enemy) || !AttackAllowed(actor, enemy, out var ready) ||
            !ready) return false;
        ref var attack = ref ui->WeaponState.AutoAttackState;
        if (combatTargets.Target?.GameObjectId != f.Enemy)
        {
            if (f.Borrowed || attack.IsAutoAttacking) return false;
            f.Previous = combatTargets.Target?.GameObjectId ?? 0;
            combatTargets.Target = enemy;
            if (combatTargets.Target?.GameObjectId != f.Enemy) return false;
            f.Borrowed = true;
        }
        if (!attack.IsAutoAttacking && now >= f.NextAttack)
        {
            f.NextAttack = now + 1200;
            if (SetFieldAttack(ui, true)) f.AutoAttack = true;
        }
        return attack.IsAutoAttacking || f.AutoAttack || flags[ConditionFlag.InCombat];
    }

    private static unsafe bool SetFieldAttack(UIState* ui, bool enable)
    {
        ref var attack = ref ui->WeaponState.AutoAttackState;
        if (attack.IsAutoAttacking == enable) return true;
        if (AutoAttackState.MemberFunctionPointers.Set != null) return attack.Set(enable);
        // Older clients may expose the general attack action only. Submit
        // a toggle only after observing the opposite state on our own target.
        var manager = ActionManager.Instance();
        return manager != null && !manager->ActionQueued && manager->AreaTargetingActionId == 0 &&
            ActionManager.MemberFunctionPointers.UseAction != null &&
            manager->UseAction(ActionType.GeneralAction, 1, 0xE0000000);
    }

    private bool FinishCombat(long now, string reason, bool engaged, bool defer = false)
    {
        if (fight == null) return false;
        ResetCombat(resetRotation: !engaged);
        nextCombatScan = now + 450;
        if (!defer && Executing && !recovery.Pending)
            Recover(reason, failure: false, interruptedRoute: true);
        return true;
    }

    private unsafe void ResetCombat(bool resetRotation = true)
    {
        var f = fight;
        fight = null;
        fieldRotation?.End(resetRotation);
        combatPolicy.ClearRide();
        nextCombatScan = 0;
        if (f == null) return;
        if (f.Pursuing) nav.Stop();
        ride.Reset();
        try
        {
            if (!client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                f.Territory != client.TerritoryType || objects.LocalPlayer?.EntityId != f.Player ||
                combatTargets.Target?.GameObjectId != f.Enemy) return;
            var ui = UIState.Instance();
            if (f.AutoAttack && ui != null && ui->WeaponState.AutoAttackState.IsAutoAttacking)
                SetFieldAttack(ui, false);
            if (f.Borrowed && combatTargets.Target?.GameObjectId == f.Enemy)
                combatTargets.Target = f.Previous != 0 && objects.SearchById(f.Previous) is { IsTargetable: true } prior
                    ? prior : null;
        }
        catch (Exception e)
        {
            log.Warning("[WAYFINDER] 战斗目标已变化，已交还控制。{Error}", e.GetType().Name);
        }
    }
}
