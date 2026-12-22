using AutoPvpSeriesGrind.Core.Humanize;
using AutoPvpSeriesGrind.Core.Util;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Combat;

internal sealed class PvpBrain(PvpStrategy strategy)
{
    private const float RetreatStopRange = 3f;
    private const float StageStopRange = 2f;
    private const float RepositionStopRange = 1.5f;
    private const float BacklineStopRange = 2f;
    private const float StageLead = 5f;          // yalms ahead of the team toward the point while staging
    private const float StageThreatMarginYalms = 2f; // staging sits this far outside threat range, not on its edge
    private const float MinStandoffLineYalms = 5f;   // own-side weight that steadies a short, swinging line to the enemies
    private const float HoldTargetRangeYalms = 22f;  // ranged hold stations stay within casting reach of the target
    private const float SettledPullYalms = 5f;
    private const float PushEnterSlack = 0.25f;  // force this far below PushAdvantage still starts a push
    private const float PushLeaveSlack = 0.75f;  // and this far below still keeps one going
    private const float KillPushHp = 0.3f;
    private const float PursuitSprintGap = 8f;
    private const int SoloFeedEnemies = 2;        // alone (no ally nearby) vs this many = a feed, never solo it
    private const float AllyBlendMinDot = -0.15f; // below this the team is behind the enemy line; flee to spawn instead
    private const float FocusFalloffMult = 2f;    // a focuser past ThreatRadius*this contributes no pressure
    private const float FocusFalloffEpsilon = 0.01f;
    private const float EnemyBaseAvoidRadius = 25f; // defensive moves never resolve this close to the enemy spawn gate
    private const float MeleeFocusBump = 0.5f;    // a melee in your face commits harder than a ranged poke
    private const long MinDwellMs = 700;          // hold a defensive stance this long before relaxing it (anti-thrash)
    private const float CrystalRideHeadStart = 8f;   // losing locally, ride only with this much travel lead over the nearest enemy
    private const float CrystalRideEscortSlack = 8f; // or with the ally cluster arriving within this many yalms of you
    private const float RideStartClearYalms = 12f;   // no enemy this close to the crystal before stepping onto it
    private const float RideKeepClearYalms = 10f;    // once riding, only an enemy this close pushes us off
    private const float OnCrystalYalms = 5f;
    private const int StagePointDeficit = 2;          // allies on the point outmanned by this many = stage, don't trickle in
    private const float StageHpMargin = 0.5f;         // enemy HP must outweigh ours by this, or even numbers flicker
    private const float MinFanRadius = 1f;            // closer than this the blocker is vertical; swinging sideways won't help
    private const int EscapeCandidateCount = 12;
    private const float EscapeThreatScale = 30f;      // yalm-equivalent pressure of one enemy at point-blank
    private const float MinThreatDistance = 2f;
    private const float EscapeAnchorWeight = 0.5f;    // each yalm closer to the pull point is worth this much
    private const float EscapeLosBreakBonus = 8f;     // breaking the nearest focuser's sight line ~= 16y closer to the team
    private const float ThreatFocuserBump = 0.75f;
    private const float ThreatMeleeBump = 0.5f;
    private const float TeamAdvantageForceWeight = 0.5f; // each net dead enemy counts as half a fighter on our side
    private const float DegToRad = MathF.PI / 180f;
    private const float AttackRangeYalms = 25f;
    private const float HoldDriftYalmsPerSec = 0.5f;
    private const int HoldSlotMinMs = 3500;
    private const int HoldSlotMaxMs = 9000;
    private const long CalmBeforeReengageMs = 1500;
    private const float MinFidgetYalms = 0.6f;
    private const float FidgetSpreadYalms = 2.4f;

    private static readonly float[] FanAngleDegrees = [30f, -30f, 60f, -60f, 90f, -90f, 120f, -120f];

    // Ordered by urgency; ApplyDwell compares ranks via (int), so the order matters.
    private enum Stance { Engage, Stage, Reposition, Regroup, Retreat }

    private readonly record struct EngageChoice(
        Vector3 Destination,
        float StopRange,
        bool Pursue,
        bool Sprint,
        string Label,
        Posture Posture);

