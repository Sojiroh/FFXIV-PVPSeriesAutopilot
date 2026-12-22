using AutoPvpSeriesGrind.Core.Util;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Combat;

internal static class TargetScoring
{
    private const float KillPotentialWeight = 3f;
    private const float FocusFireVoteWeight = 1.5f;
    private const float TargetDistanceWeight = 1.5f;
    private const float StickyTargetBonus = 0.75f;
    private const float HealerPriorityBonus = 1.5f;
    private const float RangedPriorityBonus = 1f;
    private const float ObjectiveVoteWeight = 2f;
    private const float MeleeReachYalms = 6f;

    // Ordered worst to best; a higher tier beats any score difference.
    private enum Tier { GuardedHidden, Guarded, Hidden, Open, InMeleeReach }

    public static float Score(PvpSnapshot snapshot, in PvpActor enemy, float rangeYalms, ulong stickyId)
    {
        var score = (1f - enemy.Hp) * KillPotentialWeight;
        score += AllyVotes(snapshot, enemy.Id) * FocusFireVoteWeight;
        score += RolePriority(enemy.Role);
        score -= enemy.DistanceToSelf / rangeYalms * TargetDistanceWeight;
        if (enemy.Id == stickyId)
        {
            score += StickyTargetBonus;
        }
        return score;
    }

    public static PvpActor? Best(PvpSnapshot snapshot, float rangeYalms, ulong stickyId, Func<Vector3, Vector3, bool>? canSee = null)
        => BestOf(snapshot, snapshot.Enemies, rangeYalms, stickyId, canSee);

    public static PvpActor? BestOf(PvpSnapshot snapshot, IReadOnlyList<PvpActor> candidates, float rangeYalms, ulong stickyId,
        Func<Vector3, Vector3, bool>? canSee)
    {
        var meleeSelf = snapshot.SelfRole is PvpRole.Tank or PvpRole.Melee;
        PvpActor? best = null;
        var bestTier = Tier.GuardedHidden;
        var bestScore = float.MinValue;
        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var enemy = candidates[candidateIndex];
            if (!enemy.CanAttack || enemy.DistanceToSelf > rangeYalms)
            {
                continue;
            }

            var score = Score(snapshot, in enemy, rangeYalms, stickyId);
            var tier = enemy.HasGuard ? Tier.Guarded
                : meleeSelf && enemy.DistanceToSelf <= MeleeReachYalms ? Tier.InMeleeReach
                : Tier.Open;
            if (tier < bestTier || (tier == bestTier && score <= bestScore))
            {
                continue;
            }

            // The sight ray is cast only for a candidate that would otherwise take the lead.
            if (canSee is not null && !canSee(snapshot.Self, enemy.Position))
            {
                tier = enemy.HasGuard ? Tier.GuardedHidden : Tier.Hidden;
                if (tier < bestTier || (tier == bestTier && score <= bestScore))
                {
                    continue;
                }
            }

            best = enemy;
            bestTier = tier;
            bestScore = score;
        }
        return best;
    }

    public static PvpActor? LowestHp(PvpSnapshot snapshot, float rangeYalms, Func<Vector3, Vector3, bool>? canSee = null)
    {
        PvpActor? best = null;
        var bestTier = Tier.GuardedHidden;
        var bestHp = float.MaxValue;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (!enemy.CanAttack || enemy.DistanceToSelf > rangeYalms)
            {
                continue;
            }

            var tier = enemy.HasGuard ? Tier.Guarded : Tier.Open;
            if (tier < bestTier || (tier == bestTier && enemy.Hp >= bestHp))
            {
                continue;
            }

            // The sight ray is cast only for a candidate that would otherwise take the lead.
            if (canSee is not null && !canSee(snapshot.Self, enemy.Position))
            {
                tier = enemy.HasGuard ? Tier.GuardedHidden : Tier.Hidden;
                if (tier < bestTier || (tier == bestTier && enemy.Hp >= bestHp))
                {
                    continue;
                }
            }

            best = enemy;
            bestTier = tier;
            bestHp = enemy.Hp;
        }
        return best;
    }

    public static PvpStructure? TeamObjective(PvpSnapshot snapshot, Vector3 around, float reachYalms, float rangeYalms)
    {
        PvpStructure? best = null;
        var bestScore = float.MinValue;
        for (var structureIndex = 0; structureIndex < snapshot.Structures.Count; structureIndex++)
        {
            var structure = snapshot.Structures[structureIndex];
            var distance = VectorMath.HorizontalDistance(structure.Position, around);
            if (structure.AllyVotes == 0 || distance > structure.Radius + reachYalms)
            {
                continue;
            }

            var score = structure.AllyVotes * ObjectiveVoteWeight - distance / rangeYalms;
            if (score > bestScore)
            {
                best = structure;
                bestScore = score;
            }
        }
        return best;
    }

    // An objective nobody on the team has targeted yet still beats standing idle beside it: the nearest structure in
    // reach from where the character stands (Discord: Shatter's tomeliths were pathed to and never attacked).
    public static PvpStructure? NearestStructure(PvpSnapshot snapshot, Vector3 from, float reachYalms, Vector3? crowd = null,
        float crowdReachYalms = 0f)
    {
        PvpStructure? best = null;
        var bestDistance = float.MaxValue;
        for (var structureIndex = 0; structureIndex < snapshot.Structures.Count; structureIndex++)
        {
            var structure = snapshot.Structures[structureIndex];
            var distance = VectorMath.HorizontalDistance(structure.Position, from) - structure.Radius;
            if (distance > reachYalms || distance >= bestDistance)
            {
                continue;
            }
            if (crowd is { } center && VectorMath.HorizontalDistance(structure.Position, center) - structure.Radius > crowdReachYalms)
            {
                continue;
            }

            best = structure;
            bestDistance = distance;
        }
        return best;
    }

    private static int AllyVotes(PvpSnapshot snapshot, ulong enemyId)
    {
        var votes = 0;
        for (var allyIndex = 0; allyIndex < snapshot.Allies.Count; allyIndex++)
        {
            if (snapshot.Allies[allyIndex].TargetId == enemyId)
            {
                votes++;
            }
        }
        return votes;
    }

    private static float RolePriority(PvpRole role) => role switch
    {
        PvpRole.Healer => HealerPriorityBonus,
        PvpRole.Ranged => RangedPriorityBonus,
        _ => 0f,
    };
}
