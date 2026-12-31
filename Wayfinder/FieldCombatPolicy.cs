using System.Numerics;

namespace Wayfinder;

// No targeting by name, location alone, quest icon or generic hostility.
internal enum FieldOpponent { None, Attacker, Objective }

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

    internal static FieldOpponent Classify(bool encounter, bool playerInCombat, bool enemyInCombat,
        bool targetingPlayer, bool inQuest, float distance, float siteDistance, bool ownEnmity = false)
    {
        if (!float.IsFinite(distance) || distance > 45) return FieldOpponent.None;
        if (playerInCombat && enemyInCombat && targetingPlayer && (encounter || inQuest))
            return FieldOpponent.Attacker;
        if (inQuest && playerInCombat && enemyInCombat && ownEnmity) return FieldOpponent.Objective;
        if (inQuest && !playerInCombat && !enemyInCombat && siteDistance <= 48)
            return FieldOpponent.Objective;
        return FieldOpponent.None;
    }

    internal static bool RetainRotation(bool immediate, long now, long lastEngaged, bool verifiedSameQuestEnemy) =>
        !immediate && verifiedSameQuestEnemy && lastEngaged != 0 && now - lastEngaged is >= 0 and < 2000;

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