    private readonly HashSet<ulong> allyRoster = [];
    private readonly HashSet<ulong> enemyRoster = [];
    private readonly List<PvpActor> targetPool = [];
    private StrategyProfile baseProfile = StrategyProfile.For(strategy);
    private StrategyProfile profile = StrategyProfile.For(strategy);
    private bool roleOverlayEnabled = strategy != PvpStrategy.Custom;
    private PvpRole appliedRole = PvpRole.Unknown;
    private readonly BurstMeter burst = new();
    private readonly CrystalEscort escort = new();
    private readonly DriftingSlot holdSlot = new(HoldDriftYalmsPerSec, HoldSlotMinMs, HoldSlotMaxMs);
    private Persona persona = Persona.Neutral;
    private Vector3? enemyBase;
    private bool retreating;
    private bool pushing;
    private bool riding;
    private Stance committedStance = Stance.Engage;
    private long committedAtMs;
    private ulong lastTargetId;

    public bool OwnsTargeting { get; set; }

    public TargetingMode Targeting { get; set; } = TargetingMode.Smart;

    public bool UnderBurst { get; private set; }

    public Func<Vector3, Vector3, bool> CanSee { get; set; } = static (_, _) => true;

    public Func<Vector3, bool> Reachable { get; set; } = static _ => true;

    public void SetPersona(in Persona value) => persona = value;

    public void SetStrategy(PvpStrategy s, CustomStrategyProfile? custom = null)
    {
        baseProfile = StrategyProfile.For(s, custom);
        roleOverlayEnabled = s != PvpStrategy.Custom;
        profile = EffectiveProfile(appliedRole);
    }

    private void ApplyRole(PvpRole role)
    {
        if (role == appliedRole)
        {
            return;
        }
        appliedRole = role;
        profile = EffectiveProfile(role);
    }

    private StrategyProfile EffectiveProfile(PvpRole role)
        => roleOverlayEnabled ? baseProfile.WithRole(role) : baseProfile;

    public void Reset()
    {
        allyRoster.Clear();
        enemyRoster.Clear();
        OnDeath();
    }

    // The rosters survive dying: they are how the dead are counted, and a teammate still down stays down.
    public void OnDeath()
    {
        burst.Reset();
        escort.Reset();
        holdSlot.Reset();
        enemyBase = null;
        retreating = false;
        pushing = false;
        riding = false;
        committedStance = Stance.Engage;
        committedAtMs = 0;
        lastTargetId = 0;
        UnderBurst = false;
    }

    // Fed every live tick, casting ones included: a gap in the samples hides the damage taken during it.
    public void ObserveHp(float hp) => UnderBurst = burst.DropPerSecond(hp) >= profile.BurstDropPerSec;

    public MovePlan Decide(PvpSnapshot snapshot, Vector3 safeAnchor, Vector3? enemyBasePosition = null, bool overtime = false)
    {
        enemyBase = enemyBasePosition;
        ApplyRole(snapshot.SelfRole);
        var bursting = UnderBurst;

        var focal = FocalPoint(snapshot);

        var enemiesNear = PvpSnapshot.CountWithin(snapshot.Enemies, snapshot.Self, profile.ThreatRadius);
        var alliesNear = PvpSnapshot.CountWithin(snapshot.Allies, snapshot.Self, profile.SupportRadius);
        var headcountForce = (1 + alliesNear) - enemiesNear;
        var teamAdvantage = TeamAdvantage(snapshot);
        var effectiveForce = WeightedForce(snapshot) + teamAdvantage * TeamAdvantageForceWeight;
        pushing = effectiveForce >= profile.PushAdvantage - (pushing ? PushLeaveSlack : PushEnterSlack);

        var enemiesAtPoint = PvpSnapshot.CountWithin(snapshot.Enemies, focal, profile.EngageRadius);
        var alliesAtPoint = PvpSnapshot.CountWithin(snapshot.Allies, focal, profile.EngageRadius);

        var focus = WeightedFocus(snapshot);

        if (!retreating)
        {
            if (snapshot.SelfHp <= profile.PanicHp)
            {
                retreating = true;
            }
            else if (snapshot.SelfHp <= profile.DisengageHp && (focus >= profile.FocusRetreatCount || headcountForce < 0 || bursting))
            {
                retreating = true;
            }
        }
        else if (snapshot.SelfHp >= profile.ReengageHp && headcountForce >= 0 && focus < profile.FocusRetreatCount
                 && burst.MsSinceLastHit >= CalmBeforeReengageMs)
        {
            retreating = false;
        }

        var desired = ChooseStance(snapshot, focal, effectiveForce, alliesNear, enemiesNear, enemiesAtPoint, alliesAtPoint,
            focus, bursting, overtime);
        var stance = ApplyDwell(desired);
        if (stance != Stance.Engage)
        {
            riding = false;
        }
        // Retreat and Regroup sprint, and any attack ends PvP Sprint, so those two carry no target.
        var target = stance is Stance.Retreat or Stance.Regroup ? null : SelectTarget(snapshot, focal);
        var targetId = target?.Id ?? 0;

        var advantageTag = TeamAdvantageTag(teamAdvantage);
        var plan = stance switch
        {
            Stance.Retreat => FallBack(snapshot, safeAnchor, Posture.Retreat, $"retreat hp={snapshot.SelfHp:P0} focus={snapshot.FocusCount}"),
            Stance.Regroup => FallBack(snapshot, safeAnchor, Posture.Regroup, $"regroup {1 + alliesNear}v{enemiesNear} on you{advantageTag}"),
            Stance.Reposition => Reposition(snapshot, bursting, $"focused x{snapshot.FocusCount}, reposition") with { TargetId = targetId },
            Stance.Stage => Stage(snapshot, focal, $"staging {1 + alliesNear}v{enemiesNear}, wait for team{advantageTag}")
                with { TargetId = targetId },
            _ => Engage(snapshot, focal, target, alliesNear, enemiesNear, effectiveForce, advantageTag, overtime),
        };
        return HazardAvoidance.Apply(snapshot, in plan, Reachable);
    }

