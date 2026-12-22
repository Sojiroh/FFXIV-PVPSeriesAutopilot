using AutoPvpSeriesGrind.Core.Game;
using AutoPvpSeriesGrind.Core.Humanize;
using AutoPvpSeriesGrind.Core.Util;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Combat;

internal class FrontlineBrain
{
    private const float EnemyFrontSampleYalms = 40f;
    private const float HoldStopRange = 2f;
    private const float TravelStopRange = 6f;
    private const float CrowdLeadSeconds = 1.2f;

    private const float FormationLateralWander = 2.4f;
    private const float FormationDepthWander = 1.8f;
    private const float FormationDriftYalmsPerSec = 0.7f;
    private const int FormationHoldMinMs = 6000;
    private const int FormationHoldMaxMs = 15000;
    private const float AxisBlend = 0.25f;
    private const float AxisReversalCosine = -0.9f;
    private const float AllySeparationYalms = 2.4f;

    private const float StructureClearanceYalms = 1.2f;
    private const float StructureCrowdReachYalms = 15f;
    private const float StructureMeleeStandoff = 2f;
    private const float StructureRangedStandoff = 12f;

    private static readonly Func<Vector3, Vector3, bool> CanSee = LineOfSight.IsVisible;

    private readonly BurstMeter burst = new();
    private readonly CrowdPicker crowdPicker = new();
    private readonly CrowdTracker crowdTracker = new();
    private readonly MountPolicy mountPolicy = new();
    private readonly DriftingSlot formationSlot = new(FormationDriftYalmsPerSec, FormationHoldMinMs, FormationHoldMaxMs);
    private FrontlineProfile profile = FrontlineProfile.For(PvpStrategy.Moderate);
    private Persona persona = Persona.Neutral;
    private Vector3? axis;
    private bool hurt;
    private ulong lastTargetId;

    public bool OwnsTargeting { get; set; }
    public TargetingMode Targeting { get; set; } = TargetingMode.Smart;
    public Func<Vector3, bool>? Reachable { get; set; }
    public bool UnderBurst { get; private set; }
    // Measured before hazards: a dodge exit a few yalms away must not read as having arrived.
    public float PlannedTravelYalms { get; private set; }
    public bool CrowdRiding { get; private set; }
    public bool TeamOnTheMove => crowdTracker.Moving;
    protected virtual bool FollowTeamObjectivesOnly => false;

    public void SetStrategy(PvpStrategy strategy, CustomFrontlineProfile? custom = null)
        => profile = FrontlineProfile.For(strategy, custom);

    public void SetPersona(in Persona value) => persona = value;

    public void MarkBase(Vector3 position) => crowdPicker.MarkBase(position);

    public void OnDeath() => mountPolicy.Reset();

    public MountDecision DecideMount(in MountInputs inputs, long nowMs)
        => mountPolicy.Decide(in inputs, profile.MountDistance, profile.EnemyAwareRadius, in persona, nowMs);

    public void Reset()
    {
        burst.Reset();
        crowdPicker.Reset();
        crowdTracker.Reset();
        mountPolicy.Reset();
        formationSlot.Reset();
        axis = null;
        hurt = false;
        lastTargetId = 0;
        UnderBurst = false;
        CrowdRiding = false;
        PlannedTravelYalms = 0f;
    }

    public void ObserveHp(float hp) => UnderBurst = burst.DropPerSecond(hp) >= profile.BurstDropPerSec;

    public MovePlan Decide(PvpSnapshot snapshot)
    {
        var plan = ChoosePlan(snapshot);
        PlannedTravelYalms = VectorMath.HorizontalDistance(snapshot.Self, plan.Destination);
        return HazardAvoidance.Apply(snapshot, in plan, Reachable);
    }

    private MovePlan ChoosePlan(PvpSnapshot snapshot)
    {
        UpdateHurt(snapshot);

        var cluster = crowdPicker.Pick(snapshot, crowdTracker.Position, Environment.TickCount64);
        if (cluster is { } picked)
        {
            crowdTracker.Update(picked.Densest);
        }
        else
        {
            crowdTracker.Reset();
        }
        CrowdRiding = cluster is { IsRiding: true };

        var target = ChooseTarget(snapshot);
        if (crowdTracker.Position is not { } crowd)
        {
            return WithoutTeam(snapshot, target?.Id ?? 0);
        }

        var structure = target is null
            ? TargetScoring.TeamObjective(snapshot, crowd, StructureCrowdReachYalms, profile.EngageRange)
              ?? (FollowTeamObjectivesOnly ? null : NearestStructureByCrowd(snapshot, crowd))
            : null;
        var targetId = target?.Id ?? structure?.Id ?? 0;
        var forward = FormationAxis(snapshot, crowd);
        var right = VectorMath.RightOf(forward);
        var lead = crowdTracker.Lead(CrowdLeadSeconds) * persona.LeadScale;
        var slot = FormationSlot(snapshot.PrefersBackline);
        var distanceToCrowd = Vector3.Distance(snapshot.Self, crowd);

        if (distanceToCrowd > profile.RegroupDistance)
        {
            var rejoin = Settle(snapshot, crowd + lead + right * slot.X);
            return new MovePlan(MoveKind.Engage, rejoin, crowd, TravelStopRange, Sprint: true, $"rejoin the team, {distanceToCrowd:F0}y away",
                Pursue: false, Posture.Regroup, targetId);
        }

        if (hurt)
        {
            var safe = Settle(snapshot, crowd + RetreatFromCrowd(lead - forward * profile.RetreatOffset + right * slot.X));
            return new MovePlan(MoveKind.Retreat, safe, crowd, HoldStopRange, Sprint: true, $"hurt hp={snapshot.SelfHp:P0}, behind the team",
                Pursue: false, Posture.Retreat, targetId);
        }

        var station = crowd + lead + right * slot.X + forward * slot.Y;
        string reason;
        if (structure is { } objective)
        {
            station = RingAround(objective, station, snapshot.PrefersBackline);
            reason = $"hitting the objective with the team, {objective.AllyVotes} on it";
        }
        else
        {
            reason = target is { } chosen && snapshot.EnemiesWithin(profile.EngageRange) > 0
                ? $"with the team → {(int)(chosen.Hp * 100)}%@{chosen.DistanceToSelf:F0}y"
                : "with the team";
        }
        return new MovePlan(MoveKind.Hold, Settle(snapshot, station), crowd, HoldStopRange, Sprint: false, reason, Pursue: false, Posture.Hold, targetId);
    }

