using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void ServiceWindowChecks()
    {
        var state = new QuestInteraction.OfferWindows();
        state.Before.Add(43);
        Check(!state.Observe(43, AgentId.DeepDungeonSaveData, "DeepDungeonSaveData", 721717, 100) &&
            !state.Observe(44, AgentId.DeepDungeonStatus, "DeepDungeonStatus", 721717, 100) &&
            !state.Observe(45, AgentId.DeepDungeonMap, "DeepDungeonMap", 721717, 100) &&
            !state.Observe(46, AgentId.DeepDungeonResult, "DeepDungeonResult", 721717, 100) &&
            !state.Observe(47, AgentId.JournalAccept, "JournalAccept", 721717, 100) &&
            !state.Observe(48, AgentId.DeepDungeonMenu, "SelectString", 721717, 100) &&
            !state.Observe(49, AgentId.DeepDungeonMenu, "DeepDungeonMenu", 67923, 100) &&
            !state.Detected, "接取前窗口、迷宫状态、地图、结果和接取窗口均不属于新服务页面");
        Check(state.Observe(44, AgentId.DeepDungeonSaveData, "DeepDungeonSaveData", 721717, 100) &&
            state.Detected && !state.Request(450) && state.Request(550) && !state.Request(1100) &&
            !state.Closed && state.Requested, "等待深层迷宫入口稳定后只请求退出一次，提交不能当已退出");
        Check(state.ReadBack(650, false) && state.ReadBack(700, true) && state.ReadBack(820, false) &&
            !state.ReadBack(1100, false) && state.Closed, "单帧消失不算成功，复核确认窗口退出");
        var other = new QuestInteraction.OfferWindows();
        Check(other.Observe(56, AgentId.MJIEntrance, "MJIEntrance", 721718, 100) &&
            other.Request(500) && !other.ReadBack(3100, true) && !other.Closed &&
            !other.Request(3101), "服务窗口持续占用时有限等待，不强关、不重复回调");
    }
}
