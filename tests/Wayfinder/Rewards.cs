using Lumina;
using Lumina.Excel.Sheets;
using static Wayfinder.QuestRewards;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void RewardFlow(GameData game)
    {
        var quest = game.Excel.GetSheet<Quest>().GetRow(66019);
        var items = game.Excel.GetSheet<Item>();
        var choices = new Option[3];
        for (var i = 0; i < choices.Length; ++i)
        {
            var item = items.GetRow(quest.OptionalItemReward[i].RowId);
            choices[i] = new(item.RowId, 1, item.Icon, i == 0, Coin(item), false, false,
                item.LevelItem.RowId, item.PriceLow);
        }
        Check(choices[2].Item == 5824 && choices[2].Value == 100 &&
            Pick(choices, 0, Policy.Smart) == 2, "本草学者的挑战，低装等手套无提升时选铜币");
        Check(Pick(choices, 0, Policy.Gear) == 0 && Pick(choices, 0, Policy.Manual) == -1,
            "装备模式和手动模式");
        choices[0] = choices[0] with { Upgrade = true };
        Check(Pick(choices, 0, Policy.Smart) == 0 && Pick(choices, 0, Policy.Coins) == 2 &&
            Pick(choices, 0, Policy.Value) == 2, "智能提升优先，货币及售价各自排序");
        choices[1] = choices[1] with { Amount = 50 };
        Check(Pick(choices, 0, Policy.Value) == 1 && Pick(choices, 2, Policy.Value) == 2,
            "按整组计算，排除已失败候选");
        Check(Pick([choices[0] with { OwnedUnique = true }, choices[2]], 0, Policy.Smart) == 1,
            "不会重复拿唯一物品");
        Check(RewardGear.Improves(8, [1], [0]) && !RewardGear.Improves(8, [1], [8]) &&
            !RewardGear.Improves(8, [1], [770]), "空槽与同装等及高装等");
        Check(RewardGear.Improves(8, [1,1], [15,7]) && !RewardGear.Improves(8, [1,-1], [7,10]) &&
            RewardGear.Improves(8, [1,-1], [5,7]), "双环和双手占位");
        Check(Available(3, 0, true) == 7 && Available(3, 5, true) == 5 && Available(3, 0, false) == 0,
            "无逐图标事件时按已核实的整张奖励画布操作，保留部分禁用状态");
        Check(SlotEvent(3, 2) == 9 && SlotEvent(3, 0) == 7 && SlotEvent(3, 3) < 0 &&
            SlotEvent(5, -1) < 0 && SlotEvent(6, 0) < 0, "可选奖励槽事件边界");
        var start = new View(Available(3, 0, true), 0, true, 123, [1,2,3]);
        Check(Pick(choices, ~start.Clickable, Policy.Coins) == 2, "还原实机初始可提交但可点击事件为零的窗口");
        var page = new QuestInteraction.RewardPage(66019, 42, 38, Policy.Smart, choices, start);
        Check(!page.Inspect(start, false) && !page.Inspect(start, false), "完成按钮从第一帧开始可用也不等于已选");
        page.Click(2, start, 1000);
        Check(!page.Inspect(start, false) && !page.Inspect(start, false), "点击无反馈不提交");
        var changed = start with { Slots = [1,2,9] };
        Check(!page.Inspect(changed, false) && page.Inspect(changed, false) && page.Selected == 2,
            "要求同一目标槽连续两次反馈");
        Check(!page.Matches(66019, 43, 38, Policy.Smart) && !page.Matches(66019, 42, 38, Policy.Manual) &&
            !page.Matches(66019, 42, 39, Policy.Smart), "奖励窗口、偏好、职业变化时重新核实");
        Check(!page.Inspect(changed with { Enabled = false }, false), "按钮禁用不可提交");
        var canvas = new QuestInteraction.RewardPage(66019, 42, 38, Policy.Coins, choices, start);
        canvas.Click(2, start, 500);
        var highlight = start with { Panel = 920 };
        Check(!canvas.Inspect(highlight, false) && canvas.Inspect(highlight, false) && canvas.Selected == 2,
            "整张画布接收事件后高亮标记出现");
        var manual = new QuestInteraction.RewardPage(66019, 42, 38, Policy.Manual, choices, start);
        Check(!manual.Inspect(changed, false) && !manual.Inspect(changed, false), "手动模式不把鼠标悬停当作选择");
        Check(!manual.Inspect(changed, true) && manual.Inspect(changed, true), "手动选中奖励后可自动完成");
        Check(!QuestInteraction.RewardPage.RetrySubmit(4499, true, true, 0) &&
            !QuestInteraction.RewardPage.RetrySubmit(7000, true, false, 0) &&
            !QuestInteraction.RewardPage.RetrySubmit(7000, false, true, 0) &&
            QuestInteraction.RewardPage.RetrySubmit(4500, true, true, 0),
            "只有原任务的同一奖励页仍可操作才恢复");
    }

    private static void Rewards(GameData game)
    {
        RewardFlow(game);
        var items = game.Excel.GetSheet<Item>();
        var leather = items.GetRow(3016);
        Check(Wearable(leather, 38, 10) && !Wearable(leather, 38, 9) && !Wearable(leather, 24, 100) &&
            !Wearable(leather, 0, 100), "国服战斗精英装备按职业及等级识别");
        Check(new uint[] { 5823, 5824, 5825, 5826, 27994 }.All(i => Coin(items.GetRow(i))) &&
            !Coin(items.GetRow(26888)) && !Coin(leather), "出售用货币不包括装备箱");
        Option gear = new(leather.RowId, 1, leather.Icon, true, false);
        var silver = items.GetRow(5825);
        Option money = new(silver.RowId, 2, silver.Icon, false, true);
        var other = gear with { Wearable = false };
        Check(Pick([other, money, gear]) == 2 && Pick([other, money]) == 1 &&
            Pick([other, other]) == 0 && Pick([gear, gear]) == 0, "装备优先，其次货币，同类按原顺序");
        var owned = gear with { OwnedUnique = true };
        Check(Pick([other, money, gear], 4) == 1 && Pick([other, money, gear], 6) == 0 &&
            Pick([other, money, gear], 7) < 0 && Pick([owned, money, gear], 6) < 0,
            "奖励跳过无事件或未生效的候选，不偏移原槽，不重选唯一物品");
        Check(Pick([owned, money]) == 1 && Pick([owned]) == -1 &&
            Pick([]) == -1 && Pick([gear, default]) == -1 && Pick([gear, gear, gear, gear, gear, gear]) == -1,
            "排除已持有唯一物品、空槽和越界候选");
        Check(Matches(gear, 1000000 + gear.Item, gear.Icon, 1) && Matches(money, money.Item, money.Icon, 2) &&
            !Matches(money, gear.Item, money.Icon, 2) && !Matches(money, money.Item, gear.Icon, 2) &&
            !Matches(money, money.Item, money.Icon, 1), "可选奖励校对物品、图标和数量");
        var found = 0;
        foreach (var row in game.Excel.GetSheet<Quest>())
        {
            if (row.RowId < 65536 || row.Name.IsEmpty || row.OptionalItemReward[0].RowId == 0) continue;
            var count = 0;
            for (int i = 0; i < row.OptionalItemReward.Count; i++)
            {
                var id = row.OptionalItemReward[i].RowId;
                if (id == 0) continue;
                Check(i == count && i < 5 && (row.OptionalItemCountReward[i] > 0 || Coin(items.GetRow(id))) &&
                    items.GetRowOrDefault(id) is { Icon: > 0 }, "国服可选奖励候选槽与图标");
                count++;
            }
            found++;
        }
        Check(found > 1000, "核对国服实际可选奖励任务");
    }
}
