using AutoPvpSeriesGrind.Core.Game;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Combat;

internal sealed class ManualBrain
{
    private const float EngageRangeYalms = 25f;
    private const float BurstDropPerSec = ModerateStrategyBaseline.BurstSensitivityPercent / 100f;

    private static readonly Func<Vector3, Vector3, bool> CanSee = LineOfSight.IsVisible;

    private readonly BurstMeter burst = new();
    private ulong lastTargetId;

    public bool UnderBurst { get; private set; }

    public void Reset()
    {
        burst.Reset();
        lastTargetId = 0;
        UnderBurst = false;
    }

    // Fed every live tick, casting ones included: a gap in the samples hides the damage taken during it.
    public void ObserveHp(float hp) => UnderBurst = burst.DropPerSecond(hp) >= BurstDropPerSec;

    public ulong PickTarget(PvpSnapshot snapshot, bool picksTargets, TargetingMode mode, ulong playerTargetId)
    {
        if (!picksTargets)
        {
            return playerTargetId;
        }

        var enemy = mode == TargetingMode.LowestHp
            ? TargetScoring.LowestHp(snapshot, EngageRangeYalms, CanSee)
            : TargetScoring.Best(snapshot, EngageRangeYalms, lastTargetId, CanSee);
        lastTargetId = enemy is { DistanceToSelf: <= EngageRangeYalms } inReach
            ? inReach.Id
            : TargetScoring.TeamObjective(snapshot, snapshot.Self, EngageRangeYalms, EngageRangeYalms)?.Id
              ?? TargetScoring.NearestStructure(snapshot, snapshot.Self, EngageRangeYalms)?.Id
              ?? enemy?.Id ?? 0;
        return lastTargetId;
    }
}
