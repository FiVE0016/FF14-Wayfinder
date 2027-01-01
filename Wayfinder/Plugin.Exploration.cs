using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

namespace Wayfinder;

public sealed partial class Plugin
{
    private readonly TacticMemory tactics = new();
    private readonly Dictionary<QuestSearch.Scope,QuestSearch> searches = [];
    private QuestSearch? liveSearch;
    private ulong searchOwner;
    private (uint Quest, int Step, int Revision, uint Actor, string Method, long At)? investigating;

    private int Experience(string situation, string tactic) => tactics.Score(situation, tactic);

    private void Attempt(string situation, string tactic, AttemptResult result, uint subject = 0)
    {
        tactics.Observe(situation, tactic, result, Environment.TickCount64);
#if JOURNAL
        var action = result switch
        {
            AttemptResult.Proposed => "改用方案",
            AttemptResult.Sent => "已发起",
            AttemptResult.Unavailable => "条件不符",
            AttemptResult.NoReply => "未获反馈",
            AttemptResult.Rejected => "方案不可用",
            _ => "已核实"
        };
        var id = MapActive && !BatchActive ? seeking?.Id ?? following?.Source ?? 0 : chosen;
        WayJournal.Note("任务尝试", $"任务 {id} {situation} · {tactic} · {action} 表号 {subject}",
            result is AttemptResult.Rejected or AttemptResult.NoReply);
#endif
    }

    private void ClearSearches()
    {
        searches.Clear();
        liveSearch = null;
        investigating = null;
        searchOwner = 0;
    }

    // Run only after native completion and this character's group receipts have
    // removed finished goals. A preview or a stale journal read never advances a search.
    private Objective[] ExploreSites(QuestEntry quest, ulong stamp, Vector3 player, Objective[] remaining)
    {
        var sites = QuestSearch.InOrder(remaining);
        if (!run.Active || run.Mode == RouteMode.Lead || !run.Current(quest, stamp) ||
            journeyOwner == 0 || identity.ContentId != journeyOwner || stamp == 0 || procurement != null ||
            run.State is Journey.WaitingForUi or Journey.SceneLoad or Journey.Recovering) return sites;
        if (searchOwner != journeyOwner)
        {
            ClearSearches();
            searchOwner = journeyOwner;
        }
        var scope = new QuestSearch.Scope(quest.Id, quest.Sequence, stamp, zone);
        liveSearch = searches.GetValueOrDefault(scope);
        bool Candidate(Objective g) => g.Territory == zone && (g.Kind != GoalKind.Fight || options.AutoFieldCombat) &&
            (QuestSearch.Circle(g) || QuestSearch.Encounter(g));
        if (sites.Length == 0 || !sites.Any(Candidate) ||
            sites.Any(g => g.Territory == zone && Expedition.CanAct(g, zone) && !QuestSearch.Encounter(g))) return sites;

        if (liveSearch == null)
        {
            if (searches.Count >= 32) searches.Remove(searches.Keys.First());
            searches[scope] = liveSearch = new();
        }
        var now = Environment.TickCount64;
        var circles = sites.Where(Candidate).ToArray();
        // Do not leave an ongoing encounter to start the next object interaction.
        if (circles.Any(g => g.Kind == GoalKind.Fight))
        {
            if (flags[ConditionFlag.InCombat]) return sites;
            if (circles is [{ Search: [{ AfterBattle: { } battle }] }] &&
                !battleVisit.Ready(liveSearch, battle, player, now, !ride.Flying && !ride.Transition, fight != null))
                return sites;
            foreach (var actor in objects)
            {
                if (actor is not IBattleNpc enemy || !LiveEnemy(enemy, true)) continue;
                foreach (var g in circles)
                {
                    if (g.Kind != GoalKind.Fight || g.Search == null) continue;
                    foreach (var link in g.Search)
                        if (link.Enemy != 0 && link.Enemy == enemy.BaseId &&
                            Vector3.DistanceSquared(enemy.Position, link.Spawn) <= 16 * 16)
                            return [g with { Position = link.Spawn, Confidence = 88, EncounterEnemy = link.Enemy,
                                Evidence = "已核实本阶段调查地点和现场出现的讨伐目标" }];
                }
            }
        }
        var live = reader.SearchScene(circles, zone).Where(g => !run.Tried(g) && liveSearch.Available(g, now)).ToArray();
        if (live.Length != 0)
        {
            liveSearch.ResetWait();
            if (run.Locked is { Discovered: true } locked && live.Any(o => Expedition.Same(locked, o)))
                return live;
            if (liveSearch.Focus is { } point && live.Any(g => g.Marker == point.Marker) &&
                Vector3.DistanceSquared(player, point.Position) <= 25 * 25)
            {
                Attempt(QuestSearch.Situation, point.Method, AttemptResult.Confirmed, point.Marker);
                liveSearch.Retire();
            }
            return live;
        }
        if (run.State == Journey.Verifying || circles.Any(QuestSearch.Encounter)) return sites;
        var last = liveSearch.Focus;
        var target = liveSearch.Next(circles, player, now, nav.SearchFloor, method => Experience(QuestSearch.Situation, method));
        if (target == null) return sites.Where(g => g.Territory != zone || !QuestSearch.Circle(g)).ToArray();
        if (liveSearch.Focus is { } focus && last != focus)
            Attempt(QuestSearch.Situation, focus.Method, AttemptResult.Proposed, focus.Marker);
        return [target];
    }