    private float WeightedForce(PvpSnapshot snapshot)
    {
        var force = 1f;
        for (var allyIndex = 0; allyIndex < snapshot.Allies.Count; allyIndex++)
        {
            var ally = snapshot.Allies[allyIndex];
            if (ally.DistanceToSelf <= profile.SupportRadius)
            {
                force += ally.Hp;
            }
        }
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (enemy.DistanceToSelf <= profile.ThreatRadius)
            {
                force -= enemy.Hp;
            }
        }
        return force;
    }

    private int TeamAdvantage(PvpSnapshot snapshot)
    {
        for (var allyIndex = 0; allyIndex < snapshot.Allies.Count; allyIndex++)
        {
            allyRoster.Add(snapshot.Allies[allyIndex].Id);
        }
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            enemyRoster.Add(snapshot.Enemies[enemyIndex].Id);
        }
        var deadEnemies = Math.Max(0, enemyRoster.Count - snapshot.Enemies.Count);
        var deadAllies = Math.Max(0, allyRoster.Count - snapshot.Allies.Count);
        return deadEnemies - deadAllies;
    }

    private static string TeamAdvantageTag(int teamAdvantage) => teamAdvantage switch
    {
        > 0 => $", {teamAdvantage} up",
        < 0 => $", {-teamAdvantage} down",
        _ => "",
    };

    private Stance ChooseStance(PvpSnapshot snapshot, Vector3 focal, float effectiveForce, int alliesNear, int enemiesNear,
        int enemiesAtPoint, int alliesAtPoint, float focus, bool bursting, bool overtime)
    {
        if (retreating)
            return Stance.Retreat;

        // In overtime an uncontested crystal ends the match, so nothing short of low HP keeps us off it.
        if (overtime)
            return Stance.Engage;

        var isolated = alliesNear == 0;
        var soloFeed = isolated && enemiesNear >= SoloFeedEnemies;
        var overwhelmed = enemiesNear >= 1 && effectiveForce < -profile.OutnumberMargin;
        if (soloFeed || overwhelmed)
            return Stance.Regroup;

        if (focus >= profile.FocusRepositionCount && (effectiveForce <= 0f || isolated || bursting))
            return Stance.Reposition;

        var pointHeldByEnemy = alliesAtPoint == 0 && enemiesAtPoint > 0;
        var trickleFight = alliesAtPoint > 0 && enemiesAtPoint - alliesAtPoint >= StagePointDeficit;
        if ((pointHeldByEnemy || trickleFight) && !HoldsClearCrystal(snapshot)
            && (effectiveForce < 0f || OutweighedAtPoint(snapshot, focal)))
            return Stance.Stage;

        return Stance.Engage;
    }

    // Force only sees enemies around us; the whole group at the point has to count, or one stepping close starts a push.
    private bool OutweighedAtPoint(PvpSnapshot snapshot, Vector3 focal)
    {
        var allies = MathF.Max(HpWithin(snapshot.Allies, snapshot.Self, profile.SupportRadius),
            HpWithin(snapshot.Allies, focal, profile.EngageRadius));
        return 1f + allies + StageHpMargin < HpWithin(snapshot.Enemies, focal, profile.EngageRadius);
    }

    private static float HpWithin(IReadOnlyList<PvpActor> actors, Vector3 center, float radius)
    {
        var sum = 0f;
        for (var actorIndex = 0; actorIndex < actors.Count; actorIndex++)
        {
            if (Vector3.Distance(actors[actorIndex].Position, center) <= radius)
            {
                sum += actors[actorIndex].Hp;
            }
        }
        return sum;
    }

    // Already standing on a crystal nobody is contesting is not an approach to call off.
    private bool HoldsClearCrystal(PvpSnapshot snapshot)
        => snapshot.Objective is { } crystal
            && VectorMath.HorizontalDistance(snapshot.Self, crystal) <= OnCrystalYalms
            && (NearestEnemyTo(snapshot.Enemies, crystal) is not { } enemy || Vector3.Distance(enemy, crystal) > RideKeepClearYalms);

    // Escalation is immediate; relaxing out of a defensive stance waits MinDwellMs so it can't thrash at a boundary.
    private Stance ApplyDwell(Stance desired)
    {
        var now = Environment.TickCount64;
        if (desired == committedStance)
            return committedStance;

        var escalating = (int)desired > (int)committedStance;
        if (!escalating && committedStance != Stance.Engage && now - committedAtMs < MinDwellMs)
            return committedStance;

        committedStance = desired;
        committedAtMs = now;
        return desired;
    }

    private Vector3 FocalPoint(PvpSnapshot snapshot)
        => snapshot.SelfRole == PvpRole.Healer
            ? CohesionCenter(snapshot) ?? snapshot.Objective ?? snapshot.Self
            : snapshot.Objective ?? snapshot.AllyCluster?.Centroid ?? snapshot.Self;

    // A group that has only just respawned can outnumber the players still on the point; it must not drag them back.
    private Vector3? CohesionCenter(PvpSnapshot snapshot)
    {
        if (snapshot.AllyCluster?.Centroid is not { } center)
        {
            return null;
        }
        var trailing = snapshot.Objective is { } objective
            && Vector3.Distance(center, objective) > Vector3.Distance(snapshot.Self, objective) + profile.CohesionRadius;
        return trailing ? null : center;
    }

    private float WeightedFocus(PvpSnapshot snapshot)
    {
        var start = profile.ThreatRadius;
        var end = MathF.Max(start * FocusFalloffMult, start + FocusFalloffEpsilon);
        var sum = 0f;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (enemy.TargetId != snapshot.SelfId)
            {
                continue;
            }
            var distance = enemy.DistanceToSelf;
            var weight = distance <= start ? 1f : distance >= end ? 0f : 1f - (distance - start) / (end - start);
            if (enemy.IsMelee && distance <= start)
            {
                weight += MeleeFocusBump;
            }
            sum += weight;
        }
        return sum;
    }

    private MovePlan Engage(PvpSnapshot snapshot, Vector3 focal, PvpActor? target, int alliesNear, int enemiesNear, float effectiveForce,
        string advantageTag, bool overtime)
    {
        var ride = overtime ? snapshot.Objective : RideableObjective(snapshot, effectiveForce);
        riding = ride is not null;
        if (ride is { } crystal)
        {
            return RideCrystal(snapshot, crystal, target?.Id ?? 0, overtime ? "overtime, to the crystal" : "ride crystal, point free");
        }

        // A hard target that has fled must not drag the backline station after it; attacks still go to it.
        var stationTarget = snapshot.PrefersBackline && target is { } held
                && held.DistanceToSelf > MathF.Max(profile.EngageRadius, AttackRangeYalms)
            ? null
            : target;
        var killable = stationTarget is { Hp: < KillPushHp } && enemiesNear <= 1 + alliesNear;
        var push = pushing || killable;

        EngageChoice choice;
        if (snapshot.PrefersBackline)
        {
            choice = EngageBackline(snapshot, focal, push, stationTarget);
        }
        else if (push && target is { } meleeTarget)
        {
            choice = EngageChase(meleeTarget);
        }
        else
        {
            choice = EngageHold(focal);
        }

        var anchored = choice.Posture == Posture.Hold ? Fidget(choice.Destination) : choice.Destination;
        var destination = ClampCohesion(anchored, CohesionCenter(snapshot), profile.CohesionRadius);
        if (snapshot.PrefersBackline && stationTarget is { } losTarget)
        {
            destination = EnsureLineOfFire(losTarget, destination);
        }

        var targetDescription = target is { } chosenTarget ? $" → {(int)(chosenTarget.Hp * 100)}%@{chosenTarget.DistanceToSelf:F0}y" : "";
        var kind = choice.Posture == Posture.Hold ? MoveKind.Hold : MoveKind.Engage;
        return new MovePlan(
            Kind: kind,
            Destination: destination,
            Fallback: destination,
            StopRange: choice.StopRange,
            Sprint: choice.Sprint,
            Reason: $"{choice.Label} {1 + alliesNear}v{enemiesNear}{advantageTag}{targetDescription}",
            Pursue: choice.Pursue,
            Posture: choice.Posture,
            TargetId: target?.Id ?? 0);
    }

    private MovePlan RideCrystal(PvpSnapshot snapshot, Vector3 crystal, ulong targetId, string approachReason)
    {
        var step = escort.Step(snapshot, crystal, enemyBase, in persona);
        if (step.Settled)
        {
            return new MovePlan(MoveKind.Hold, snapshot.Self, crystal, 0f, Sprint: false, "on the crystal, letting it come",
                Pursue: false, Posture.Push, targetId);
        }
        return new MovePlan(MoveKind.Engage, step.Destination, crystal, step.StopRange, step.Sprint, approachReason,
            Pursue: true, Posture.Push, targetId);
    }

    private Vector3 Fidget(Vector3 destination)
    {
        if (persona.Restlessness <= 0f)
        {
            return destination;
        }

        var reach = MinFidgetYalms + persona.Restlessness * FidgetSpreadYalms;
        var offset = holdSlot.Step(new SlotShape(Vector2.Zero, new Vector2(reach, reach), 0f, reach), Environment.TickCount64);
        return destination + new Vector3(offset.X, 0f, offset.Y);
    }

    private Vector3? RideableObjective(PvpSnapshot snapshot, float effectiveForce)
    {
        if (snapshot.Objective is not { } objective)
        {
            return null;
        }

        var enemyDistance = NearestEnemyTo(snapshot.Enemies, objective) is { } nearest
            ? Vector3.Distance(nearest, objective)
            : float.MaxValue;
        if (enemyDistance <= (riding ? RideKeepClearYalms : RideStartClearYalms))
        {
            return null;
        }

        var selfDistance = Vector3.Distance(snapshot.Self, objective);
        if (effectiveForce >= 0f || enemyDistance >= selfDistance + CrystalRideHeadStart)
        {
            return objective;
        }

        if (snapshot.AllyCluster is { } cluster
            && Vector3.Distance(cluster.Centroid, objective) <= selfDistance + CrystalRideEscortSlack)
        {
            return objective;
        }
        return null;
    }

    private Vector3 EnsureLineOfFire(PvpActor target, Vector3 destination)
    {
        if (CanSee(destination, target.Position))
        {
            return destination;
        }

        var offset = destination - target.Position;
        offset.Y = 0;
        var radius = offset.Length();
        if (radius < MinFanRadius)
        {
            return destination;
        }

        var baseDirection = offset / radius;
        for (var angleIndex = 0; angleIndex < FanAngleDegrees.Length; angleIndex++)
        {
            var candidate = target.Position + RotateY(baseDirection, FanAngleDegrees[angleIndex] * DegToRad) * radius;
            if (CanSee(candidate, target.Position))
            {
                return candidate;
            }
        }
        return destination;
    }

    private static Vector3 RotateY(Vector3 v, float radians)
    {
        var sin = MathF.Sin(radians);
        var cos = MathF.Cos(radians);
        return new Vector3(v.X * cos - v.Z * sin, v.Y, v.X * sin + v.Z * cos);
    }

    private PvpActor? SelectTarget(PvpSnapshot snapshot, Vector3 focal)
    {
        if (OwnsTargeting)
        {
            return ChooseTarget(snapshot, focal);
        }
        return snapshot.CurrentTarget is { CanAttack: true } current ? current : ChooseTarget(snapshot, focal);
    }

    private EngageChoice EngageBackline(PvpSnapshot snapshot, Vector3 focal, bool push, PvpActor? target)
    {
        var destination = push && target is { } backlineTarget
            ? BacklineOnTarget(snapshot, backlineTarget)
            : BacklineHold(snapshot, focal, target);
        var label = push ? "push" : "hold";
        var posture = push ? Posture.Push : Posture.Hold;
        return new EngageChoice(destination, BacklineStopRange, Pursue: false, Sprint: false, label, posture);
    }

    private EngageChoice EngageChase(PvpActor target)
    {
        var sprint = target.DistanceToSelf > profile.MeleeReach + PursuitSprintGap;
        return new EngageChoice(target.Position, profile.MeleeReach, Pursue: true, sprint, "chase", Posture.Push);
    }

    private EngageChoice EngageHold(Vector3 focal)
        => new(focal, profile.MeleeHoldRange, Pursue: false, Sprint: false, "hold", Posture.Hold);

    private MovePlan FallBack(PvpSnapshot snapshot, Vector3 safeAnchor, Posture posture, string reason)
    {
        var anchorReachable = Reachable(safeAnchor);
        var haven = anchorReachable ? safeAnchor : snapshot.AllyCluster?.Centroid ?? snapshot.Self;
        var threat = NearestEnemyPos(snapshot) ?? snapshot.EnemyCentroid;
        if (threat is not { } threatPosition || VectorMath.FlatDirection(snapshot.Self - threatPosition) is not { } direction)
        {
            return RetreatTo(haven, haven, posture, reason);
        }

        // A badly hurt bot needs distance from the fight, so only a regroup is drawn to the team instead of the haven.
        var pull = haven;
        if (snapshot.AllyCluster?.Centroid is { } clusterCentroid)
        {
            var alliesBehindEnemies = VectorMath.FlatDirection(clusterCentroid - snapshot.Self) is { } toAllies
                && Vector3.Dot(toAllies, direction) <= AllyBlendMinDot;
            if (alliesBehindEnemies)
            {
                if (anchorReachable)
                {
                    return RetreatTo(safeAnchor, safeAnchor, posture, reason);
                }
                pull = snapshot.Self + direction * profile.KiteDistance;
            }
            else if (posture != Posture.Retreat)
            {
                pull = clusterCentroid;
            }
        }

        if (posture == Posture.Regroup && SafeAt(snapshot, pull))
        {
            return HoldHere(snapshot, posture, reason);
        }

        var kiteDestination = PickEscapePoint(snapshot, profile.KiteDistance, pull)
            ?? AwayFromEnemyBase(snapshot.Self + direction * profile.KiteDistance, snapshot.Self);
        return RetreatTo(kiteDestination, anchorReachable ? safeAnchor : kiteDestination, posture, reason);
    }

    private static MovePlan RetreatTo(Vector3 destination, Vector3 fallback, Posture posture, string reason)
        => new(Kind: MoveKind.Retreat, Destination: destination, Fallback: fallback,
            StopRange: RetreatStopRange, Sprint: true, Reason: reason, Pursue: false, Posture: posture);

    // Every escape candidate is a fixed step away, so a bot that is already safe would shuttle back and forth.
    private bool SafeAt(PvpSnapshot snapshot, Vector3 pull)
        => VectorMath.HorizontalDistance(snapshot.Self, pull) <= SettledPullYalms
            && snapshot.NearestEnemyDistance > MathF.Max(profile.ThreatRadius, AttackRangeYalms);

    private static MovePlan HoldHere(PvpSnapshot snapshot, Posture posture, string reason)
        => new(Kind: MoveKind.Hold, Destination: snapshot.Self, Fallback: snapshot.Self,
            StopRange: RetreatStopRange, Sprint: false, Reason: reason, Pursue: false, Posture: posture);

    private MovePlan Reposition(PvpSnapshot snapshot, bool sprint, string reason)
    {
        var pull = snapshot.AllyCluster?.Centroid ?? snapshot.Self;
        if (SafeAt(snapshot, pull))
        {
            return HoldHere(snapshot, Posture.Reposition, reason);
        }

        var destination = PickEscapePoint(snapshot, profile.RepositionDistance, pull)
            ?? AwayFromEnemyBase(pull, snapshot.Self);
        destination = ClampCohesion(destination, CohesionCenter(snapshot), profile.CohesionRadius);
        return new MovePlan(Kind: MoveKind.Retreat, Destination: destination, Fallback: destination,
            StopRange: RepositionStopRange, Sprint: sprint, Reason: reason, Pursue: false, Posture: Posture.Reposition);
    }

    private Vector3? PickEscapePoint(PvpSnapshot snapshot, float distance, Vector3 pull)
    {
        var losReference = NearestFocuserPos(snapshot) ?? NearestEnemyPos(snapshot);
        Vector3? best = null;
        var bestScore = float.MinValue;
        for (var candidateIndex = 0; candidateIndex < EscapeCandidateCount; candidateIndex++)
        {
            var angle = candidateIndex * (MathF.Tau / EscapeCandidateCount);
            var candidate = snapshot.Self + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * distance;
            if (TooCloseToEnemyBase(candidate) || !Reachable(candidate))
            {
                continue;
            }
            var score = ScoreEscape(snapshot, candidate, pull, losReference);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private float ScoreEscape(PvpSnapshot snapshot, Vector3 candidate, Vector3 pull, Vector3? losReference)
    {
        var score = -Vector3.Distance(candidate, pull) * EscapeAnchorWeight;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            var weight = 1f
                + (enemy.TargetId == snapshot.SelfId ? ThreatFocuserBump : 0f)
                + (enemy.IsMelee ? ThreatMeleeBump : 0f);
            score -= weight * EscapeThreatScale / MathF.Max(MinThreatDistance, Vector3.Distance(candidate, enemy.Position));
        }
        if (losReference is { } focuser && !CanSee(focuser, candidate))
        {
            score += EscapeLosBreakBonus;
        }
        return score;
    }

    private bool TooCloseToEnemyBase(Vector3 point)
        => enemyBase is { } basePosition && Vector3.Distance(point, basePosition) < EnemyBaseAvoidRadius;

    private MovePlan Stage(PvpSnapshot s, Vector3 focal, string reason)
    {
        var team = s.AllyCluster?.Centroid;
        var anchor = team ?? s.Self;
        var dest = anchor;

        // With no team to stage on we hold where we are: leading or fidgeting from ourselves creeps forward every tick.
        if (team is not null)
        {
            if (VectorMath.FlatDirection(focal - anchor) is { } toPoint)
                dest = anchor + toPoint * MathF.Min(StageLead, VectorMath.HorizontalDistance(anchor, focal));
            dest = ClampCohesion(Fidget(dest), team, profile.CohesionRadius);
        }

        // Applied after cohesion, which would otherwise pull the spot back into threat range.
        var standoff = MathF.Max(profile.StageStandoff, profile.ThreatRadius + StageThreatMarginYalms);
        if (NearestEnemyTo(s.Enemies, dest) is { } enemy && VectorMath.HorizontalDistance(dest, enemy) < standoff)
        {
            dest = (enemy + StandoffDirection(dest - enemy, enemy, s.Self) * standoff) with { Y = dest.Y };
        }

        dest = AwayFromEnemyBase(dest, s.Self);
        return new MovePlan(MoveKind.Hold, dest, anchor, StageStopRange, false, reason, false, Posture.Stage);
    }

    private PvpActor? ChooseTarget(PvpSnapshot snapshot, Vector3 focal)
    {
        if (Targeting == TargetingMode.LowestHp)
        {
            var lowest = TargetScoring.LowestHp(snapshot, AttackRangeYalms, CanSee);
            lastTargetId = lowest?.Id ?? 0;
            return lowest;
        }

        var pool = TargetPool(snapshot, focal);
        var best = pool.Count > 0
            ? TargetScoring.BestOf(snapshot, pool, profile.EngageRadius, lastTargetId, CanSee)
            : TargetScoring.Best(snapshot, profile.EngageRadius, lastTargetId, CanSee);
        lastTargetId = best?.Id ?? 0;
        return best;
    }

    // Enemies near us that are either fighting over the focal point or close enough to hit us back: distance to the
    // point alone ignores an attacker at our side whenever someone else stands on it.
    private List<PvpActor> TargetPool(PvpSnapshot snapshot, Vector3 focal)
    {
        var attackBand = snapshot.PrefersBackline ? AttackRangeYalms : profile.MeleeReach + PursuitSprintGap;
        var anyInAttackRange = false;
        targetPool.Clear();
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (!enemy.CanAttack || enemy.DistanceToSelf > profile.EngageRadius
                || (enemy.DistanceToSelf > attackBand && Vector3.Distance(enemy.Position, focal) > profile.LeashRadius))
            {
                continue;
            }

            targetPool.Add(enemy);
            anyInAttackRange |= enemy.DistanceToSelf <= AttackRangeYalms;
        }
        if (anyInAttackRange)
        {
            targetPool.RemoveAll(static enemy => enemy.DistanceToSelf > AttackRangeYalms);
        }
        return targetPool;
    }

    private Vector3 BacklineOnTarget(PvpSnapshot s, PvpActor target)
    {
        var line = (s.AllyCluster?.Centroid ?? s.Self) - target.Position;
        return target.Position + StandoffDirection(line, target.Position, s.Self) * profile.RangedBand;
    }

    private Vector3 BacklineHold(PvpSnapshot s, Vector3 focal, PvpActor? target)
    {
        // Only the enemies contesting the point shape the station; a straggler far off would drag the average.
        var sum = Vector3.Zero;
        var count = 0;
        for (var enemyIndex = 0; enemyIndex < s.Enemies.Count; enemyIndex++)
        {
            var position = s.Enemies[enemyIndex].Position;
            if (Vector3.Distance(position, focal) <= profile.EngageRadius)
            {
                sum += position;
                count++;
            }
        }

        var station = count > 0
            ? focal + StandoffDirection(focal - sum / count, focal, s.Self) * profile.RangedStandoff
            : focal;

        // Nothing is targeted while every enemy is out of reach, so fall back to the one nearest the point.
        var aim = target?.Position ?? (count > 0 ? NearestEnemyTo(s.Enemies, focal) : null);
        if (aim is { } aimed && VectorMath.HorizontalDistance(station, aimed) > HoldTargetRangeYalms
            && VectorMath.FlatDirection(station - aimed) is { } fromAim)
        {
            station = (aimed + fromAim * HoldTargetRangeYalms) with { Y = station.Y };
        }
        return station;
    }

    // A line pointing to the other side is mirrored back to ours, and a short one fades into our side: no threshold
    // for the enemies to shuffle across and throw the station around.
    private Vector3 StandoffDirection(Vector3 line, Vector3 reference, Vector3 self)
    {
        var ownSide = OwnSide(reference, self);
        line.Y = 0f;
        var back = MathF.Min(0f, Vector3.Dot(line, ownSide));
        return VectorMath.FlatDirection(line + ownSide * (MinStandoffLineYalms - 2f * back)) ?? ownSide;
    }

    // Our side of a point: away from the enemy base when it is known, else toward where we already stand.
    private Vector3 OwnSide(Vector3 reference, Vector3 self)
        => (enemyBase is { } basePosition ? VectorMath.FlatDirection(reference - basePosition) : null)
            ?? VectorMath.FlatDirection(self - reference)
            ?? Vector3.UnitX;

    private Vector3 AwayFromEnemyBase(Vector3 dest, Vector3 self)
    {
        if (enemyBase is not { } basePosition || VectorMath.HorizontalDistance(dest, basePosition) >= EnemyBaseAvoidRadius)
            return dest;
        if ((VectorMath.FlatDirection(dest - basePosition) ?? VectorMath.FlatDirection(self - basePosition)) is not { } away)
            return dest;
        return (basePosition + away * EnemyBaseAvoidRadius) with { Y = dest.Y };
    }

    private static Vector3 ClampCohesion(Vector3 dest, Vector3? center, float radius)
    {
        if (center is not { } c || VectorMath.HorizontalDistance(dest, c) <= radius) return dest;
        return VectorMath.FlatDirection(dest - c) is { } outward ? c + outward * radius : dest;
    }

    private static Vector3? NearestEnemyTo(IReadOnlyList<PvpActor> enemies, Vector3 point)
    {
        Vector3? nearest = null;
        var bestDistance = float.MaxValue;
        for (var enemyIndex = 0; enemyIndex < enemies.Count; enemyIndex++)
        {
            var distance = Vector3.Distance(enemies[enemyIndex].Position, point);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                nearest = enemies[enemyIndex].Position;
            }
        }
        return nearest;
    }

    private static Vector3? NearestEnemyPos(PvpSnapshot snapshot) => snapshot.NearestEnemy?.Position;

    private static Vector3? NearestFocuserPos(PvpSnapshot snapshot)
    {
        PvpActor? best = null;
        for (var enemyIndex = 0; enemyIndex < snapshot.Enemies.Count; enemyIndex++)
        {
            var enemy = snapshot.Enemies[enemyIndex];
            if (enemy.TargetId == snapshot.SelfId && (best is null || enemy.DistanceToSelf < best.Value.DistanceToSelf))
            {
                best = enemy;
            }
        }
        return best?.Position;
    }
}
