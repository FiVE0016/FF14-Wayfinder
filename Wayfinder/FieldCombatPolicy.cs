using System.Numerics;

namespace Wayfinder;

// No targeting by name, location alone, quest icon or generic hostility.
internal enum FieldOpponent { None, Attacker, Objective }

// Valid only inside one synchronous target setter. A return to no target
// is different from a request to acquire an unidentified target.
internal readonly record struct FieldTargetWrite(ulong Enemy, ulong Previous, bool Restore)
{
    internal bool Matches(ulong current, ulong requested) =>
        Enemy is not (0 or 0xE0000000 or ulong.MaxValue) &&
        Previous is not (0xE0000000 or ulong.MaxValue) && Previous != Enemy &&
        (Restore ? current == Enemy && requested == Previous : current == Previous && requested == Enemy);
}

internal sealed class FieldCombatPolicy
{
    private Vector3 last;
    private long lastMovement;

    internal bool KeepRiding(long now, Vector3 position, bool flying, bool movingRoute)
    {
        if (lastMovement == 0 || Vector3.DistanceSquared(last, position) >= 1)
        {
            lastMovement = now;
            last = position;
        }
        // Only the flight provider may land the player. Never dismount in mid-air.
        return flying || movingRoute && now - lastMovement < 2500;
    }

    internal void ClearRide() => lastMovement = 0;

    // A passive combatant can be a verified hunt objective or a current
    // attacker. The client hostility hint alone authorises neither.
    internal static bool Candidate(bool hostile, bool verified, bool combatant, bool allied) =>
        !allied && (hostile || verified && combatant);

    internal static bool AimedAtPlayer(ulong player, ulong target, bool casting, ulong castTarget) =>
        player is not (0 or 0xE0000000 or ulong.MaxValue) &&
        (target == player || casting && castTarget == player);

    internal static bool Retaliate(bool engaged, bool enemyEngaged, bool aimed, bool ownEnmity) =>
        engaged && aimed && (enemyEngaged || ownEnmity);

    internal static bool CanDefendAgainst(ulong enemy, ulong selected, bool selectedLive) =>
        enemy is not (0 or 0xE0000000 or ulong.MaxValue) && (!selectedLive || selected == enemy);

    // Only an explicitly bound drop may extend the old search distance.
    // Never use a large marker to relax the live combat range.
    internal static float SearchRange(Objective area) => area is
        { Drop: not null, RoamingHunt: true, SearchRadius: > 0 and <= 240 }
            ? Math.Min(96f, area.SearchRadius) : 48f;

    // A hunt circle describes an area. Its centre can be below a cliff.
    // Only use a live, idle quest enemy as terrain evidence. The actual
    // attack still requires Classify and the native checks on the ground.
    internal static float ApproachScore(Objective area, Vector3 player, Vector3 enemy,
        bool matches, bool busy)
    {
        if (!matches || busy || !area.RoamingHunt || area.Kind != GoalKind.Fight ||
            !Expedition.CanAct(area, area.Territory) || !Expedition.Valid(player) ||
            !Expedition.Valid(enemy) || enemy == default ||
            Vector3.DistanceSquared(area.Position, enemy) > SearchRange(area) * SearchRange(area))
            return float.PositiveInfinity;
        return Vector3.DistanceSquared(player, enemy);
    }

    internal static bool NearHunt(Vector3 player, Vector3 enemy)
    {
        var delta = player - enemy;
        return MathF.Abs(delta.Y) <= 8 && delta.X * delta.X + delta.Z * delta.Z <= 22 * 22;
    }

    // Seeing a hunt target across a slope is useful for steering, but is
    // not a reason to descend on the lower side of the slope.
    internal static bool HuntLanding(Vector3 player, Vector3 enemy)
    {
        var delta = player - enemy;
        return delta.Y is >= -2 and <= 8 && delta.X * delta.X + delta.Z * delta.Z <= 5 * 5;
    }

    internal static bool RefreshHuntPoint(Vector3 player, Vector3 previous, Vector3 enemy) =>
        Vector3.DistanceSquared(previous, enemy) > 4 * 4 &&
        (NearHunt(player, enemy) || Vector3.DistanceSquared(player, previous) <= 8 * 8);

    internal static FieldOpponent Classify(bool encounter, bool playerInCombat, bool enemyInCombat,
        bool targetingPlayer, bool inQuest, float distance, float siteDistance, bool ownEnmity = false,
        float searchRange = 48)
    {
        if (!float.IsFinite(distance) || distance > 45) return FieldOpponent.None;
        if ((encounter || inQuest) && Retaliate(playerInCombat, enemyInCombat, targetingPlayer, ownEnmity))
            return FieldOpponent.Attacker;
        if (inQuest && playerInCombat && enemyInCombat && ownEnmity) return FieldOpponent.Objective;
        if (inQuest && !playerInCombat && !enemyInCombat && siteDistance <= searchRange)
            return FieldOpponent.Objective;
        return FieldOpponent.None;
    }

    internal static bool RetainRotation(bool immediate, long now, long lastEngaged, bool verifiedSameQuestEnemy) =>
        !immediate && verifiedSameQuestEnemy && lastEngaged != 0 && now - lastEngaged is >= 0 and < 2000;

    internal static bool MayArm(bool engaged, bool questEnemy, long lastEngaged, bool reachable,
        ulong enemy, ulong selected, bool soft) =>
        reachable && !soft && enemy is not (0 or 0xE0000000 or ulong.MaxValue) && selected == enemy &&
        (engaged || questEnemy && lastEngaged == 0);

    // Basic single-target skills from the CN Action sheet. Never substitute
    // a dash, a ground target or a multi-target opener.
    internal static uint Starter(uint job, bool distant) => (job, distant) switch
    {
        (1 or 19, true) => 24, (3 or 21, true) => 46, (32, true) => 3624, (37, true) => 16143,
        (4 or 22, true) => 90, (29 or 30, true) => 2247, (34, true) => 7486, (39, true) => 24386, (41, true) => 34632,
        (1 or 19, false) => 9, (3 or 21, false) => 31, (32, false) => 3617, (37, false) => 16137,
        (2 or 20, false) => 53, (4 or 22, false) => 75, (29 or 30, false) => 2240, (34, false) => 7477,
        (39, false) => 24373, (41, false) => 34606,
        (6 or 24, _) => 119, (26 or 27 or 28, _) => 163, (33, _) => 3596, (40, _) => 24283,
        (5 or 23, _) => 97, (31, _) => 2866, (38, _) => 15989,
        (7 or 25, _) => 142, (35, _) => 7503, (42, _) => 34650, (36, _) => 11385, _ => 0
    };

    internal static bool CanOpen(long now, long lastDamage, long nextRequest, bool active, bool engaged) =>
        now >= nextRequest && (!engaged || !active || now - lastDamage >= 4200);

    internal static bool CanBind(bool borrowed, bool attacking, bool currentEnemyLive) =>
        !borrowed && (!attacking || !currentEnemyLive);

    internal static bool RangedAttack(uint job) => job is 5 or 23 or 31 or 38;

    // Keep one ordinary attack in range even when no skill rotation is available.
    internal static float ApproachRadius(uint job, float hitbox) =>
        Math.Clamp(hitbox, 0, 12) + (RangedAttack(job) ? 21 : 2.1f);
}
