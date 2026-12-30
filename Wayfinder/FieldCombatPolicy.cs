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

    internal static bool RangedAttack(uint job) => job is 5 or 23 or 31 or 38;

    // Keep one ordinary attack in range even when no skill rotation is available.
    internal static float ApproachRadius(uint job, float hitbox) =>
        Math.Clamp(hitbox, 0, 12) + (RangedAttack(job) ? 21 : 2.1f);
}
