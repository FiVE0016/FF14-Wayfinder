using System.Numerics;
using Wayfinder;

internal static class FieldCombatTests
{
    internal static void Run()
    {
        static void Check(bool result, string text)
        {
            if (!result) throw new InvalidOperationException(text);
        }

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
