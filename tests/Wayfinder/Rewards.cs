using Lumina;
using Lumina.Excel.Sheets;
using static Wayfinder.QuestRewards;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void Rewards(GameData game)
    {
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
        var pending = new Selection(70712, 101, 38, 1000, 4);
        Check(pending.Matches(70712, 101, 38) && !pending.Matches(70713, 101, 38) &&
            !pending.Matches(70712, 102, 38) && !pending.Matches(70712, 101, 39) &&
            !pending.Another(6999, true, false) && !pending.Another(7000, true, true) &&
            !pending.Another(8000, false, false) && pending.Another(7000, true, false) &&
            !new Selection(70712, 101, 38, 1000, 0).Another(7000, true, false),
            "奖励需同任务窗口职业，等待游戏启用按钮，不覆盖既有选择");
        Check(Pick([other, money, gear], pending.Tried) == 1 && Pick([other, money, gear], 6) == 0 &&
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
