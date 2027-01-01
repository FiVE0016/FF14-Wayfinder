using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Wayfinder;

internal sealed unsafe partial class QuestReader
{
    // Match the TODO slot, never the ordinal of a marker or a script alias.
    // Keep the original Level for completion checks. A placement is only a place to look.
    internal static Site[] WithStageLinks(Quest row, byte sequence, Site[] sites,
        ExcelSheet<Level> levels, ExcelSheet<TerritoryType> zones, Func<string, LgbFile?> layout,
        Func<string, ExcelSheet<RawRow>> script, Func<uint,string?> npc, Func<uint,string?> scenery)
    {
        if (sequence is 0 or 255 || !sites.Any(Searchable)) return sites;
        static bool Searchable(Site s) => s is { Kind: GoalKind.Unknown or GoalKind.Fight,
            BaseId: 0, SearchRadius: > 0 and <= 240, RoamingHunt: false,
            LevelId: > 0, EventItemId: 0, RewardItemId: 0, Emote: null, Drop: null };
        Dictionary<uint, int> slots = [];
        for (var i = 0; i < row.TodoParams.Count; ++i)
        {
            var todo = row.TodoParams[i];
            if (todo.ToDoCompleteSeq != sequence) continue;
            foreach (var link in todo.ToDoLocation)
                if (link.RowId != 0 && !slots.TryAdd(link.RowId, i) && slots[link.RowId] != i)
                    slots[link.RowId] = -1;
        }
        Dictionary<uint, int> plain = [];
        HashSet<uint> conflict = [];
        foreach (var l in row.QuestListenerParams)
        {
            if (l.ActorSpawnSeq != sequence || l.Listener is < 1000000 or >= 3000000 || l.ActorDespawnSeq == 255) continue;
            if (l.QuestUInt8A != 1 || l.ConditionType != 0 || l.ConditionValue != 0 || l.Behavior != 0 ||
                l.ItemBool || l.AcceptBool || l.QualifiedBool || l.BehaviorBool ||
                !plain.TryAdd(l.Listener, l.ActorDespawnSeq)) conflict.Add(l.Listener);
        }
        foreach (var key in conflict) plain.Remove(key);
        if (plain.Count is 0 or > 32) return sites;
        var result = (Site[])sites.Clone();
        Dictionary<ushort, Dictionary<uint,Vector3>> layers = [];
        Dictionary<int,string?> texts = [];
        for (var i = 0; i < sites.Length; ++i)
        {
            var site = sites[i];
            if (!Searchable(site) || !slots.TryGetValue(site.LevelId, out var slot) || slot < 0 ||
                !plain.ContainsValue(slot) || IsDutyArea(zones, site.Territory)) continue;
            if (!layers.TryGetValue(site.Territory, out var points))
                layers[site.Territory] = points = SearchPlacements(row, site.Territory, zones, layout, plain);
            if (!texts.TryGetValue(slot, out var text))
                texts[slot] = text = ReadInstruction(row, slot, script, id =>
                    plain.TryGetValue(id, out var bound) && bound == slot ? id < 2000000 ? npc(id) : scenery(id) : null);
            List<SearchTarget> links = [];
            foreach (var (id, binding) in plain)
            {
                if (binding != slot) continue;
                var kind = id < 2000000 ? GoalKind.Talk : GoalKind.Interact;
                var named = MentionsAction(text, kind == GoalKind.Talk ? npc(id) : scenery(id), kind);
                Vector3? placement = points.TryGetValue(id, out var point) ? point : null;
                if (placement.HasValue && !InCircle(site.Position, site.SearchRadius, point)) continue;
                if (site.Kind == GoalKind.Fight && kind == GoalKind.Talk)
                {
                    // A named, ordinary talk listener in this very TODO may be the
                    // *end* of a triggered battle. It cannot substitute for entering it.
                    if (named && row.TodoParams[slot].ToDoQty <= 1 &&
                        plain.Count(p => p.Value == slot) == 1 &&
                        sites.Count(s => slots.GetValueOrDefault(s.LevelId, -1) == slot) == 1 &&
                        BattleForTalk(row, sequence, site, levels) is { } area &&
                        (placement == null || area.Near(point, 6)))
                        links.Add(new(id, slot, kind, placement, true, AfterBattle: area));
                    continue;
                }
                uint enemy = 0;
                Vector3 spawn = default;
                if (site.Kind == GoalKind.Fight &&
                    !PairedSpawn(row, sequence, sites, site, id, levels, out enemy, out spawn)) continue;
                links.Add(new(id, slot, kind, placement, named, enemy, spawn));
            }
            if (links.Count == 0) continue;
            // A matching explicit noun can resolve a single-actor ambiguity. Never
            // narrow a collection or multi-part requirement to its first noun.
            if (row.TodoParams[slot].ToDoQty <= 1 && links.Count(l => l.Named) == 1)
                links.RemoveAll(l => !l.Named);
            result[i] = site with { Search = links.ToArray() };
        }
        return result;
    }

