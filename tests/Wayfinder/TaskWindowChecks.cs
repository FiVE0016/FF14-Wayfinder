using Lumina;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void TaskWindowChecks(string gamePath)
    {
        using var game=new GameData(gamePath,new LuminaOptions{DefaultExcelLanguage=Lumina.Data.Language.ChineseSimplified});
        var quests=game.Excel.GetSheet<Quest>();
        uint[] weapons=[66241,66655,66663,67115,66676,66677,65742,66097,67747,67870,67940,69380,69381,
            69505,69507,69573,69577,69632,69637,70188,70343,70855,71042];
        uint[] ordinary=[65901,66021,66980,67206,68148,68149,68478,68614,68687,69312,69370,69371,69372,
            69419,69477,69564,69631,70178,70847,71047];
        foreach(var id in weapons) Check(WeaponQuests.Includes(quests.GetRow(id)),$"排除武器任务 {id}");
        foreach(var id in ordinary) Check(!WeaponQuests.Includes(quests.GetRow(id)),$"保留剧情或解锁任务 {id}");
        var npcs=game.Excel.GetSheet<ENpcResident>();
        var objects=game.Excel.GetSheet<EObjName>();
        CatalogQuest Offer(uint id)=>QuestCatalog.Describe(quests.GetRow(id),npcs,objects)!.Item with
            {CanOffer=true,Territory=135};
        CatalogQuest[] list=[Offer(66655),Offer(66021)];
        var eligible=QuestCatalog.WithoutWeapons(list);
        var sweep=new MapSweep(1,135);
        QuestEntry[] journal=[new(66655,"古武",1),new(66021,"朦胧的坑道",1)];
        Check(sweep.Accepted(eligible,journal) is [{Id:66021}],"地图自动执行保留普通已接任务");
        Check(sweep.Next(eligible,[],default,135)?.Id==66021,"地图自动接取跳过古武");
        Check(sweep.Accepted(list,journal).Length==2 && sweep.Deferred==0,"筛选不删任务、不入重试，关闭后可恢复");
        Check(QuestCatalog.WithoutWeapons([list[0]]).Length==0,"仅有古武时本轮可以结束");
        foreach(var name in new[]{"SelectYesno","JournalResult","JournalAccept","Request","Talk","SelectString"})
        {
            Check(TaskWindows.Action(name,true,false)==WindowExit.Keep,name+" 当前任务");
            Check(TaskWindows.Action(name,false,true)==WindowExit.Keep,name+" 交通处理中");
            Check(TaskWindows.Action(name,false,false)!=WindowExit.Keep,name+" 旧窗口");
        }
        Check(TaskWindows.Action("Teleport",false,false)==WindowExit.Panel,"已有传送窗口");
        foreach (var name in new[] { "Inventory", "InventoryLarge", "InventoryExpansion" })
        {
            Check(TaskWindows.Action(name,false,false)==WindowExit.Inventory, name+" 使用库存控制器");
            Check(TaskWindows.Action(name,true,false)==WindowExit.Keep &&
                TaskWindows.Action(name,false,true)==WindowExit.Keep, name+" 交互和交通中保留");
        }
        Check(TaskWindows.Action("AreaMap",false,false)==WindowExit.Panel,"已有地图窗口");
        Check(TaskWindows.Action("Trade",false,false)==WindowExit.DeclineTrade,"交易只取消");
        Check(TaskWindows.Action("SelectYesno",false,false)==WindowExit.No,"旧确认点否");
        Check(TaskWindows.Action("Request",false,false)==WindowExit.CancelRequest,"旧请求取消");
        Check(TaskWindows.Action("SelectIconString",false,false)==WindowExit.Back,"退出选单");
        Check(TaskWindows.Action("Talk",false,false)==WindowExit.EndTalk,"结束无关对白");
        Check(TaskWindows.Action("ContentsFinderConfirm",false,false)==WindowExit.Keep,"副本就绪不代选");
        Check(TaskWindows.Action("Unknown",false,false)==WindowExit.Keep,"未知窗口不乱点");
        Check(TaskWindows.ReceivesInput(true,false,0,false,true) &&
            !TaskWindows.ReceivesInput(true,false,1,true,true) &&
            !TaskWindows.ReceivesInput(true,false,1,false,true) &&
            !TaskWindows.ReceivesInput(true,false,0,true,true) &&
            !TaskWindows.ReceivesInput(true,false,0,false,false) &&
            !TaskWindows.ReceivesInput(false,false,0,false,true) &&
            !TaskWindows.ReceivesInput(true,true,0,false,true),
            "输入过滤放行不抵消原生单层阻塞，忽略输入、拖动、暂停派发也不能关窗");
        var exits = new WindowExitWatch();
        var talk = new ExitPage(100, 0, 10, 2, "Talk", 19, 97);
        var menu = talk with { Window = "SelectString", Unit = 20, Content = 11 };
        Check(!exits.Stable(talk, 1000) && !exits.Stable(talk, 1250) &&
            exits.Stable(talk, 1400) && exits.Claim(talk, 1400), "只处理已稳定的对白");
        Check(!exits.Claim(menu, 1890) && exits.Claim(menu, 2210) &&
            !exits.Claim(talk, 3100) && !exits.Claim(menu, 4000),
            "对白和菜单交替时保留旧页回执，不向同页重复发送");
        Check(exits.Claim(talk with { Content = 111 }, 5000) &&
            exits.Claim(menu with { First = 112 }, 6000), "新页与新事件可继续");
        exits.Observe(false, 7000);
        exits.Observe(true, 7200);
        Check(!exits.Claim(talk, 7900), "单帧消失不解除防重");
        exits.Observe(false, 8000);
        exits.Observe(false, 8500);
        Check(!exits.Pending && exits.Claim(talk, 9000), "确认退出后可重新进入同一对白");
        exits.Reset();
        Check(!exits.Pending, "停止时清理关窗记录");
        exits.Stable(menu, 10000);
        exits.Interrupt();
        Check(!exits.Stable(menu, 12000) && exits.Stable(menu, 12400) && exits.Claim(menu, 12400),
            "被盖住的菜单不能累计稳定时间");
        Check(!exits.Claim(menu, 16000) && exits.Waiting != null &&
            exits.Claim(menu with { Content = 2 }, 16500) && exits.Waiting == null,
            "等待退出超时会让出操作而不反复关闭，页面更新即可恢复");
    }
}
