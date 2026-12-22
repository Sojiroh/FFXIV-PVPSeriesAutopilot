using AutoPvpSeriesGrind.Core.Game;
using AutoPvpSeriesGrind.Core.Rotation;
using AutoPvpSeriesGrind.Core.Util;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.LimitBreak;

internal readonly record struct FireDecision(IBattleChara HardTarget, int EnemiesAffected);

internal sealed class FireDecisionMaker
{
    public const float ScanRangeYalms = 30f;

    private const uint EventideActionId = 29097;
    private const uint SkyHighActionId = 29497;
    private const uint ZantetsukenActionId = 29537;
    private const uint SeitonTenchuActionId = 29515;
    private const uint UnsealedSeitonTenchuActionId = 29516;
    private const uint KuzushiStatusId = 3202;

    // Sky Shatter hits within 10y of the landing; the rest is ground covered during the 4s jump.
    private const float SkyHighReachYalms = 20f;
    private const float EventideMinDamage = 8_000f;
    private const float EventideMaxDamage = 24_000f;
    private const float EventideDamageMargin = 0.9f;

    private static readonly uint[] GuardStatuses = [PvpStatuses.Guard, PvpStatuses.WeakenedGuard];

    private readonly List<IBattleChara> candidates = new(16);

    public FireDecision? Decide(in LbTargetingProfile profile, LbRule rule, LimitBreakOptions settings, IPlayerCharacter self,
        List<IBattleChara> hostiles, List<IBattleChara> allies, HpTracker tracker)
    {
        if (rule.Mode == LbFireMode.Offensive)
        {
            return PickTarget(in profile, rule, settings, self, hostiles, tracker);
        }

        var alliesCounted = rule.Mode == LbFireMode.Defensive ? CountHurtAllies(rule, self, allies) : CountWithin(self, allies, rule.AllyRadiusYalms);
        if (alliesCounted < rule.AllyCountNear || CountWithin(self, hostiles, rule.EnemyRadiusYalms) < rule.EnemyCountNear)
        {
            return null;
        }

        // A team-state rule says when to fire, but an action that only lands on an enemy (Encore of Light, Flare Star)
        // cannot be cast on the player, so it takes an enemy by its own reach with no HP threshold.
        return profile.RequiresEnemyTarget
            ? PickTarget(in profile, threshold: null, settings, self, hostiles, tracker)
            : new FireDecision(self, 0);
    }

    private static int CountHurtAllies(LbRule rule, IPlayerCharacter self, List<IBattleChara> allies)
    {
        var hurt = 0;
        for (var allyIndex = 0; allyIndex < allies.Count; allyIndex++)
        {
            var ally = allies[allyIndex];
            if (VectorMath.HorizontalDistance(self.Position, ally.Position) <= rule.AllyRadiusYalms
                && HpMath.EffectiveHpPercent(ally) < rule.AllyHpPercent)
            {
                hurt++;
            }
        }

        return hurt;
    }

    private static int CountWithin(IPlayerCharacter self, List<IBattleChara> characters, float radiusYalms)
    {
        var count = 0;
        for (var characterIndex = 0; characterIndex < characters.Count; characterIndex++)
        {
            if (VectorMath.HorizontalDistance(self.Position, characters[characterIndex].Position) <= radiusYalms)
            {
                count++;
            }
        }

        return count;
    }

