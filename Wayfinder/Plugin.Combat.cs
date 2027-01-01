using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly ITargetManager combatTargets;
    private readonly FieldCombatPolicy combatPolicy = new();
    private readonly QuestReader.BattleVisit battleVisit = new();
    private FieldRotations? fieldRotation;
    private ICallGateProvider<bool>? fieldCombatApi;
    private ICallGateProvider<ulong, ulong, bool>? fieldTargetApi;
    private FieldTargetWrite? fieldWrite;

    private void RegisterFieldCombat()
    {
        try
        {
            var api = pi.GetIpcProvider<bool>("Wayfinder.FieldCombat.Armed");
            api.RegisterFunc(() => !disposed && framework.IsInFrameworkUpdateThread &&
                fight is { } f && f.ArmedUntil > Environment.TickCount64 &&
                combatTargets.Target?.GameObjectId == f.Enemy && combatTargets.SoftTarget == null &&
                !client.IsPvP && client.TerritoryType == f.Territory && objects.LocalPlayer?.EntityId == f.Player);
            fieldCombatApi = api;
            var target = pi.GetIpcProvider<ulong, ulong, bool>("Wayfinder.FieldCombat.TargetWrite");
            target.RegisterFunc((current, requested) => framework.IsInFrameworkUpdateThread &&
                fieldWrite is { } write && write.Matches(current, requested));
            fieldTargetApi = target;
        }
        catch (Exception e) { log.Warning("[WAYFINDER] 野外战斗状态联动未启用。{Error}", e.GetType().Name); }
    }

    private void UnregisterFieldCombat()
    {
        fieldWrite = null;
        try { fieldTargetApi?.UnregisterFunc(); }
        catch (Exception e) { log.Warning("[WAYFINDER] 注销战斗选敌联动失败。{Error}", e.GetType().Name); }
        try { fieldCombatApi?.UnregisterFunc(); }
        catch (Exception e) { log.Warning("[WAYFINDER] 注销野外战斗状态失败。{Error}", e.GetType().Name); }
    }
    private FieldFight? fight;
    private (uint Id, byte Sequence, ushort Territory, uint Reward, HuntDrop? Drop, uint Encounter) combatStage;
    private QuestReader.ItemSpawn[] itemSpawns = [];
    private uint[] enemyBases = [];
    private long nextCombatScan, skipEnemyUntil;
    private (uint Quest, string? Category, long At) lastHuntReport;
    private ulong skipEnemy;

    // Keep identifiers only. A dead or despawned actor can be replaced between frames.
    private sealed class FieldFight(uint player, uint territory, uint job, ulong enemy, long now)
    {
        internal readonly uint Player = player, Territory = territory, Job = job;
        internal readonly ulong Enemy = enemy;
        internal long Progress = now, NextAttack, LastEngaged, NextSkill, ArmedUntil, NextReason;
        internal string LastReason = "", RotationStatus = "";
        internal uint Hp = uint.MaxValue, HuntBase;
        internal bool Borrowed, AutoAttack, Pursuing, Defending, LocalPursuit, PendingPursuit;
        internal PathfinderAim? Pursuit;
#if JOURNAL
        internal string? RecordedRotation;
#endif
        internal ulong Previous;
    }

    // One source for both the combat gate and the reason recorded during approach.
    private string? FieldBlock()
    {
        if (!Executing) return "当前未执行任务";
        if (!options.AutoEncounter && !options.AutoFieldCombat) return "野外战斗未启用";
        if (run.Active && run.Mode == RouteMode.Lead) return "当前为仅带路模式";
        if (!client.IsLoggedIn || flags[ConditionFlag.LoggingOut]) return "登录状态变化";
        if (client.IsPvP) return "对战区域";
        if (client.TerritoryType is 0 or > ushort.MaxValue || flags[ConditionFlag.BetweenAreas] ||
            flags[ConditionFlag.BetweenAreas51]) return "区域切换中";
        if (!identity.IsLoaded || identity.ContentId == 0 || identity.ContentId != ExecutionOwner)
            return "角色未就绪或执行角色变化";
        if (flags[ConditionFlag.Unconscious]) return "角色无法行动";
        if (flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] ||
            flags[ConditionFlag.BoundByDuty95] || flags[ConditionFlag.InDeepDungeon]) return "副本中";
        if (flags[ConditionFlag.Crafting] || flags[ConditionFlag.Gathering] || flags[ConditionFlag.Fishing])
            return "制作、采集或钓鱼中";
        if (flags[ConditionFlag.TradeOpen]) return "交易窗口打开";
        if (flags[ConditionFlag.PlayingMiniGame]) return "小游戏中";
        if (flags[ConditionFlag.RolePlaying]) return "剧情扮演中";
        if (flags[ConditionFlag.CarryingItem] || flags[ConditionFlag.CarryingObject]) return "搬运中";
        if (InMovie) return "过场中";
        if (flags[ConditionFlag.Occupied] || dialog.InEvent) return "交互事件占用";
        if (nav.ManualMovement) return "正在手动移动";
        if (ride.InWater) return ride.Diving ? "潜水中" : "游泳中";
        if (crystals.ConfirmPending) return "等待传送确认";
        if (ferry.Occupied) return "交通或事件占用";
        return ride.Restricted ? "特殊载具或骑乘受限" : null;
    }

    private Objective? CombatSite(bool engaged)
    {
        if (!options.AutoFieldCombat || !run.Active || recovery.Pending || procurement != null || chosen == 0 || run.QuestId != chosen ||
            selected is not { } quest || quest.Id != chosen || zone != client.TerritoryType ||
            run.State is not (Journey.Planning or Journey.Travelling or Journey.AwaitProgress or Journey.Verifying)) return null;
        var goal = run.Locked ?? (goals.Length == 1 ? goals[0] : null);
        if (goal == null || !Expedition.CanAct(goal, zone)) return null;
        // The expedition can still be locked on Fight during the frame that
        // the live search switches to Talk. Never pull another mob over it.
        if (!engaged && goal.Search is [{ AfterBattle: not null } link] &&
            goals.Any(g => g is { Kind: GoalKind.Talk, Discovered: true } &&
                g.Marker == goal.Marker && g.DataId == link.Actor && g.Territory == zone)) return null;
        if (!run.Current(quest, reader.ReadProgress(quest)))
        {
            // A wave may engage on the frame the use bit changes, before Tick
            // can advance. Re-read the live stage instead of pulling from a stale site.
            if (!engaged || goal.RewardItemId == 0 ||
                reader.ReadObjectives(quest, zone, position) is not [{ Kind: GoalKind.Fight,
                    ProgressVerified: true } fresh] || fresh.RewardItemId != goal.RewardItemId ||
                !Expedition.CanAct(fresh, zone)) return null;
            goal = fresh;
        }
        if (goal.RewardItemId != 0 && (goal.Kind != GoalKind.Fight || !goal.ProgressVerified)) return null;
        // Interactions may spawn a second wave, but never authorise a fresh pull.
        if (goal is not { Kind: GoalKind.Fight, DataId: 0, ObjectId: 0 } &&
            !(engaged && goal.Kind is GoalKind.Talk or GoalKind.Interact or GoalKind.Visit)) return null;
        if (goal.Drop is { } activeDrop &&
            (!goals.Any(g => g.Drop == activeDrop) || reader.DropFinished(quest, activeDrop))) return null;
        var key = (quest.Id, quest.Sequence, zone, goal.RewardItemId, goal.Drop, goal.EncounterEnemy);
        if (combatStage != key)
        {
            itemSpawns = goal.RewardItemId == 0 ? [] : reader.ItemSpawns(quest, zone);
            enemyBases = goal.EncounterEnemy != 0 ? [goal.EncounterEnemy] : goal.Drop is { } drop ? [drop.Enemy] :
                goal.RewardItemId == 0 ? reader.EnemyBaseIds(quest, zone) :
                itemSpawns.Select(s => s.BaseId).Distinct().ToArray();
#if JOURNAL
            if (goal.Drop is { } target && options.Diagnostics)
                WayJournal.Note("锁定掉落目标", $"任务 {quest.Id} 阶段 {quest.Sequence} 条目 {target.Slot} " +
                    $"区域 {zone} 标记 {target.Marker} 讨伐表号 {target.Enemy} 掉落表号 {target.Item}");
#endif
            combatStage = key;
        }
        return enemyBases.Length != 0 ? goal : null;
    }

    private static bool LiveEnemy(IBattleNpc npc, bool verified = false)
    {
        if (npc is not { ObjectKind: ObjectKind.BattleNpc, Address: not 0, IsDead: false, IsTargetable: true, CurrentHp: > 0 } ||
            npc.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue || !Expedition.Valid(npc.Position)) return false;
        var status = npc.StatusFlags;
        return FieldCombatPolicy.Candidate((status & StatusFlags.Hostile) != 0, verified,
            npc.BattleNpcKind == BattleNpcSubKind.Combatant,
            (status & (StatusFlags.PartyMember | StatusFlags.AllianceMember | StatusFlags.Friend)) != 0);
    }

    private bool HuntReportDue(long now, string category) => options.Diagnostics &&
        (lastHuntReport.Quest != chosen || now - lastHuntReport.At >= (lastHuntReport.Category == category ? 4000 : 500));

    private void HuntReport(long now, string reason, string? category = null)
    {
        if (!HuntReportDue(now, category ?? reason)) return;
        lastHuntReport = (chosen, category ?? reason, now);
#if JOURNAL
        WayJournal.Note("讨伐复核", $"任务 {chosen} {reason}");
#endif
        log.Information("[WAYFINDER] 任务 {Quest} 讨伐复核 · {Reason}", chosen, reason);
    }

    private readonly record struct HuntContact(ulong Instance, Vector3 Point);

    private Vector3? HuntApproach(Objective goal, long now) => FindHunt(goal, now, 0)?.Point;

    private HuntContact? FindHunt(Objective goal, long now, ulong preferred)
    {
        if (!goal.RoamingHunt || goal.Territory != zone || !options.AutoFieldCombat || run.Mode == RouteMode.Lead)
            return null;
        if (FieldBlock() is { } blocked) { HuntReport(now, blocked); return null; }
        if (flags[ConditionFlag.InCombat]) { HuntReport(now, "已进入战斗，交给战斗处理"); return null; }
        if (combatTargets.SoftTarget != null)
        { HuntReport(now, "保留玩家软目标。"); return null; }
        if (objects.LocalPlayer is not { ClassJob.IsValid: true } player || player.ClassJob.Value.Role == 0)
        { HuntReport(now, "未确认战斗职业。"); return null; }
        if (CombatSite(false) is not { RoamingHunt: true } site || !Expedition.Same(site, goal))
        { HuntReport(now, "当前进度、锁定目标或讨伐编号未通过复核。"); return null; }
        Vector3? point = null;
        ulong instance = 0;
        var best = float.PositiveInfinity;
        int matched = 0, live = 0, passive = 0, busy = 0;
        foreach (var obj in objects)
        {
            if (obj is not IBattleNpc npc || !enemyBases.Contains(npc.BaseId)) continue;
            matched++;
            if (!LiveEnemy(npc, true) || npc.GameObjectId == skipEnemy && now < skipEnemyUntil) continue;
            live++;
            var status = npc.StatusFlags;
            if ((status & StatusFlags.Hostile) == 0) passive++;
            if ((status & StatusFlags.InCombat) != 0) { busy++; continue; }
            var at = npc.Position;
            var score = FieldCombatPolicy.ApproachScore(site, player.Position, at, true, false);
            if (!float.IsFinite(score) || score >= best && npc.GameObjectId != preferred) continue;
            point = at;
            best = score;
            instance = npc.GameObjectId;
            if (instance == preferred) break;
        }
        var category = point.HasValue ? "可接近" : "等待目标";
        if (HuntReportDue(now, category))
        {
            var distance = point is { } atPoint
                ? $" 距离 {Vector3.Distance(player.Position, atPoint):F1} 米 高差 {atPoint.Y - player.Position.Y:F1} 米"
                : "";
            HuntReport(now, $"编号匹配 {matched}，可选 {live}，无敌对标志 {passive}，已接战 {busy}，圈内可接近 {point.HasValue}。{distance}", category);
        }
        return point is { } found ? new HuntContact(instance, found) : null;
    }

    // This check only ends movement. FieldEnemy still owns target validation
    // and skill permission, including the live quest and engagement checks.
    private bool HuntWithinReach(IPlayerCharacter actor, ulong instance)
    {
        if (instance == 0 || actor.Address == 0 || !actor.ClassJob.IsValid ||
            objects.SearchById(instance) is not IBattleNpc npc || !enemyBases.Contains(npc.BaseId) ||
            !LiveEnemy(npc, true) || (npc.StatusFlags & StatusFlags.InCombat) != 0 ||
            !AttackAllowed(actor, npc, out var inRange)) return false;
        if (inRange) return true;
        var job = actor.ClassJob.RowId;
        var skill = FieldCombatPolicy.Starter(job, true);
        return skill != 0 && skill == FieldCombatPolicy.Starter(job, false) && SkillInRange(actor, npc, skill);
    }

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

    private static bool AimedAtPlayer(IBattleNpc npc, IPlayerCharacter player) =>
        FieldCombatPolicy.AimedAtPlayer(player.GameObjectId, npc.TargetObjectId,
            npc.IsCasting, npc.IsCasting ? npc.CastTargetObjectId : 0);

    private static bool CanDefendAgainst(IBattleNpc enemy, IGameObject? current) =>
        FieldCombatPolicy.CanDefendAgainst(enemy.GameObjectId, current?.GameObjectId ?? 0,
            current is { IsTargetable: true, IsDead: false });

    private bool StillEnemy(IBattleNpc enemy, FieldFight f)
    {
        if (enemy.GameObjectId != f.Enemy || enemy.Address == 0) return false;
        if (!f.Defending) return LiveEnemy(enemy, f.HuntBase != 0 && f.HuntBase == enemy.BaseId);
        return objects.LocalPlayer is { } actor && actor.EntityId == f.Player &&
            enemy.BattleNpcKind == BattleNpcSubKind.Combatant && LiveEnemy(enemy, true) &&
            FieldCombatPolicy.Retaliate(flags[ConditionFlag.InCombat],
                (enemy.StatusFlags & StatusFlags.InCombat) != 0, AimedAtPlayer(enemy, actor), OwnEnmity(enemy.EntityId));
    }

    private IBattleNpc? FieldEnemy(IPlayerCharacter player, Objective? site, bool engaged, long now,
        out bool inRange, out bool questEnemy, out bool defending)
    {
        IBattleNpc? best = null;
        inRange = questEnemy = defending = false;
        var selectedTarget = engaged ? combatTargets.Target : null;
        var score = float.MaxValue;
        foreach (var obj in objects)
        {
            if (obj is not IBattleNpc { Address: not 0 } npc ||
                npc.GameObjectId == skipEnemy && now < skipEnemyUntil) continue;
            var quest = site != null && enemyBases.Contains(npc.BaseId) &&
                (site.Search is not [{ AfterBattle: { } rescue }] || engaged ||
                    fight?.Enemy == npc.GameObjectId || rescue.Matches(npc.BaseId, npc.Position)) &&
                (site.RewardItemId == 0 || engaged || fight?.Enemy == npc.GameObjectId ||
                 itemSpawns.Any(s => s.Matches(npc.BaseId, npc.Position)));
            // Recovery deliberately has no quest site. Check direct attacks
            // before the hostility hint so a passive add can still qualify.
            var aimed = engaged && AimedAtPlayer(npc, player);
            if (!quest && !(aimed && options.AutoEncounter)) continue;
            var distance = Vector3.Distance(player.Position, npc.Position);
            var reason = FieldCombatPolicy.Classify(options.AutoEncounter, engaged,
                (npc.StatusFlags & StatusFlags.InCombat) != 0, aimed,
                quest, distance, quest ? Vector3.Distance(site!.Position, npc.Position) : float.PositiveInfinity,
                engaged && (quest || aimed) && OwnEnmity(npc.EntityId),
                quest ? FieldCombatPolicy.SearchRange(site!) : 48);
            if (quest && !engaged && distance > 45 && site is { RoamingHunt: true } &&
                LiveEnemy(npc, true) && float.IsFinite(FieldCombatPolicy.ApproachScore(site, player.Position,
                    npc.Position, true, (npc.StatusFlags & StatusFlags.InCombat) != 0)))
                run.ObserveHuntContact(site, now);
            var attacker = reason == FieldOpponent.Attacker;
            if (reason == FieldOpponent.None || attacker && npc.BattleNpcKind != BattleNpcSubKind.Combatant ||
                engaged && !CanDefendAgainst(npc, selectedTarget) ||
                !LiveEnemy(npc, attacker || quest && (site!.RoamingHunt || site.RewardItemId != 0))) continue;
            // Never switch a healthy target just because another mob moved closer.
            var rank = npc.GameObjectId == fight?.Enemy ? -1 : distance;
            if (rank >= score) continue;
            if (!AttackAllowed(player, npc, out var ready))
            {
                if (quest && site!.RoamingHunt && !ride.Mounted)
                    HuntReport(now, "已匹配任务怪，游戏尚未允许攻击，保留当前目标。");
                continue;
            }
            score = rank;
            best = npc;
            inRange = ready;
            questEnemy = quest;
            defending = attacker;
        }
        return best;
    }

    // Called after character ownership, manual movement and instance checks, before
    // normal movement and interaction. Live quest progress remains the only completion signal.
    private bool UpdateCombat(long now)
    {
        if (FieldBlock() != null || objects.LocalPlayer is not { IsDead: false, CurrentHp: > 0, Address: not 0,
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
        {
#if JOURNAL
            WayJournal.Note("战斗目标或角色状态变化", "释放本次战斗控制", source: "来源未明");
#endif
            return FinishCombat(now, "战斗目标或角色状态变化。", engaged);
        }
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

        var enemy = FieldEnemy(actor, site, engaged, now, out var inRange, out var questEnemy, out var defending);
        if (enemy == null)
            return FinishCombat(now, "已无可确认的战斗目标。", engaged);
        if (questEnemy && engaged && liveSearch != null &&
            site?.Search is [{ AfterBattle: { } rescue }] && rescue.Matches(enemy.BaseId, enemy.Position))
            battleVisit.Ready(liveSearch, rescue, actor.Position, now, !ride.Flying && !ride.Transition, fighting: true);
        if (fight is { } prior && prior.Enemy != enemy.GameObjectId)
            return FinishCombat(now, "正在重选已确认的敌人。", engaged);
        if (fight == null)
        {
            if (actor.IsCasting || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]) return false;
            fight = new(actor.EntityId, client.TerritoryType, actor.ClassJob.RowId, enemy.GameObjectId, now);
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            ride.Reset();
            Note(defending ? $"已确认正在攻击自己的敌人 {enemy.BaseId}，继续应战。" :
                $"已确认本阶段讨伐目标 {enemy.BaseId}。");
        }
        var f = fight;
        // FieldEnemy has just rechecked the quest, engagement, and native
        // action target on this frame. Do not retain permission across scans.
        f.HuntBase = questEnemy && (site!.RoamingHunt || site.RewardItemId != 0) ? enemy.BaseId : 0;
#if JOURNAL
        if (f.Hp == uint.MaxValue || f.Defending != defending)
            WayJournal.Note(defending ? "保护性应战" : "选择讨伐目标",
                $"任务目标 {questEnemy} 讨伐表号 {f.HuntBase} 已交战 {engaged} 射程内 {inRange}");
#endif
        f.Defending = defending;
        if (enemy.CurrentHp < f.Hp) f.Progress = now;
        f.Hp = enemy.CurrentHp;
        if (now - f.Progress >= 30_000)
        {
#if JOURNAL
            WayJournal.Note("战斗持续未推进", $"已交战 {engaged} 已追击 {f.Pursuing}", true);
#endif
            skipEnemy = f.Enemy;
            skipEnemyUntil = now + 15000;
            var defer = !engaged && BatchActive && run.Active && !recovery.Pending && !UnsettledTravel;
            FinishCombat(now, "暂时无法接近或伤害目标，重新核对路线。", engaged, defer);
            if (defer) FinishBatchItem(now, false, "本阶段战斗目标持续不可达。");
            return true;
        }
        if (nav.Stopping && nav.AwaitStop(now) != TravelState.Arrived)
        {
            CombatWait(f, now, "等待上一路线释放移动。");
            return true;
        }
        if (ride.Mounted)
        {
            if (f.Pursuit != null)
            {
                nav.StopForInteraction(now);
                f.Pursuit = null;
                f.LocalPursuit = true;
                return true;
            }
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
        else if (f.LastEngaged != 0 && !FieldCombatPolicy.RetainRotation(options.RestoreRotation, now, f.LastEngaged, questEnemy))
            fieldRotation?.End(reset: false);
        if (actor.IsCasting || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87]) return true;
        // Claim only an actual attacker before pursuing. If the player or
        // another target owner intervenes, do not chase a rejected target.
        if (f.Defending && !BindFieldTarget(enemy, f, now)) return true;
        var job = actor.ClassJob.RowId;
        var distant = FieldCombatPolicy.Starter(job, true);
        var rangedJob = distant != 0 && distant == FieldCombatPolicy.Starter(job, false);
        var canReach = !inRange && distant != 0 && SkillInRange(actor, enemy, distant);
        if (!inRange && !canReach && !engaged && f.LastEngaged == 0 && fieldRotation?.Active == true)
        {
            f.ArmedUntil = 0;
            fieldRotation.End(reset: false);
        }
        // Approach remains mandatory for melee. A ranged opener during a stalled
        // approach must not turn a melee job into a permanent throwing rotation.
        if (!inRange && !(canReach && rangedJob))
        {
            if (canReach && (f.Defending || !engaged || now - f.Progress >= 2000) && BindFieldTarget(enemy, f, now))
            {
                ArmFieldRotation(f, now, engaged, questEnemy, canReach);
                if (now >= f.NextSkill && (!engaged || f.NextSkill == 0 || now - f.Progress >= 2000) &&
                    TryFieldSkill(actor, enemy, f, distant, now)) return true;
            }
            var distance = Vector3.Distance(actor.Position, enemy.Position);
            var radius = FieldCombatPolicy.ApproachRadius(actor.ClassJob.RowId, enemy.HitboxRadius);
#if JOURNAL
            if (!f.Pursuing) WayJournal.Note("开始接近敌人", $"距离 {distance:F1} 米");
#endif
            f.Pursuing = true;
            if (TryPathfinderPursuit(f, enemy.Position, distance, radius, now)) return true;
            // A close enemy may still be behind terrain. Request a closer stand.
            if (distance <= radius) radius = Math.Max(.5f, distance * .6f);
            var move = nav.Move(actor.Position, enemy.Position, radius, now, approach: true,
                interaction: new WayNavigation.StandTarget(WayNavigation.StandSite.TaskActor,
                    enemy.GameObjectId, enemy.BaseId), liveHunt: true);
            if (move == TravelState.Blocked && nav.Exhausted &&
                TryPathfinderPursuit(f, enemy.Position, distance, radius, now, localExhausted: true)) return true;
            if (move == TravelState.Blocked) nextCombatScan = now + 1200;
            CombatWait(f, now, move == TravelState.Blocked ? nav.Status : "正在接近已确认的战斗目标。");
            return true;
        }
        if (f.Pursuing)
        {
            nav.StopForInteraction(now);
            f.Pursuing = false;
            f.PendingPursuit = false;
            f.Pursuit = null;
            return true;
        }
        // Another provider can still be processing a cancelled movement. Never
        // let its occupancy prevent attacking a confirmed, reachable enemy.
        if (!BindFieldTarget(enemy, f, now)) return true;
        ArmFieldRotation(f, now, engaged, questEnemy, inRange || canReach);
        if (inRange) StartFieldAttack(f, now);
        if (FieldCombatPolicy.CanOpen(now, f.Progress, f.NextSkill, fieldRotation?.Active == true, engaged) &&
            TryFieldSkill(actor, enemy, f, FieldCombatPolicy.Starter(job, false), now)) return true;
        CombatWait(f, now, engaged ? fieldRotation!.Status : "正在向已确认的任务目标发起攻击。");
        return true;
    }

    private void ArmFieldRotation(FieldFight f, long now, bool engaged, bool questEnemy, bool reachable)
    {
        if (!FieldCombatPolicy.MayArm(engaged, questEnemy, f.LastEngaged, reachable, f.Enemy,
                combatTargets.Target?.GameObjectId ?? 0, combatTargets.SoftTarget != null)) return;
        f.ArmedUntil = now + 500;
        fieldRotation ??= new(pi, log);
        fieldRotation.Engage(now, options.FieldRotationPreference);
#if JOURNAL
        var provider = fieldRotation.JournalProvider;
        if (f.RecordedRotation != provider)
        {
            f.RecordedRotation = provider;
            WayJournal.Note("核对战斗循环", $"外部循环 {provider}，已交战 {engaged}");
        }
#endif
        if (options.Diagnostics && f.RotationStatus != fieldRotation.Status)
        {
            f.RotationStatus = fieldRotation.Status;
            log.Information("[WAYFINDER] 野外战斗循环 · {Status}", f.RotationStatus);
        }
    }

    private void CombatWait(FieldFight f, long now, string reason)
    {
        if (f.LastReason == reason && now < f.NextReason) return;
        f.LastReason = reason;
        f.NextReason = now + 4000;
#if JOURNAL
        if (now - f.Progress >= 3200)
            WayJournal.Note("等待战斗进展", $"已等待 {(now - f.Progress) / 1000} 秒 选敌 {f.Borrowed} 普攻 {f.AutoAttack} 追击 {f.Pursuing}");
#endif
        Note(reason);
        if (options.Diagnostics && now - f.Progress >= 3200)
            log.Information("[WAYFINDER] 战斗等待 {Reason}，无伤害进度 {Elapsed} 秒，已临时选敌 {Target}，已提交普攻 {Auto}，循环 {Active}。",
                reason, (now - f.Progress) / 1000, f.Borrowed, f.AutoAttack, fieldRotation?.Active == true);
    }

    // AETHER GHOST checks the loaded caller, the exact transition and
    // manual ownership. The rotation remains paused until readback.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void WriteFieldTarget(FieldFight f, IGameObject? target, bool restore)
    {
        if (fieldWrite != null || !framework.IsInFrameworkUpdateThread || client.IsPvP || !client.IsLoggedIn ||
            client.TerritoryType != f.Territory || objects.LocalPlayer?.EntityId != f.Player ||
            combatTargets.SoftTarget != null || (restore ? !f.Borrowed : disposed || fight != f)) return;
        var requested = target?.GameObjectId ?? 0;
        if (restore && requested != 0 && requested != f.Previous) return;
        var write = new FieldTargetWrite(f.Enemy, restore ? requested : f.Previous, restore);
        if (!write.Matches(combatTargets.Target?.GameObjectId ?? 0, requested)) return;
        fieldWrite = write;
        try { combatTargets.Target = target; }
        finally { fieldWrite = null; }
    }

    private unsafe bool BindFieldTarget(IBattleNpc enemy, FieldFight f, long now)
    {
        var current = combatTargets.Target;
        if (combatTargets.SoftTarget != null || !StillEnemy(enemy, f) ||
            f.Defending && !CanDefendAgainst(enemy, current)) return false;
        if (current?.GameObjectId == f.Enemy) return true;
        var ui = UIState.Instance();
        if (ui == null || !FieldCombatPolicy.CanBind(f.Borrowed, ui->WeaponState.AutoAttackState.IsAutoAttacking,
                current is IBattleNpc npc && LiveEnemy(npc)))
        {
            CombatWait(f, now, "正在普攻其他有效目标，保留当前选敌。");
            return false;
        }
        f.Previous = current?.GameObjectId ?? 0;
        WriteFieldTarget(f, enemy, restore: false);
        if (combatTargets.Target?.GameObjectId != f.Enemy)
        {
            CombatWait(f, now, "游戏尚未确认战斗目标，将重试。");
            return false;
        }
        f.Borrowed = true;
#if JOURNAL
        WayJournal.Note("战斗目标已回读确认");
#endif
        if (options.Diagnostics) log.Information("[WAYFINDER] 已核实临时战斗目标 {Base}，等待攻击条件。", enemy.BaseId);
        return true;
    }

    private unsafe void StartFieldAttack(FieldFight f, long now)
    {
        var ui = UIState.Instance();
        var manager = ActionManager.Instance();
        if (ui == null || manager == null || combatTargets.Target?.GameObjectId != f.Enemy ||
            combatTargets.SoftTarget != null || ui->WeaponState.AutoAttackState.IsAutoAttacking ||
            now < f.NextAttack || manager->ActionQueued || manager->AreaTargetingActionId != 0) return;
        f.NextAttack = now + 1200;
#if JOURNAL
        WayJournal.Note("尝试开启普攻");
#endif
        if (SetFieldAttack(ui, true)) f.AutoAttack = true;
        else CombatWait(f, now, "游戏暂未允许开启普攻，继续核对基础技能与循环。");
    }

    private static unsafe bool SkillInRange(IPlayerCharacter actor, IBattleNpc enemy, uint skill) =>
        ActionManager.MemberFunctionPointers.CanUseActionOnTarget != null &&
        ActionManager.MemberFunctionPointers.GetActionInRangeOrLoS != null &&
        ActionManager.CanUseActionOnTarget(skill, (GameObject*)enemy.Address) &&
        ActionManager.GetActionInRangeOrLoS(skill, (GameObject*)actor.Address, (GameObject*)enemy.Address) == 0;

    private unsafe bool TryFieldSkill(IPlayerCharacter actor, IBattleNpc enemy, FieldFight f, uint basic, long now)
    {
        var manager = ActionManager.Instance();
        if (basic == 0 || manager == null || manager->ActionQueued || manager->AreaTargetingActionId != 0 ||
            manager->AnimationLock > 0 || combatTargets.SoftTarget != null ||
            combatTargets.Target?.GameObjectId != f.Enemy ||
            !StillEnemy(enemy, f) ||
            ActionManager.MemberFunctionPointers.UseAction == null ||
            ActionManager.MemberFunctionPointers.GetActionStatus == null ||
            ActionManager.MemberFunctionPointers.GetAdjustedActionId == null) return false;
        f.NextSkill = now + 700;
        var action = manager->GetAdjustedActionId(basic);
        if (action == 0 || data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(action) is not
                { IsPvP: false, CanTargetHostile: true, CanTargetSelf: false, TargetArea: false, EffectRange: 0 } row ||
            row.ActionCategory.RowId is not (2 or 3) || row.ClassJobLevel > actor.Level ||
            !SkillInRange(actor, enemy, action)) return false;
        var status = manager->GetActionStatus(ActionType.Action, action, f.Enemy);
        if (status != 0)
        {
#if JOURNAL
            if (now - f.Progress >= 3500 && now >= f.NextReason)
                WayJournal.Note("基础技能暂不可用", $"技能 {action} 状态 {status}");
#endif
            if (options.Diagnostics && now - f.Progress >= 3500)
                CombatWait(f, now, $"基础技能 {action} 暂不可用，游戏返回 {status}。");
            return false;
        }
        if (combatTargets.Target?.GameObjectId != f.Enemy ||
            !SendFieldAction(manager, ActionType.Action, action, f.Enemy)) return false;
        f.NextSkill = now + 2500;
        f.ArmedUntil = now + 500;
#if JOURNAL
        WayJournal.Note("单体技能已请求", $"技能 {action}");
#endif
        Note($"已向核实的战斗目标请求单体技能 {action}，等待生效。");
        return true;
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
            SendFieldAction(manager, ActionType.GeneralAction, 1, 0xE0000000);
    }

    private static unsafe bool SendFieldAction(ActionManager* manager, ActionType type, uint id, ulong target)
    {
#if JOURNAL
        using var scope = PluginActionScope.Enter((uint)type, id);
#endif
        return manager->UseAction(type, id, target);
    }

    private bool FinishCombat(long now, string reason, bool engaged, bool defer = false)
    {
        if (fight == null) return false;
#if JOURNAL
        WayJournal.Note("结束本次应战", $"仍在战斗 {engaged} 暂放 {defer}");
#endif
        ResetCombat(resetRotation: !engaged);
        nextCombatScan = engaged ? now : now + 450;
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
            if (!client.IsLoggedIn || client.IsPvP || ExecutionOwner != identity.ContentId ||
                flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                f.Territory != client.TerritoryType || objects.LocalPlayer?.EntityId != f.Player ||
                combatTargets.Target?.GameObjectId != f.Enemy) return;
            var ui = UIState.Instance();
            if (f.AutoAttack && ui != null && ui->WeaponState.AutoAttackState.IsAutoAttacking)
                SetFieldAttack(ui, false);
            if (f.Borrowed && combatTargets.Target?.GameObjectId == f.Enemy)
                WriteFieldTarget(f, f.Previous != 0 && objects.SearchById(f.Previous) is { IsTargetable: true } prior
                    ? prior : null, restore: true);
        }
        catch (Exception e)
        {
            log.Warning("[WAYFINDER] 战斗目标已变化，已交还控制。{Error}", e.GetType().Name);
        }
    }
}
