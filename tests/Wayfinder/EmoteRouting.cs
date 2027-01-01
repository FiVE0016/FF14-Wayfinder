using System.Numerics;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void EmoteRouting(GameData game)
    {
        var quests = game.Excel.GetSheet<Quest>();
        var levels = game.Excel.GetSheet<Level>();
        var zones = game.Excel.GetSheet<TerritoryType>();
        var items = game.Excel.GetSheet<EventItem>();
        var emotes = game.Excel.GetSheet<Emote>();
        ExcelSheet<RawRow> Script(string name) => game.Excel.GetSheet<RawRow>(null, name);
        string? Npc(uint id) => game.Excel.GetSheet<ENpcResident>().GetRowOrDefault(id)?.Singular.ToString();
        string? Obj(uint id) => game.Excel.GetSheet<EObjName>().GetRowOrDefault(id)?.Singular.ToString();
        QuestReader.RequiredEmote? Read(uint id, byte seq)
        {
            var row = quests.GetRow(id);
            var sites = QuestReader.ReadSites(row, seq, levels, zones, items, Script, Npc, Obj,
                _ => null, name => game.GetFile(name)?.Data, out _);
            return QuestReader.FindEmote(row, seq, sites, levels, Script,
                key => key < 2000000 ? Npc(key) : Obj(key), emotes);
        }
        Check(Read(66547, 1) is { EmoteId: 19, Target.Emote.Aim: EmoteAim.Npc }, "对 NPC 的下跪");
        var altar = Read(66264, 4);
        Check(altar is { EmoteId: 19, Target: { BaseId: 2002258, Kind: GoalKind.Emote, Emote.Aim: EmoteAim.Scenery } },
            "场景物、当前动作监听和任务原文一致");
        Check(Read(66264, 2) == null && Read(66264, 3) == null, "同一供品台的两次交付均不能提前做动作");
        var line = Script("quest/007/GaiUsa205_00728").First(r =>
            r.ReadStringColumn(0).ToString().EndsWith("_TODO_04", StringComparison.Ordinal)).ReadStringColumn(1);
        Check(Obj(2001930) == Obj(2002258) &&
            QuestReader.ReadEmoteName(line, 2001930, EmoteAim.Scenery, Obj(2001930)) == null,
            "同名的其他场景物不能代替任务指定表号");
        var lookout = Read(66280, 1);
        Check(lookout is { EmoteId: 22, Target: { BaseId: 0, Emote: { Aim: EmoteAim.Point, LevelId: 4323294, Radius: 1 } } }
            && Math.Abs(lookout.Value.Target.Position.Y - levels.GetRow(4323366).Y) > 10, "使用真实触发高度");
        Check(Read(66374, 1) is { EmoteId: 22, Target.Emote.LevelId: 4325251 } roof &&
            Math.Abs(roof.Target.Position.X - levels.GetRow(4325245).X) > 10, "使用真实塔顶位置");
        Check(Read(67577, 3) is { EmoteId: 58, Target.Emote.LevelId: 5890556 }, "阶段与任务说明序号不同的地点动作");
        Check(Read(66829, 2) == null, "附带装备要求的指令不能推断为单纯动作");

        var site = lookout!.Value.Target;
        var action = site.Emote!;
        var entry = new QuestEntry(66280, "地点动作", 1);
        var goal = new Objective(0, 0, "印记", site.Territory, site.Position, site.Kind, site.Confidence, site.Reason, true)
            { Emote = action };
        Check(action.InRange(site.Position + new Vector3(.2f, -.58f, 0), site.Position) &&
            !action.InRange(site.Position + Vector3.UnitX * 1.1f, site.Position) &&
            !action.InRange(site.Position - Vector3.UnitY * 12, site.Position), "容许小幅地面高差，排除圈外与不同楼层");
        Check(!Expedition.CanAct(goal with { DataId = 2002258 }, site.Territory) &&
            !Expedition.CanAct(goal with { Emote = altar!.Value.Target.Emote }, site.Territory), "对象与无目标动作不可互换");
        var run = new Expedition();
        Decision Tick(long t, Vector3 where) => run.Tick(entry, 1, false, site.Territory, where, [goal], t);
        run.Start(entry, 1, site.Territory, RouteMode.Continuous, 0);
        Check(Tick(500, site.Position - Vector3.UnitY * 12).Intent == Intent.Travel, "错误楼层须继续移动");
        var arrival = Tick(1000, site.Position);
        Check(arrival.Intent == Intent.Wait && run.State == Journey.AwaitProgress &&
            Tick(1700, site.Position).Goal?.Emote == action && run.Steps == 0, "到点后保留动作，不能发普通交互或虚报推进");
        Tick(1900, site.Position + 4 * Vector3.UnitX);
        Check(run.State == Journey.Planning, "离开触发区要重新站位");
        run.Cancel("切换模式");
        run.Start(entry, 1, site.Territory, RouteMode.Lead, 2000);
        Tick(2500, site.Position);
        Check(!run.Active && run.State != Journey.AwaitProgress, "仅带路不发送动作");
    }
}