    private FireDecision? PickTarget(in LbTargetingProfile profile, LbRule? threshold, LimitBreakOptions settings, IPlayerCharacter self,
        List<IBattleChara> hostiles, HpTracker tracker)
    {
        candidates.Clear();
        for (var hostileIndex = 0; hostileIndex < hostiles.Count; hostileIndex++)
        {
            var hostile = hostiles[hostileIndex];
            if (IsWorthFiringOn(in profile, hostile, threshold, settings, self, tracker)
                && (profile.Range <= 0f || profile.TargetArea || ActionOps.InRangeAndSight(profile.ActionId, hostile)))
            {
                candidates.Add(hostile);
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (profile.CentersOnCaster)
        {
            return DecidePointBlank(in profile, self);
        }

        return profile.Shape is LbCastShape.CircleAroundTarget or LbCastShape.GroundCircle
            ? DecideCircleAroundTarget(in profile, self)
            : DecideSingleTarget(in profile, self);
    }

    private static bool IsWorthFiringOn(in LbTargetingProfile profile, IBattleChara hostile, LbRule? threshold,
        LimitBreakOptions settings, IPlayerCharacter self, HpTracker tracker)
    {
        if (threshold is not null)
        {
            // HP first: the Kuzushi status scan allocates, so it only runs for a hostile the threshold would reject.
            if (!HpMath.IsBelowThreshold(hostile, threshold) && !HasOwnKuzushi(in profile, hostile, self))
            {
                return false;
            }

            if (profile.ActionId == EventideActionId && HpMath.EffectiveHp(hostile) >= EventideKillCeiling(self))
            {
                return false;
            }
        }

        if (settings.SkipDoomedTargets && tracker.IsDoomed(hostile.EntityId, hostile.CurrentHp))
        {
            return false;
        }

        if (settings.SkipGuardedTargets && !IgnoresGuard(profile.ActionId) && MatchState.HasAnyStatus(hostile, GuardStatuses))
        {
            return false;
        }

        if (Plugin.Cfg.AvoidChiten && MatchState.HasStatus(hostile, PvpStatuses.Chiten))
        {
            return false;
        }

        if (settings.SkipInvulnerableTargets && MatchState.HasAnyStatus(hostile, PvpStatuses.HardImmunities))
        {
            return false;
        }

        return settings.NameBlocklist.Count == 0 || !settings.IsBlocked(hostile.Name.TextValue);
    }

    private static bool IgnoresGuard(uint actionId)
        => actionId is SeitonTenchuActionId or UnsealedSeitonTenchuActionId or ZantetsukenActionId;

    // Zantetsuken deals the full max HP to a target carrying the player's own Kuzushi.
    private static bool HasOwnKuzushi(in LbTargetingProfile profile, IBattleChara hostile, IPlayerCharacter self)
    {
        if (profile.ActionId != ZantetsukenActionId)
        {
            return false;
        }

        foreach (var status in hostile.StatusList)
        {
            if (status is not null && status.StatusId == KuzushiStatusId && status.SourceId == self.EntityId)
            {
                return true;
            }
        }

        return false;
    }

    // Eventide's potency rises with the player's own HP, so a preset tuned for a healthy cast overreaches when low.
    private static float EventideKillCeiling(IPlayerCharacter self)
    {
        var hpFraction = self.MaxHp == 0 ? 0f : (float)self.CurrentHp / self.MaxHp;
        return (EventideMinDamage + (EventideMaxDamage - EventideMinDamage) * hpFraction) * EventideDamageMargin;
    }

    private static bool Reaches(in LbTargetingProfile profile, IPlayerCharacter self, Vector3 position)
    {
        if (profile.ActionId == SkyHighActionId)
        {
            return VectorMath.HorizontalDistance(self.Position, position) <= SkyHighReachYalms;
        }

        // A line with no range runs from the player, in front and behind, rather than toward the target.
        if (profile.Shape == LbCastShape.Line && profile.Range <= 0f)
        {
            var forward = new Vector3(MathF.Sin(self.Rotation), 0f, MathF.Cos(self.Rotation));
            var offset = position - self.Position;
            return MathF.Abs(Vector3.Dot(offset, forward)) <= profile.EffectRange
                && MathF.Abs(Vector3.Dot(offset, VectorMath.RightOf(forward))) <= profile.HalfWidthYalms;
        }

        return VectorMath.HorizontalDistance(self.Position, position) <= profile.CastRange(ScanRangeYalms);
    }

    private FireDecision? DecideSingleTarget(in LbTargetingProfile profile, IPlayerCharacter self)
    {
        IBattleChara? pick = null;
        var bestHp = uint.MaxValue;
        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var candidate = candidates[candidateIndex];
            var hp = HpMath.EffectiveHp(candidate);
            if (hp < bestHp && Reaches(in profile, self, candidate.Position))
            {
                pick = candidate;
                bestHp = hp;
            }
        }

        return pick is null ? null : new FireDecision(pick, 1);
    }

    private FireDecision? DecidePointBlank(in LbTargetingProfile profile, IPlayerCharacter self)
    {
        var radius = profile.AoeRadius;
        IBattleChara? pick = null;
        var bestHp = uint.MaxValue;
        var caught = 0;
        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var candidate = candidates[candidateIndex];
            if (VectorMath.HorizontalDistance(self.Position, candidate.Position) > radius)
            {
                continue;
            }

            caught++;
            var hp = HpMath.EffectiveHp(candidate);
            if (hp < bestHp)
            {
                pick = candidate;
                bestHp = hp;
            }
        }

        return pick is null ? null : new FireDecision(pick, caught);
    }

    private FireDecision? DecideCircleAroundTarget(in LbTargetingProfile profile, IPlayerCharacter self)
    {
        var castRange = profile.CastRange(ScanRangeYalms);
        var aoeRadius = profile.AoeRadius;
        IBattleChara? best = null;
        var bestKuzushi = false;
        var bestScore = 0;
        var bestHp = uint.MaxValue;
        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var candidate = candidates[candidateIndex];
            if (VectorMath.HorizontalDistance(self.Position, candidate.Position) > castRange)
            {
                continue;
            }

            var score = 0;
            for (var neighbourIndex = 0; neighbourIndex < candidates.Count; neighbourIndex++)
            {
                if (VectorMath.HorizontalDistance(candidates[neighbourIndex].Position, candidate.Position) <= aoeRadius)
                {
                    score++;
                }
            }

            var hp = HpMath.EffectiveHp(candidate);
            var kuzushi = HasOwnKuzushi(in profile, candidate, self);
            var better = kuzushi != bestKuzushi ? kuzushi : score > bestScore || (score == bestScore && hp < bestHp);
            if (better)
            {
                best = candidate;
                bestKuzushi = kuzushi;
                bestScore = score;
                bestHp = hp;
            }
        }

        return best is null ? null : new FireDecision(best, bestScore);
    }
}
