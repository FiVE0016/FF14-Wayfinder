using Lumina;
using Lumina.Excel.Sheets;
using static Wayfinder.QuestInteraction;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void DeliveryNeeds(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var items = game.Excel.GetSheet<Item>();
        DeliveryRequirements.Recipe? Recipe(uint id, byte stage) =>
            DeliveryRequirements.Resolve(quests.GetRow(id), stage, path => game.GetFile(path)?.Data);
        DeliveryRequirements? Read(uint id, byte stage = 255, uint job = 9, byte progress = 0,
            int? amount = 0, int high = 0)
        {
            var recipe = Recipe(id, stage);
            return recipe == null ? null : DeliveryRequirements.Check(quests.GetRow(id), recipe,
                job, progress, item => items.GetRowOrDefault(item), _ => amount.HasValue ? (amount.Value, high) : null);
        }

        var pair = Read(65831);
        Check(pair is { Reliable: true, JobKnown: true, JobAllowed: true, JobCategory: 10, Recipient: 1001005,
            Items: [{ ItemId: 1605, Required: 1, HqOnly: false, CanBuy: true },
                    { ItemId: 1753, Missing: 1, HqOnly: false, CanBuy: true }] },
            "双物品交付按任务阶段、交付人及独立条件取数");
        Check(Read(65831, 1) == null && Read(65831, progress: 0x10) == null &&
            Read(65831, progress: 1) != null, "同一人较早对白及已交回执不能再次采购");
        Check(Read(65831, job: 10) is { JobKnown: true, JobAllowed: false } &&
            Read(65831, job: 0) is { JobKnown: false, JobAllowed: false } &&
            Read(65831, amount: null) is { Reliable: false, Items.Length: 0 },
            "错职业、未知职业和库存尚未载入可区分");
        Check(Read(65829, amount: 1) is { Items: [{ ItemId: 2341, Required: 3, Missing: 2 }] } &&
            Read(65830, amount: 7) is { Items: [{ ItemId: 5091, Required: 12, Missing: 5 }] },
            "多格相同物品和单格大数量按总数计算");
        Check(Read(65833) is { Items: [{ HqOnly: true }] } &&
            Read(65832) is { Reliable: false, Items.Length: 0 }, "仅高品质与附加镶嵌条件分离");
        Check(Read(65830, amount: 4, high: 4) is { Items: [{ SameQuality: true, PurchaseHq: null, Missing: 8 }] } &&
            Read(65830, amount: 4, high: 6) is { Items: [{ PurchaseHq: true, Missing: 6 }] } &&
            Read(65830, amount: 7, high: 4) is { Items: [{ PurchaseHq: false, Missing: 5 }] } &&
            Read(65829, amount: 1, high: 1) is { Items: [{ SameQuality: false, PurchaseHq: null, Missing: 1 }] },
            "同品质任务按数量较多的品质补缺，相等时任一品质均可，混合交付按总数计算");
        Check(Read(65834, 3) is { Recipient: 1000971, Items: [{ ItemId: 2551, HqOnly: true }] } &&
            Read(65834, 4) == null && Read(65834) == null, "非最终阶段的明确交付只在对应阶段生效");
        Check(Read(65837, 2) is { Recipient: 1001005, Items.Length: 3 } &&
            Read(65837) is { Recipient: 1001539, Items.Length: 3 }, "同一任务多阶段分别核对收件人");
        Check(Read(66016) == null && Read(66546, 1) == null &&
            DeliveryRequirements.Resolve(quests.GetRow(65831), 255, _ => [1, 2, 3]) == null,
            "任务物品、普通击杀和损坏的脚本不能推断采购");
        Check(DeliveryRequirements.Available(2, 3, new(1, 5, false, false)) == 3 &&
            DeliveryRequirements.Available(2, 3, new(1, 5, false, true)) == 5 &&
            DeliveryRequirements.Available(7, 3, new(1, 5, true, false)) == 3,
            "按脚本区分同品质成组、混合计数及仅高品质");

        Need a = new(1605, 1, 0), b = new(1753, 1, 0);
        Check(DeliveryList(pair!, 1001005, [b, a]) && !DeliveryList(pair!, 1001005, [a]) &&
            !DeliveryList(pair!, 1001005, [a, b with { Hq = true }]) &&
            !DeliveryList(pair!, 1001005, [a, b with { Special = true }]) &&
            !DeliveryList(pair!, 1001005, [a, b with { Quantity = 2 }]) &&
            !DeliveryList(pair!, 1000997, [a, b]),
            "实时清单允许换序，不能错人、少项或改变品质、数量及附加条件");
        Need tool = new(2341, 1, 0);
        Check(DeliveryList(Read(65829)!, 1000997, [tool, tool, tool]) &&
            !DeliveryList(Read(65829)!, 1000997, [tool, tool]), "三格同物品逐格核对总数");
        RequestSlot empty = new(1605, 1, 0, false);
        Check(EmptyRequestRetry(true, false, false, 9000, [empty]) &&
            !EmptyRequestRetry(true, false, false, 8999, [empty]) &&
            !EmptyRequestRetry(false, false, false, 9000, [empty]) &&
            !EmptyRequestRetry(true, true, false, 9000, [empty]) &&
            !EmptyRequestRetry(true, false, true, 9000, [empty]) &&
            !EmptyRequestRetry(true, false, false, 9000, [empty, empty with { Placed = 1605 }]),
            "只有本次发起、清单已核对、无已放物品且未提交的空交付窗口可退回");
        var menu = new OfferMenu("SelectIconString", ["交谈", "\uE0BE 任务甲", "取消"], 0, 1, "");
        Check(DeliveryRow(menu, "任务甲") == 1 && DeliveryRow(menu with { Disabled = 2 }, "任务甲") < 0 &&
            DeliveryRow(menu with { Labels = ["任务甲", "任务甲"], Disabled = 1 }, "任务甲") < 0,
            "交付按显示序号选择，拒绝同名或禁用行");
        Check(QuestDialogue.AwaitNext(false, false, 4000, afterDeliveryTitle: true) &&
            !QuestDialogue.AwaitNext(false, false, 6001, afterDeliveryTitle: true) &&
            QuestDialogue.AwaitNext(false, true, 7200, afterDeliveryTitle: true) &&
            !QuestDialogue.AwaitNext(false, false, 3000), "交付菜单单独等待回执，普通菜单保持原时限");
    }
}