    private MovePlan WithoutTeam(PvpSnapshot snapshot, ulong targetId)
    {
        if (crowdPicker.Base is { } home && VectorMath.HorizontalDistance(snapshot.Self, home) > TravelStopRange)
        {
            return new MovePlan(MoveKind.Engage, home, home, TravelStopRange, Sprint: true, "no team left, back to base",
                Pursue: false, Posture.Regroup, targetId);
        }
        return new MovePlan(MoveKind.Hold, snapshot.Self, snapshot.Self, HoldStopRange, Sprint: false, "waiting for the team",
            Pursue: false, Posture.Hold, targetId);
    }

    // The sideways slot adds to the fall-back distance; past the regroup line retreat and rejoin would alternate.
    private Vector3 RetreatFromCrowd(Vector3 offset)
    {
        var reach = profile.RegroupDistance - CustomFrontlineProfile.RetreatMarginYalms;
        var length = VectorMath.HorizontalDistance(offset, Vector3.Zero);
        return length > reach ? offset * (reach / length) : offset;
    }

    // A structure the regroup check would call us back from makes a melee bounce between it and the team.
    private PvpStructure? NearestStructureByCrowd(PvpSnapshot snapshot, Vector3 crowd)
        => TargetScoring.NearestStructure(snapshot, snapshot.Self, profile.EngageRange, crowd,
            profile.RegroupDistance - StructureMeleeStandoff);

    private Vector2 FormationSlot(bool backline)
    {
        var depth = (backline ? -profile.BackOffset : profile.FrontOffset) + persona.FormationDepthYalms;
        var shape = new SlotShape(new Vector2(persona.FormationLateralYalms, depth),
            new Vector2(FormationLateralWander, FormationDepthWander) * persona.Restlessness, 0f, float.MaxValue);
        return formationSlot.Step(in shape, Environment.TickCount64);
    }

    private Vector3 FormationAxis(PvpSnapshot snapshot, Vector3 crowd)
    {
        var desired = FrontDirection(snapshot, crowd)
                      ?? (crowdTracker.Moving ? VectorMath.FlatDirection(crowdTracker.Velocity) : null)
                      ?? (crowdPicker.Base is { } basePosition ? VectorMath.FlatDirection(crowd - basePosition) : null)
                      ?? VectorMath.FlatDirection(crowd - snapshot.Self)
                      ?? Vector3.UnitZ;
        if (axis is not { } previous)
        {
            axis = desired;
            return desired;
        }

        var toward = Vector3.Dot(previous, desired) < AxisReversalCosine ? VectorMath.RightOf(previous) : desired;
        axis = VectorMath.FlatDirection(Vector3.Lerp(previous, toward, AxisBlend)) ?? toward;
        return axis.Value;
    }

    private static Vector3 Settle(PvpSnapshot snapshot, Vector3 point)
        => Spacing.KeepOutside(snapshot.Structures, Spacing.KeepApart(snapshot.Allies, point, AllySeparationYalms), snapshot.Self,
            StructureClearanceYalms);

    private static Vector3 RingAround(PvpStructure structure, Vector3 preferred, bool backline)
    {
        var standoff = structure.Radius + (backline ? StructureRangedStandoff : StructureMeleeStandoff);
        var bearing = VectorMath.FlatDirection(preferred - structure.Position) ?? Vector3.UnitX;
        return (structure.Position + bearing * standoff) with { Y = preferred.Y };
    }

    private void UpdateHurt(PvpSnapshot snapshot)
    {
        if (!hurt)
        {
            hurt = snapshot.SelfHp <= profile.HurtHp || (snapshot.FocusCount >= profile.FocusHurtCount && snapshot.SelfHp <= profile.FocusedHurtHp);
            return;
        }
        if (snapshot.SelfHp >= profile.RecoveredHp && snapshot.FocusCount < profile.FocusHurtCount)
        {
            hurt = false;
        }
    }

    private static Vector3? FrontDirection(PvpSnapshot snapshot, Vector3 crowd)
    {
        var sum = Vector3.Zero;
        var count = 0;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (Vector3.Distance(enemy.Position, crowd) <= EnemyFrontSampleYalms)
            {
                sum += enemy.Position;
                count++;
            }
        }
        return count == 0 ? null : VectorMath.FlatDirection(sum / count - crowd);
    }

    private PvpActor? ChooseTarget(PvpSnapshot snapshot)
    {
        if (!OwnsTargeting && snapshot.CurrentTarget is { CanAttack: true } current)
        {
            return current;
        }
        var best = Targeting == TargetingMode.LowestHp
            ? TargetScoring.LowestHp(snapshot, profile.EngageRange, CanSee)
            : TargetScoring.Best(snapshot, profile.EngageRange, lastTargetId, CanSee);
        lastTargetId = best?.Id ?? 0;
        return best;
    }
}