    // A battle listener may describe what spawns AFTER inspecting a location.
    // A matching script suffix alone is insufficient. Verify its real enemy
    // spawn, active listener, area and the precise spawn selected by field combat.
    private static bool PairedSpawn(Quest row, byte sequence, Site[] sites, Site site, uint actor,
        ExcelSheet<Level> levels, out uint enemy, out Vector3 point)
    {
        enemy = 0;
        point = default;
        if (actor < 2000000) return false;
        string? enemyKey = null;
        foreach (var value in row.QuestParams)
        {
            if (value.ScriptArg != actor) continue;
            var key = value.ScriptInstruction.ToString();
            if (!key.StartsWith("EOBJECT", StringComparison.Ordinal) || key.Length <= 7 ||
                key.AsSpan(7).IndexOfAnyExceptInRange('0','9') >= 0) continue;
            if (enemyKey != null) return false;
            enemyKey = "ENEMY" + key[7..];
        }
        if (enemyKey == null) return false;
        uint spawn = 0;
        foreach (var value in row.QuestParams)
        {
            if (value.ScriptArg == 0 || value.ScriptInstruction.ToString() != enemyKey) continue;
            if (spawn != 0) return false;
            spawn = value.ScriptArg;
        }
        if (spawn == 0 || levels.GetRowOrDefault(spawn) is not { Type: 9 } level ||
            level.Territory.RowId != site.Territory || level.Object.RowId is 0 or >= 1000000) return false;
        point = new(level.X,level.Y,level.Z);
        if (!InCircle(site.Position, site.SearchRadius, point)) return false;
        // Unresolved mixed objectives retain raw circle centers instead of
        // spawn coordinates. Overlapping circles require a unique nearest one.
        var distance = Vector3.Distance(site.Position, point);
        foreach (var other in sites)
            if (other.LevelId != site.LevelId && other.Territory == site.Territory &&
                InCircle(other.Position, other.SearchRadius, point) &&
                Vector3.Distance(other.Position, point) <= distance + 1) return false;
        foreach (var listener in row.QuestListenerParams)
            if (listener.ActorSpawnSeq == sequence && listener.QuestUInt8A == 5 && listener.ConditionType == 3 &&
                listener.ConditionValue == spawn && listener.Listener == level.Object.RowId)
            {
                enemy = listener.Listener;
                return true;
            }
        return false;
    }

    private static Dictionary<uint, Vector3> SearchPlacements(Quest row, ushort territory,
        ExcelSheet<TerritoryType> zones, Func<string, LgbFile?> load, Dictionary<uint,int> targets)
    {
        Dictionary<uint, Vector3> result = [];
        HashSet<uint> multiple = [];
        try
        {
            var bg = zones.GetRow(territory).Bg.ToString();
            var name = row.Id.ToString();
            if (bg.LastIndexOf('/') < 0 || name.LastIndexOf('_') < 1) return result;
            var prefix = "QST_" + name[..name.LastIndexOf('_')];
            var path = "bg/" + bg[..(bg.LastIndexOf('/') + 1)];
            foreach (var file in new[] { "planevent.lgb", "planner.lgb" })
            {
                if (load(path + file) is not { } layout) continue;
                foreach (var layer in layout.Layers)
                {
                    if (!SearchLayer(layer.Name, prefix)) continue;
                    foreach (var obj in layer.InstanceObjects)
                    {
                        var id = obj.Object switch
                        {
                            LayerCommon.ENPCInstanceObject actor => actor.ParentData.ParentData.BaseId,
                            LayerCommon.EventInstanceObject item => item.ParentData.BaseId,
                            _ => 0u
                        };
                        if (!targets.ContainsKey(id)) continue;
                        var p = obj.Transform.Translation;
                        Vector3 pos = new(p.X, p.Y, p.Z);
                        if (!Valid(pos) || pos == default || !result.TryAdd(id, pos)) multiple.Add(id);
                    }
                }
            }
        }
        catch (Exception) { return []; } // The live object table works without a layout.
        foreach (var id in multiple) result.Remove(id);
        return result;
    }

    internal static bool InCircle(Vector3 center, float radius, Vector3 point)
    {
        var offset = point - center;
        return radius is > 0 and <= 240 && center != default && point != default && Valid(center) && Valid(point) &&
            MathF.Abs(offset.Y) <= Math.Clamp(radius, 8, 48) &&
            offset.X * offset.X + offset.Z * offset.Z <= radius * radius;
    }

    internal readonly record struct Sight(uint Actor, ulong Instance, Vector3 Position, GoalKind Kind);

