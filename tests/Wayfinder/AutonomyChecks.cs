using System.Numerics;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void AutonomyChecks()
    {
        Vector3 player = new(120,2,80);
        var area = new Objective(0,0,"",7,player,GoalKind.Unknown,75,"",Marked:true,SearchRadius:40) { Marker=31 };
        var elsewhere = area with { Position = new(200,2,80), Marker = 32 };
        var link = new SearchTarget(1000091, 2, GoalKind.Talk, player + new Vector3(15,0,2), false);
        var marker = area with { Search = [link] };
        var actor = new QuestReader.Sight(link.Actor,30,link.Placement!.Value,GoalKind.Talk);
        var other = actor with { Instance = 32, Position = actor.Position + Vector3.UnitY };
        var bound = QuestReader.BindSight(marker,link,[actor]);
        Check(bound is { Discovered:true, ObjectId:30, Marker:31, Kind:GoalKind.Talk } && Expedition.CanAct(bound,7),
            "已标记搜索圈和当前监听、实际对象共同确认普通对话");
        Check(QuestReader.BindSight(marker,link,[actor, other]) == null &&
            QuestReader.BindSight(marker,link,[actor with { Kind = GoalKind.Interact }]) == null &&
            QuestReader.BindSight(marker,link,[actor with { Actor=link.Actor+1 }]) == null,
            "多实例、错误种类或错误表号不能直接交互");
        Check(QuestReader.BindSight(marker with { Marked=false },link,[actor]) == null &&
            QuestReader.BindSight(marker with { EventItemId=2200001 },link,[actor]) == null &&
            QuestReader.BindSight(marker,link,[actor with { Position=elsewhere.Position }]) == null &&
            QuestReader.BindSight(marker,link,[actor with { Position=actor.Position + new Vector3(0,12,0) }]) == null,
            "失去标记、带道具、区域外和跨层均不按普通对话处理");

        var search = new QuestSearch();
        Objective? Next(long now) => search.Next([marker,elsewhere],player,now,p=>p,_=>0);
        var first = Next(1)!;
        Check(first.Probe && first.Position == link.Placement && !Expedition.CanAct(first,7) &&
            !Expedition.AtSearchArea(first,7,player) && !Expedition.Same(first,marker),
            "只有布置时先搜索，不能点对象或借用原区域的抵达范围");
        Check(!search.Dwell(50) && !search.Dwell(1050) && search.Dwell(2050), "现场刷新后再换点");
        Check(!search.Dwell(6200), "手动操作或战斗暂停不计入连续驻留");
        search.Retire();
        Check(Next(2100) == marker && Next(2300) == marker, "搜索位置锁定，不循环换点");
        search.Retire();
        Check(Next(2450) == elsewhere, "先换区域再扩大原区域搜索");
        search.Retire();
        var edge = Next(3000)!;
        Check(edge.Probe && edge.Marker == elsewhere.Marker && edge.Position != elsewhere.Position &&
            QuestReader.InCircle(elsewhere.Position,elsewhere.SearchRadius,edge.Position), "优先在尝试较少的区域选取未查的观察点");
        Check(!QuestSearch.Applies(search.Focus!.Value,[marker]), "标记消失不再用旧位置");
        search.Missed(bound!,3000);
        Check(!search.Available(bound!,3300) && search.Available(bound!,7600),
            "未反馈只暂时降权，不判目标错误");
        var blocked = new QuestSearch();
        blocked.Blocked(bound!,5000);
        Check(!blocked.Available(bound!,6000) && blocked.Available(bound!,52000) &&
            blocked.Next([marker,elsewhere],player,6000,p=>p,_=>0)?.Position != first.Position,
            "现场目标路线耗尽时不能立刻重走同一布置");
        var noFloor = new QuestSearch();
        noFloor.Next([area],player,0,_=>null,_=>0);
        noFloor.Retire();
        Check(noFloor.Next([area],player,1,_=>null,_=>0) == null &&
            noFloor.Next([area],player,2,_=>player,_=>0) == null, "无有效地面不虚构落脚点，耗尽后暂缓复查");

        var one = bound! with { InstructionOrder=1 };
        var two = bound! with { InstructionOrder=2,Marker=72 };
        Check(QuestSearch.InOrder([two,one]) is [{ InstructionOrder:1 }] &&
            QuestSearch.InOrder([two]) is [{ InstructionOrder:2 }] &&
            !Expedition.Same(one,two), "先去掉已完成项目，同一对象不同子步骤分开处理");
        var quest = new QuestEntry(67899,"",1);
        var planner = new Expedition();
        planner.Start(quest,78,7,RouteMode.Continuous,1);
        planner.Tick(quest,78,false,7,first.Position,[first],1000);
        Check(planner.State == Journey.AwaitProgress && planner.Steps == 0 &&
            planner.Tick(quest,78,false,7,first.Position,[bound!],1400).Intent == Intent.Wait &&
            planner.State == Journey.Planning, "到点不算成功，真实对象出现后解除搜索锁");
        planner.Tick(quest,79,false,7,first.Position,[bound!],2000);
        Check(planner.Steps == 0, "一次瞬时变化不确认进度");
        planner.Tick(quest,79,false,7,first.Position,[bound!],2450);
        Check(planner.Steps == 1, "进度稳定后才推进");
        planner.Tick(quest,79,false,7,first.Position,[bound!],4000);
        planner.Tick(quest,79,false,7,first.Position,[bound!],4900);
        planner.MarkRequested(4950);
        planner.ObserveResponse();
        Check(planner.Tried(bound!) && !planner.Tried(two) && planner.Steps == 1,
            "有过交互反馈的实例不能打断下一处搜索，单次交互也不算推进");
        var memory = new TacticMemory();
        var dir = Directory.CreateTempSubdirectory("wayfinder-tactics-");
        try
        {
            memory.Load(dir.FullName);
            foreach (var r in new[] { AttemptResult.NoReply, AttemptResult.Unavailable, AttemptResult.Sent, AttemptResult.Proposed })
                memory.Observe("查找","旁路",r,10);
            Check(memory.Score("查找","旁路") == 0, "无回执不奖励或否定");
            memory.Observe("查找","旁路",AttemptResult.Confirmed,15);
            memory.Observe("查找","直接",AttemptResult.Rejected,16);
            var loaded = new TacticMemory();
            Check(memory.Flush(18000),"保存匿名策略偏好");
            loaded.Load(dir.FullName);
            Check(loaded.Score("查找","旁路") == 1 && loaded.Score("查找","直接") == -1 &&
                loaded.Score("战斗","旁路") == 0, "跨次加载，仅相同场景复用");
        }
        finally
        {
            File.Delete(Path.Combine(dir.FullName,"tactics-v1.json"));
            File.Delete(Path.Combine(dir.FullName,"tactics-v1.json.tmp"));
            dir.Delete();
        }
    }

    private static void AutonomyDataChecks(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var zones = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null,name);
        string? Npc(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        string? Obj(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        QuestReader.Site[] Read(uint id) => QuestReader.ReadSites(quests.GetRow(id),1,levels,zones,items,Script,Npc,Obj,
            path => QuestReader.ValidQuestLayout(game.GetFile(path)?.Data) ?
                game.GetFile<Lumina.Data.Files.LgbFile>(path) : null, path => game.GetFile(path)?.Data,out _);
        var dual = Read(66275);
        var scene = Read(66278);
        foreach (var s in dual.Concat(scene)) Console.WriteLine($"地点 {s.LevelId} {s.Kind} 中心 {s.Position} 半径 {s.SearchRadius} 关联 " +
            string.Join(',', (s.Search ?? []).Select(t => $"{t.Actor}/条目{t.Slot}/布置{t.Placement}/生成{t.Spawn}")));
        Check(dual.Length == 2 && dual[0].Search is [{ Kind:GoalKind.Talk, Slot:0 }] &&
            dual[1].Search is [{ Kind:GoalKind.Talk, Slot:1 }] &&
            dual[0].Search![0].Actor != dual[1].Search![0].Actor,"不同条目的两个搜索圈按监听分别绑定");
        var hints = new QuestReader.Hints();
        hints.Done.Add(dual[0].LevelId);
        hints.Active.Add(dual[1].LevelId);
        Check(QuestReader.Select(dual,hints) is [{ Search: [{ Slot:1 }], Confidence:75 }],
            "已完成条目不再参与现场探索");
        Check(scene.Length == 2 && scene.All(s => s.Kind == GoalKind.Fight && s.Search is { Length:1 } &&
            s.Search.All(t => t.Kind == GoalKind.Interact && t.Slot == 0)) &&
            scene.SelectMany(s=>s.Search!).Select(t=>t.Actor).Distinct().Count()==2,
            "保留战斗目标，按已核实的敌人生成点分别关联两个触发物件");
        var stage = scene[0];
        var target = stage.Search![0];
        var area = new Objective(0,0,"",stage.Territory,stage.Position,stage.Kind,75,"",Marked:true,
            SearchRadius:stage.SearchRadius) { Marker=stage.LevelId,Search=stage.Search };
        var watch = new QuestSearch().Next([area],stage.Position,1,p=>p,_=>0);
        var survey = QuestReader.BindSight(area,target,[new(target.Actor,77,target.Placement!.Value,GoalKind.Interact)]);
        Check(watch is { Kind:GoalKind.Unknown, Probe:true } && survey is
            { Kind:GoalKind.Interact, EncounterEnemy:>0, Discovered:true } && survey.EncounterEnemy == target.Enemy,
            "现场对象出现前只移动，出现后才调查，保留该点关联的敌人");

        var buried = scene.Single(s => s.LevelId == 4309707);
        var circle = area with { Marker = buried.LevelId, Position = buried.Position, Search = buried.Search,
            SearchRadius = buried.SearchRadius, Territory = buried.Territory };
        Vector3 above = new(-113.60591f, 4.4390354f, -36.732788f);
        Vector3? Ground(Vector3 p, float height) => Math.Abs(p.Y - 3.4f) <= height ? p with { Y = 3.4f } : null;
        var probe = new QuestSearch();
        Objective? Next() => probe.Next([circle],above,2,_=>null,_=>0);
        Check(Next() is { Probe:true } placement && placement.Position == buried.Search![0].Placement,
            "现场搜索优先实际布置，不改写对象高度");
        probe.Retire();
        var center = Next()!;
        Check(!probe.RefineCenter(center,above,(_,_)=>null) &&
            !probe.RefineCenter(center,above,(p,_)=>p) &&
            !probe.RefineCenter(center,above + Vector3.UnitX * 12,Ground) &&
            !probe.RefineCenter(center with { Search = [target] },above,Ground),
            "无地面、标记层可站、尚未接近或布置高度冲突时不借用上层");
        Check(!probe.RefineCenter(center with { DataId = 1 },above,Ground) &&
            !probe.RefineCenter(center with { Kind = GoalKind.Visit },above,Ground) &&
            !probe.RefineCenter(center with { Probe = true },above,Ground) &&
            !probe.RefineCenter(center with { EventItemId = 200001 },above,Ground),
            "精确对象、触发点、普通观察点和道具目标不改高度");
        Check(probe.RefineCenter(center,above,Ground) &&
            Next() is { Probe:true, Kind:GoalKind.Unknown } projected &&
            projected.Position.Y == 3.4f && projected.Marker == center.Marker &&
            !Expedition.CanAct(projected,center.Territory) && WayRoute.NearLanding(above, projected.Position),
            "按现场同层干地修正深埋搜索圈的观察点，只用于降落和复核");
        probe.Retire();
        Check(Next() == null, "查过投影点不重新飞向地底中心");
    }
}
