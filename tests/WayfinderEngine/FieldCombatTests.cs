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