    // QuestSearch is scoped to the character, quest, sequence, progress and
    // territory, and is replaced on stop. Only retain an arrival observation.
    internal sealed class BattleVisit
    {
        private QuestSearch? owner;
        private uint trigger;
        private long arrived;

        internal bool Ready(QuestSearch search, BattleArea area, Vector3 player, long now,
            bool grounded, bool fighting)
        {
            if (owner != search || trigger != area.Trigger || !area.Near(player, 20)) owner = null;
            if (!grounded || !area.Near(player, 20)) return false;
            if (owner == null)
            {
                if (!area.Near(player, 0) && !fighting) return false;
                owner = search;
                trigger = area.Trigger;
                arrived = now;
            }
            // Leave time for the first spawn after crossing the trigger. The
            // player may already have moved a few metres while fighting.
            return !fighting && now - arrived >= 1000;
        }
    }

    internal static Objective? BindSight(Objective circle, SearchTarget target, IEnumerable<Sight> visible,
        bool battleClear = false)
    {
        if (!(QuestSearch.Circle(circle) || QuestSearch.Encounter(circle)) ||
            circle.Search == null || !circle.Search.Contains(target) ||
            target.Kind != (target.Actor < 2000000 ? GoalKind.Talk : GoalKind.Interact) ||
            target.Actor is < 1000000 or >= 3000000 ||
            target.AfterBattle != null && (!battleClear || !QuestSearch.Encounter(circle) ||
                !target.Named || target.Kind != GoalKind.Talk || target.AfterBattle.Center != circle.Position))
            return null;
        Sight? found = null;
        foreach (var actor in visible)
        {
            if (actor.Actor != target.Actor || actor.Kind != target.Kind ||
                actor.Instance is 0 or 0xE0000000 or ulong.MaxValue ||
                !InCircle(circle.Position, circle.SearchRadius, actor.Position) ||
                target.AfterBattle is { } area && !area.Near(actor.Position, 6) ||
                target.Placement is { } p && Vector3.DistanceSquared(p, actor.Position) > 36) continue;
            if (found != null) return null;
            found = actor;
        }
        return found is { } live ? circle with
        {
            Position = live.Position, ObjectId = live.Instance, DataId = target.Actor,
            Kind = target.Kind, Search = null, SearchRadius = 0, Discovered = true, Alternatives = false,
            EncounterEnemy = target.Enemy,
            Confidence = target.Placement != null || target.Named ? 94 : 87,
            Evidence = target.AfterBattle != null ? "战斗区已清，当前条目和现场对话对象一致" :
                "当前条目、普通交互监听和搜索区现场对象一致",
            Name = target.Kind == GoalKind.Talk ? "任务人物" : "任务物件"
        } : null;
    }

    internal Objective[] SearchScene(Objective[] circles, ushort area)
    {
        if (!circles.Any(c => c.Territory == area && c.Search is { Length: > 0 })) return [];
        List<Sight> visible = [];
        foreach (var actor in objects)
        {
            if (actor.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj) || !actor.IsTargetable) continue;
            var id = actor.BaseId;
            if (id is < 1000000 or >= 3000000) continue;
            visible.Add(new(id, actor.GameObjectId, actor.Position,
                actor.ObjectKind == ObjectKind.EventNpc ? GoalKind.Talk : GoalKind.Interact));
        }
        List<Objective> matches = [];
        foreach (var circle in circles)
        {
            if (circle.Territory != area || circle.Search == null) continue;
            foreach (var wanted in circle.Search)
                if (BindSight(circle, wanted, visible, wanted.AfterBattle is { } battle && BattleClear(battle)) is { } match &&
                    !matches.Any(o => o.ObjectId == match.ObjectId))
                {
                    var title = match.Kind == GoalKind.Talk
                        ? data.GetExcelSheet<ENpcResident>().GetRowOrDefault(match.DataId)?.Singular.ToString()
                        : data.GetExcelSheet<EObjName>().GetRowOrDefault(match.DataId)?.Singular.ToString();
                    matches.Add(string.IsNullOrWhiteSpace(title) ? match : match with { Name = title });
                }
        }
        return matches.ToArray();
    }

    // Called for both the decision and the final pre-click read. A new wave
    // between the two invalidates the talk even before the player gains aggro.
    private bool BattleClear(BattleArea battle)
    {
        if (objects.LocalPlayer is not { IsDead: false } player ||
            (player.StatusFlags & StatusFlags.InCombat) != 0 || !battle.Near(player.Position, 20)) return false;
        foreach (var actor in objects)
            if (actor is IBattleNpc { BattleNpcKind: BattleNpcSubKind.Combatant, IsDead: false,
                    CurrentHp: > 0, IsTargetable: true } enemy &&
                battle.Matches(enemy.BaseId, enemy.Position)) return false;
        return true;
    }
}
