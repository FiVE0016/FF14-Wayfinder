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
        Check(TaskWindows.Action("AreaMap",false,false)==WindowExit.Panel,"已有地图窗口");
        Check(TaskWindows.Action("Trade",false,false)==WindowExit.DeclineTrade,"交易只取消");
        Check(TaskWindows.Action("SelectYesno",false,false)==WindowExit.No,"旧确认点否");
        Check(TaskWindows.Action("Request",false,false)==WindowExit.CancelRequest,"旧请求取消");
        Check(TaskWindows.Action("SelectIconString",false,false)==WindowExit.Back,"退出选单");
        Check(TaskWindows.Action("Talk",false,false)==WindowExit.EndTalk,"结束无关对白");
        Check(TaskWindows.Action("ContentsFinderConfirm",false,false)==WindowExit.Keep,"副本就绪不代选");
        Check(TaskWindows.Action("Unknown",false,false)==WindowExit.Keep,"未知窗口不乱点");
    }
}
