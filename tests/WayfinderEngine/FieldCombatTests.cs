using System.Numerics;
using Wayfinder;

internal static class FieldCombatTests
{
    internal static void HuntLanding()
    {
        var player = new Vector3(499.398f, 6.528f, 148.293f);
        var target = new Vector3(518.639f, 14.003f, 140.642f);
        if (!FieldCombatPolicy.NearHunt(player, target) || FieldCombatPolicy.HuntLanding(player, target))
            throw new InvalidOperationException("已发现坡上目标，不能在坡下提前降落");
        if (!FieldCombatPolicy.HuntLanding(target + new Vector3(3, 5, 4), target) ||
            FieldCombatPolicy.HuntLanding(target - Vector3.UnitY * 4, target) ||
            FieldCombatPolicy.HuntLanding(target + Vector3.UnitZ * 6, target))
            throw new InvalidOperationException("降落需同时核对平面距离与垂直方向");
        if (!FieldCombatPolicy.RefreshHuntPoint(player, target + Vector3.UnitX * 6, target) ||
            FieldCombatPolicy.RefreshHuntPoint(player, target + Vector3.UnitX, target))
            throw new InvalidOperationException("只在现场位置明显改变时重算接近点");
        Console.WriteLine("通过 讨伐区坡地降落与移动目标 3 项");
    }