    private bool RefineSearchLanding(Objective goal, long now)
    {
        if (goal.Kind != GoalKind.Unknown || goal.Probe || goal.Territory != zone ||
            run.Mode == RouteMode.Lead || ride.InWater || ride.Diving || ride.Transition || ride.Pending ||
            Vector2.DistanceSquared(new(position.X, position.Z), new(goal.Position.X, goal.Position.Z)) > 25 ||
            position.Y - goal.Position.Y <= 8 || liveSearch is not { Focus.Center: true } search ||
            searchOwner == 0 || searchOwner != identity.ContentId || selected == null ||
            run.State != Journey.Travelling || run.Locked is not { } locked || !Expedition.Same(locked, goal) ||
            !run.Current(selected, reader.ReadProgress(selected)) ||
            !nav.RefineCenter(search, goal, position, now)) return false;
#if JOURNAL
        WayJournal.Note("搜索圈中心地面复核", $"任务 {chosen} 标记 {goal.Marker} " +
            $"地面高于标记 {search.Focus!.Value.Position.Y - goal.Position.Y:F1} 米，按地面观察点重新核对");
#endif
        ReplanFromHere(now);
        return true;
    }

    private bool AdvanceSearch(long now, bool failedRoute)
    {
        if (liveSearch is not { } search || !run.Active || run.Mode == RouteMode.Lead ||
            run.Locked is not { } goal || selected == null || selected.Id != run.QuestId ||
            searchOwner == 0 || searchOwner != identity.ContentId || !run.Current(selected, reader.ReadProgress(selected)) ||
            run.State is not (Journey.AwaitProgress or Journey.Travelling) || procurement != null ||
            ride.Mounted || ride.Flying || ride.Transition || ride.InWater || nav.ManualMovement ||
            dialog.InEvent || dialog.Active || dialog.RecoveryWindow || UnsettledTravel || crystals.ConfirmPending ||
            ferry.Occupied || flags[ConditionFlag.InCombat] || !failedRoute && (nav.Running || nav.Stopping)) return false;

        if (failedRoute && goal.Discovered)
        {
            search.Blocked(goal, now);
            Attempt(QuestSearch.Situation, "直接靠近现场对象", AttemptResult.Rejected, goal.DataId);
            Recheck(now, "当前对象的接近路线已用尽，改查其他位置。");
            return true;
        }
        if (goal.Kind != GoalKind.Unknown || search.Focus is not { } focus ||
            goal.Marker != focus.Marker || goal.Position != focus.Position) return false;
        if (!failedRoute)
        {
            if (!Expedition.AtSearchArea(goal, zone, position) &&
                Vector3.Distance(position, goal.Position) > Expedition.Tolerance(goal))
            {
                Recheck(now, "已离开搜索位置，重新核对任务现场。");
                return true;
            }
            if (!search.Dwell(now)) return false;
        }

        Attempt(QuestSearch.Situation, focus.Method, failedRoute ? AttemptResult.Rejected : AttemptResult.NoReply, focus.Marker);
        search.Retire();
        Recheck(now, failedRoute ? "当前搜索位置不可达，改查同阶段的其他位置。" :
            "现场没有匹配的任务对象，继续调查其他地点。");
        return true;
    }

    private bool StillDiscoverable(QuestEntry quest, Objective goal)
    {
        if (!run.Current(quest, reader.ReadProgress(quest)) || flags[ConditionFlag.InCombat]) return false;
        var original = QuestSearch.InOrder(reader.ReadObjectives(quest, zone, position));
        return reader.SearchScene(original, zone).Any(g => g.Marker == goal.Marker &&
            g.ObjectId == goal.ObjectId && Expedition.Same(g,goal));
    }

    private void SentDiscovery(QuestEntry quest, Objective goal, long now)
    {
        if (!goal.Discovered) return;
        string method = goal.Kind == GoalKind.Talk ? "现场交谈" : "现场调查";
        investigating = (quest.Id, run.Steps, run.Revision, goal.DataId, method, now);
        Attempt("区域交互", method, AttemptResult.Sent, goal.DataId);
    }

    private void DiscoveryMiss(Objective? goal, long now, AttemptResult result)
    {
        if (goal is not { Discovered: true }) return;
        liveSearch?.Missed(goal, now);
        Attempt("区域交互", goal.Kind == GoalKind.Talk ? "现场交谈" : "现场调查", result, goal.DataId);
        investigating = null;
    }

    private void ReadDiscoveryResult(long now, int previousRevision)
    {
        if (investigating is not { } action) return;
        if (action.Quest != run.QuestId || identity.ContentId != searchOwner || now - action.At > 120_000 ||
            previousRevision != action.Revision)
        {
            investigating = null;
            return;
        }
        if (run.Steps <= action.Step && run.State != Journey.Complete) return;
        Attempt("区域交互", action.Method, AttemptResult.Confirmed, action.Actor);
        investigating = null;
    }
}