    internal static void Run()
    {
        static void Check(bool result, string text)
        {
            if (!result) throw new InvalidOperationException(text);
        }

        var bind = new FieldTargetWrite(41, 0, false);
        Check(bind.Matches(0, 41) && !bind.Matches(0, 42) && !bind.Matches(9, 41) &&
            !bind.Matches(41, 0) && !default(FieldTargetWrite).Matches(0, 0) &&
            !new FieldTargetWrite(0xE0000000, 0, false).Matches(0, 0xE0000000),
            "选敌授权只匹配原目标和本次已核实战斗目标，不接受替换或空请求");
        var restore = bind with { Restore = true };
        Check(restore.Matches(41, 0) && !restore.Matches(42, 0) && !restore.Matches(41, 9) &&
            (restore with { Previous = 9 }).Matches(41, 9) && !restore.Matches(0, 41),
            "仅在仍选中临时目标时允许恢复原目标或清空");
        Check(FieldCombatPolicy.MayArm(false, true, 0, true, 41, 41, false) &&
            FieldCombatPolicy.MayArm(true, false, 100, true, 41, 41, false) &&
            !FieldCombatPolicy.MayArm(false, false, 0, true, 41, 41, false) &&
            !FieldCombatPolicy.MayArm(false, true, 100, true, 41, 41, false) &&
            !FieldCombatPolicy.MayArm(false, true, 0, false, 41, 41, false) &&
            !FieldCombatPolicy.MayArm(false, true, 0, true, 41, 0, false) &&
            !FieldCombatPolicy.MayArm(true, true, 100, true, 41, 42, false) &&
            !FieldCombatPolicy.MayArm(true, true, 100, true, 41, 41, true),
            "仅确认选敌且可出手的任务开场或已接战时放行循环，不覆盖手动目标或脱战设置");
        var hunt = new Objective(0, 0, "区域", 134, new(-305.99f, -1.76f, -363.69f),
            GoalKind.Fight, 88, "任务表", RoamingHunt: true);
        Check(FieldCombatPolicy.Candidate(false, true, true, false) &&
            FieldCombatPolicy.Candidate(true, false, true, false) &&
            !FieldCombatPolicy.Candidate(false, false, true, false) &&
            !FieldCombatPolicy.Candidate(false, true, false, false) &&
            !FieldCombatPolicy.Candidate(false, true, true, true) &&
            !FieldCombatPolicy.Candidate(true, true, true, true),
            "无敌对标志时仅放行当前任务已核实的战斗怪，排除友方和非战斗对象");
        var hill = new Vector3(-314.1389f, 17.1029f, -351.2293f);
        var idle = new Vector3(-300.8011f, 18.4786f, -358.3276f);
        Check(FieldCombatPolicy.NearHunt(hill, idle) &&
            float.IsFinite(FieldCombatPolicy.ApproachScore(hunt, hill, idle,
                FieldCombatPolicy.Candidate(false, true, true, false), false)) &&
            FieldCombatPolicy.Classify(false, false, true, false, true, 15, 22) == FieldOpponent.None &&
            FieldCombatPolicy.Classify(false, false, false, false, true, 15, 22) == FieldOpponent.Objective,
            "可接近被动任务怪，不抢已接战目标");
        Check(Expedition.AboveHuntMarker(hunt, 134, hill) &&
            !Expedition.AboveHuntMarker(hunt, 135, hill) &&
            !Expedition.AboveHuntMarker(hunt with { RoamingHunt = false }, 134, hill) &&
            !Expedition.AboveHuntMarker(hunt with { Kind = GoalKind.Visit }, 134, hill) &&
            !Expedition.AboveHuntMarker(hunt, 134, hunt.Position + new Vector3(17, 19, 0)) &&
            !Expedition.AboveHuntMarker(hunt, 134, hunt.Position + Vector3.UnitY * 33) &&
            !Expedition.AboveHuntMarker(hunt, 134, hunt.Position - Vector3.UnitY * 19),
            "仅普通讨伐区中心上方允许就地复核，不能从下层、异区或固定刷怪点跳过移动");
        var quest = new QuestEntry(66001, "普通讨伐", 1);
        var route = new Expedition();
        route.Start(quest, 123, 134, RouteMode.Continuous, 1000);
        Check(route.Tick(quest, 123, false, 134, hill, [hunt], 1600, requireLanding: true).Intent == Intent.Travel &&
            route.Tick(quest, 123, false, 134, hill, [hunt], 2200, onHuntGround: true).Intent == Intent.Wait &&
            route.State == Journey.AwaitProgress && route.Steps == 0 && route.Locked == hunt,
            "抵达高于圈心的地面后核对任务怪，不重新起飞且不伪造进度");
        route = new Expedition();
        route.Start(quest, 123, 134, RouteMode.Lead, 3000);
        Check(route.Tick(quest, 123, false, 134, hill, [hunt], 3600, onHuntGround: true).Intent == Intent.Travel,
            "仅带路模式不改变原有到达标准");
        var player = new Vector3(-300.46f, 16.12f, -345.41f);
        var crab = new Vector3(-295.12f, 19.52f, -361.54f);
        var second = new Vector3(-344.62f, 16.27f, -344.60f);
        float Score(Vector3 at, bool match = true, bool busy = false) =>
            FieldCombatPolicy.ApproachScore(hunt, player, at, match, busy);
        Check(float.IsFinite(Score(crab)) && Score(crab) < Score(second) &&
            FieldCombatPolicy.NearHunt(player, crab) && !FieldCombatPolicy.NearHunt(player, hunt.Position),
            "圈心显著低于地面，优先在已核实的附近目标所在高度着陆");
        Check(float.IsPositiveInfinity(Score(crab, false)) && float.IsPositiveInfinity(Score(crab, busy: true)) &&
            float.IsPositiveInfinity(Score(hunt.Position + Vector3.UnitX * 49)) &&
            float.IsPositiveInfinity(Score(new(float.NaN, 0, 0))) &&
            float.IsPositiveInfinity(FieldCombatPolicy.ApproachScore(hunt with { RoamingHunt = false },
                player, crab, true, false)), "排除无关、战斗中、范围外、无效目标及固定刷怪触发点");
        Check(!FieldCombatPolicy.NearHunt(crab + Vector3.UnitY * 9, crab) &&
            !FieldCombatPolicy.NearHunt(crab + Vector3.UnitZ * 23, crab) &&
            FieldCombatPolicy.NearHunt(crab + new Vector3(22, 8, 0), crab),
            "不在另一层或离怪过远时提前降落");
        Check(FieldCombatPolicy.ApproachScore(hunt, new(-346.87f, .39f, -292.18f), second, true, false)
            is > (45 * 45) and < float.PositiveInfinity &&
            FieldCombatPolicy.Classify(true, false, false, false, true, 50, 40) == FieldOpponent.None,
            "可用较远的任务怪选择落点但不会扩大主动开怪范围");

        Check(FieldCombatPolicy.CanBind(false, true, false) && !FieldCombatPolicy.CanBind(false, true, true) &&
            !FieldCombatPolicy.CanBind(true, false, false), "普攻残留不阻止重新选敌，正在攻击有效目标时不抢目标");
        Check(FieldCombatPolicy.Starter(19, true) == 24 && FieldCombatPolicy.Starter(19, false) == 9 &&
            FieldCombatPolicy.Starter(20, true) == 0 && FieldCombatPolicy.Starter(20, false) == 53,
            "有远程开怪技的近战先开怪，武僧直接接近");
        foreach (var job in new uint[] { 19,20,21,22,23,24,25,27,28,30,31,32,33,34,35,36,37,38,39,40,41,42 })
            Check(FieldCombatPolicy.Starter(job, false) > 8, "各战斗职业都有基础技能");
        Check(FieldCombatPolicy.Starter(0, false) == 0 && FieldCombatPolicy.Starter(16, true) == 0,
            "未知和采集职业不发出战斗指令");
        Check(FieldCombatPolicy.CanOpen(1000, 1000, 0, false, true) &&
            !FieldCombatPolicy.CanOpen(5199, 1000, 0, true, true) &&
            FieldCombatPolicy.CanOpen(5200, 1000, 0, true, true) &&
            !FieldCombatPolicy.CanOpen(5250, 1000, 6750, true, false), "循环停手才补基础技，提交后不重复");
        var policy = new FieldCombatPolicy();
        var start = new Vector3(20, 5, 100);
        Check(policy.KeepRiding(100, start, false, true), "已在骑乘导航时优先脱离");
        for (var tick = 101; tick < 2600; tick += 10)
            Check(policy.KeepRiding(tick, start, false, true), "两次选敌之间的帧也应保留原路线");
        Check(!policy.KeepRiding(2600, start, false, true), "连续 2.5 秒未移动后识别受阻");
        Check(policy.KeepRiding(3000, start, true, false), "空中不强制下坐骑");
        Check(!policy.KeepRiding(3100, start, false, false), "无地面路线时可以准备应战");
        policy.ClearRide();
        for (var tick = 1; tick <= 100; tick++)
            Check(policy.KeepRiding(4000 + tick * 2000, start + tick * Vector3.UnitZ, false, true),
                "持续移动期间不因总行程过长中断");
        Check(FieldCombatPolicy.Classify(true, true, true, true, false, 20, 0) == FieldOpponent.Attacker,
            "允许应战正在攻击玩家的野怪");
        Check(FieldCombatPolicy.Classify(false, true, true, true, false, 20, 0) == FieldOpponent.None,
            "关闭遭遇后不接管普通野怪");
        Check(FieldCombatPolicy.Classify(true, true, true, false, false, 5, 0, true) == FieldOpponent.None,
            "仇恨表中未攻击本人的普通野怪不能触发应战");
        Check(FieldCombatPolicy.Classify(true, false, false, false, false, 1, 1) == FieldOpponent.None,
            "仅在战斗提示范围内的无关怪不发起攻击");
        Check(FieldCombatPolicy.Classify(false, false, false, false, true, 20, 40) == FieldOpponent.Objective,
            "允许主动接近任务日志已核实的敌人");
        Check(FieldCombatPolicy.Classify(false, false, true, false, true, 20, 40) == FieldOpponent.None,
            "其他玩家正在战斗的目标不主动介入");
        Check(FieldCombatPolicy.Classify(false, true, true, false, true, 20, 40, true) == FieldOpponent.Objective,
            "本人已交战的任务怪转向友方后仍属于任务");
        Check(FieldCombatPolicy.Classify(true, true, false, false, true, 2, 2) == FieldOpponent.None,
            "遭遇战期间不主动拉新的任务怪");
        Check(FieldCombatPolicy.AimedAtPlayer(9, 9, false, 0) &&
            FieldCombatPolicy.AimedAtPlayer(9, 0, true, 9) &&
            !FieldCombatPolicy.AimedAtPlayer(9, 0, false, 9) &&
            !FieldCombatPolicy.AimedAtPlayer(9, 8, true, 8) &&
            !FieldCombatPolicy.AimedAtPlayer(0, 0, false, 0) &&
            !FieldCombatPolicy.AimedAtPlayer(0xE0000000, 0xE0000000, true, 0),
            "以当前目标或正在咏唱的技能目标核实本人，不接受残留施法目标或空编号");
        Check(FieldCombatPolicy.CanDefendAgainst(17, 17, true) &&
            FieldCombatPolicy.CanDefendAgainst(17, 0, false) &&
            FieldCombatPolicy.CanDefendAgainst(17, 16, false) &&
            !FieldCombatPolicy.CanDefendAgainst(17, 16, true) &&
            !FieldCombatPolicy.CanDefendAgainst(0, 0, false),
            "续战可接替死亡或消失的目标，不抢玩家手动选中的存活目标");
        foreach (var aimed in new[] { true, false })
        foreach (var enemyCombat in new[] { true, false })
        foreach (var listed in new[] { true, false })
        foreach (var inCombat in new[] { true, false })
        foreach (var enabled in new[] { true, false })
        {
            var reason = FieldCombatPolicy.Classify(enabled, inCombat, enemyCombat, aimed, false,
                15, float.PositiveInfinity, listed);
            var expected = enabled && inCombat && aimed && (enemyCombat || listed);
            Check((reason == FieldOpponent.Attacker) == expected &&
                FieldCombatPolicy.Candidate(false, reason == FieldOpponent.Attacker, true, false) == expected &&
                !FieldCombatPolicy.Candidate(false, reason == FieldOpponent.Attacker, true, true) &&
                !FieldCombatPolicy.Candidate(false, reason == FieldOpponent.Attacker, false, false),
                "任务进度复核期间，不依赖任务编号或敌对标志，仍需本人受到攻击的证据");
        }
        var pending = new RecoveryPolicy();
        pending.Hold(new(7, quest.Id, false, 1), 100, "切换目标", false, false);
        var journal = new RecoveryPolicy.Snapshot(134, 1, 124, false);
        Check(!pending.Ready(journal, 600, true), "首次脱战记录不能立即恢复行程");
        pending.Wait();
        Check(pending.Pending && !pending.Ready(journal, 1200, true) &&
            !pending.Ready(journal with { Stamp = 125 }, 1700, true) &&
            pending.Ready(journal with { Stamp = 125 }, 2200, true),
            "重新进战撤销旧快照，脱战后等待最新任务进度稳定再恢复");
        pending.Released();
        Check(!pending.Pending, "脱战复核完成后退出恢复流程");
        Check(FieldCombatPolicy.Classify(true, false, false, false, true, 20, 55) == FieldOpponent.None &&
            FieldCombatPolicy.Classify(true, false, false, false, true, 55, 20) == FieldOpponent.None,
            "超出目标区域或追击范围不跨区引怪");
        Check(!FieldCombatPolicy.RetainRotation(true, 1001, 1000, true) &&
            FieldCombatPolicy.RetainRotation(false, 2999, 1000, true) &&
            !FieldCombatPolicy.RetainRotation(false, 3000, 1000, true) &&
            !FieldCombatPolicy.RetainRotation(false, 1100, 1000, false),
            "脱战默认立即归还，连续战斗最多两秒，目标丢失时不延长");
        Check(FieldCombatPolicy.RangedAttack(38) && !FieldCombatPolicy.RangedAttack(25) &&
            FieldCombatPolicy.ApproachRadius(23, 1) > FieldCombatPolicy.ApproachRadius(41, 1),
            "物理远程和近身普攻使用各自接近范围");
    }
}
