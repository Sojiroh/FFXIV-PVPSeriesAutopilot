using AutoPvpSeriesGrind.Core.Combat;
using System.Numerics;
using Xunit;

namespace AutoPvpSeriesGrind.Tests;

// The crystal sits at the origin; our side is +X.
public sealed class PvpBrainTests
{
    private static readonly Vector3 SafeAnchor = new(80, 0, 0);
    private static readonly Vector3 Crystal = Vector3.Zero;

    private static PvpActor Actor(ulong id, float x, float z = 0, float y = 0, float hp = 1)
        => new(id, new Vector3(x, y, z), hp, PvpRole.Melee, false, false, false, 0, 0);

    private static PvpSnapshot Snapshot(Vector3 self, PvpActor[] enemies, PvpActor[]? allies = null,
        PvpRole selfRole = PvpRole.Melee) => new()
    {
        Self = self, SelfRotation = 0, SelfId = 100, SelfHp = 1, SelfRole = selfRole,
        Objective = Crystal, CurrentTarget = null,
        Enemies = Measured(self, enemies), Allies = Measured(self, allies ?? []),
        EnemyCentroid = enemies.Aggregate(Vector3.Zero, (sum, enemy) => sum + enemy.Position) / enemies.Length,
        FocusCount = 0, Hazards = [], Structures = [],
    };

    private static PvpActor[] Measured(Vector3 self, PvpActor[] actors)
        => [.. actors.Select(actor => actor with { DistanceToSelf = Vector3.Distance(self, actor.Position) })];

    private static MovePlan Decide(PvpSnapshot snapshot, PvpStrategy strategy = PvpStrategy.Moderate, bool overtime = false)
        => new PvpBrain(strategy) { OwnsTargeting = true }.Decide(snapshot, SafeAnchor, overtime: overtime);

    private static PvpActor[] FourOnTheCrystal() => [Actor(1, 0), Actor(2, 1, 1), Actor(3, -1, 1), Actor(4, 0, -1)];

    [Fact]
    public void OutnumberedPointIsStagedBeforeWalkingIntoIt()
    {
        var plan = Decide(Snapshot(new Vector3(40, 0, 0), FourOnTheCrystal(), [Actor(10, 40, 1)]));

        Assert.Equal(Posture.Stage, plan.Posture);
    }

    [Fact]
    public void StagingWithoutATeamHoldsInsteadOfCreepingForward()
    {
        var self = new Vector3(40, 0, 0);

        var plan = Decide(Snapshot(self, FourOnTheCrystal()));

        Assert.Equal(Posture.Stage, plan.Posture);
        Assert.True(Vector3.Distance(plan.Destination, self) < 0.5f);
    }

    [Fact]
    public void StragglerFarAwayDoesNotParkTheStagingSpotBesideTheGroup()
    {
        PvpActor[] enemies = [Actor(1, 0), Actor(2, 1, 1), Actor(3, 0, -1), Actor(4, -90)];

        var plan = Decide(Snapshot(new Vector3(22, 0, 0), enemies, [Actor(10, 22, 1)]));

        Assert.Equal(Posture.Stage, plan.Posture);
        Assert.All(enemies, enemy => Assert.True(Vector3.Distance(plan.Destination, enemy.Position) >= 18f));
    }

    [Fact]
    public void OvertimeSendsAnOutnumberedBotOntoTheCrystal()
    {
        var plan = Decide(Snapshot(new Vector3(40, 0, 0), FourOnTheCrystal(), [Actor(10, 40, 1)]), overtime: true);

        Assert.True(Vector3.Distance(plan.Destination, Crystal) < 3.5f);
    }

    [Fact]
    public void RespawnedGroupDoesNotDragTheBotOffTheCrystal()
    {
        var plan = Decide(Snapshot(Crystal, [Actor(1, -10)], [Actor(10, 0, 3), Actor(11, 80), Actor(12, 80, 2)]));

        Assert.True(Vector3.Distance(plan.Destination, Crystal) < 15f);
    }

    [Fact]
    public void DistantPokeDoesNotPullARangedEscortOffTheCrystal()
    {
        var plan = Decide(Snapshot(new Vector3(1, 0, 0), [Actor(1, -23)], selfRole: PvpRole.Ranged));

        Assert.True(Vector3.Distance(plan.Destination, Crystal) < 3.5f);
    }

    [Fact]
    public void RangedHoldStationStaysInAttackRangeOfTheTarget()
    {
        var enemy = Actor(1, -10);

        var plan = Decide(Snapshot(new Vector3(11, 0, 0), [enemy], selfRole: PvpRole.Ranged), PvpStrategy.Defensive);

        Assert.Equal(1UL, plan.TargetId);
        Assert.True(Vector3.Distance(plan.Destination, enemy.Position) <= 25f);
    }

    [Fact]
    public void EnemiesShufflingOnTheCrystalDoNotSwingTheHoldStationAcrossIt()
    {
        var self = new Vector3(15, 0, 0);

        var near = Decide(Snapshot(self, [Actor(1, 0.5f)], selfRole: PvpRole.Ranged));
        var far = Decide(Snapshot(self, [Actor(1, -0.5f)], selfRole: PvpRole.Ranged));

        Assert.True(Vector3.Distance(near.Destination, far.Destination) < 2f);
    }

    [Fact]
    public void RaisedEnemiesDoNotSinkTheHoldStationBelowTheFloor()
    {
        var plan = Decide(Snapshot(new Vector3(8, 0, 0), [Actor(1, -8, y: 2.5f)], selfRole: PvpRole.Ranged));

        Assert.Equal(Posture.Hold, plan.Posture);
        Assert.InRange(plan.Destination.Y, -0.1f, 0.1f);
    }

    [Fact]
    public void NearlyDeadEnemyIsPushedEvenByACautiousProfile()
    {
        var plan = Decide(Snapshot(new Vector3(3, 0, 0), [Actor(1, 0, hp: 0.05f)]), PvpStrategy.Defensive);

        Assert.Equal(Posture.Push, plan.Posture);
    }

    [Fact]
    public void InvertedCustomSlidersStillRejoinAboveBothRetreatThresholds()
    {
        var profile = new CustomStrategyProfile
        {
            DisengageHpPercent = 50,
            PanicHpPercent = 60,
            ReengageHpPercent = 30,
        }.ToProfile();

        Assert.True(profile.ReengageHp > profile.DisengageHp);
        Assert.True(profile.ReengageHp > profile.PanicHp);
    }

    [Fact]
    public void PushIsKeptWhileAnAllysHealthFlickers()
    {
        var brain = new PvpBrain(PvpStrategy.Moderate) { OwnsTargeting = true };
        var self = new Vector3(15, 0, 0);

        foreach (var allyHp in (float[])[1f, 0.98f, 1f, 0.98f, 0.5f])
        {
            var plan = brain.Decide(Snapshot(self, [Actor(1, 0)], [Actor(10, 15, 2, hp: allyHp)]), SafeAnchor);

            Assert.Equal(Posture.Push, plan.Posture);
        }
    }

    [Fact]
    public void DyingDoesNotForgetWhichAlliesAreStillDown()
    {
        var brain = new PvpBrain(PvpStrategy.Moderate) { OwnsTargeting = true };
        var self = new Vector3(15, 0, 0);
        PvpActor[] allies = [Actor(10, 15, 2), Actor(11, 15, 4), Actor(12, 16, 2), Actor(13, 16, 4)];

        brain.Decide(Snapshot(self, [Actor(1, 0)], allies), SafeAnchor);
        brain.OnDeath();
        var plan = brain.Decide(Snapshot(self, [Actor(1, 0)], allies[..2]), SafeAnchor);

        Assert.Contains("2 down", plan.Reason);
    }

    [Fact]
    public void LoneBotShotFromInsideAttackRangeDoesNotStandStill()
    {
        var self = new Vector3(40, 0, 0);
        PvpActor Shooter(ulong id, float z) => Actor(id, 18, z) with { Role = PvpRole.Ranged, TargetId = 100 };

        var plan = Decide(Snapshot(self, [Shooter(1, 0), Shooter(2, 2), Shooter(3, -2)]));

        Assert.Equal(Posture.Reposition, plan.Posture);
        Assert.True(Vector3.Distance(plan.Destination, self) > 5f);
    }

    [Fact]
    public void UncontestedCrystalIsNotAbandonedForDistantEnemies()
    {
        var plan = Decide(Snapshot(Crystal, [Actor(1, -27), Actor(2, -27, 2)], [Actor(10, 60)]), PvpStrategy.Aggressive);

        Assert.NotEqual(Posture.Stage, plan.Posture);
    }

    [Fact]
    public void HealthyPairDoesNotBackOffFromNearlyDeadEnemies()
    {
        PvpActor[] enemies = [Actor(1, 0, hp: 0.3f), Actor(2, 0, 2, hp: 0.3f), Actor(3, 0, -2, hp: 0.3f)];

        var plan = Decide(Snapshot(new Vector3(12, 0, 0), enemies, [Actor(10, 12, 1)]));

        Assert.NotEqual(Posture.Stage, plan.Posture);
    }

    [Fact]
    public void EnemiesHoveringOnOurSideDoNotFlipTheHoldStationThroughThem()
    {
        var self = new Vector3(15, 0, 0);

        var inside = Decide(Snapshot(self, [Actor(1, 4.9f)], selfRole: PvpRole.Ranged));
        var outside = Decide(Snapshot(self, [Actor(1, 5.1f)], selfRole: PvpRole.Ranged));

        Assert.True(Vector3.Distance(inside.Destination, outside.Destination) < 2f);
    }

    [Theory]
    [InlineData(18.5f)] // exactly one of the group inside threat range
    [InlineData(20.5f)] // none inside
    public void StagingHoldsWhileTheGroupComesIntoThreatRange(float selfX)
    {
        var plan = Decide(Snapshot(new Vector3(selfX, 0, 0), FourOnTheCrystal(), [Actor(10, 0, 3), Actor(11, 1, 3)]));

        Assert.Equal(Posture.Stage, plan.Posture);
    }

    [Fact]
    public void EnemiesBesideTheCrystalShufflingDoNotJumpTheHoldStation()
    {
        var self = new Vector3(12, 0, 0);

        var toward = Decide(Snapshot(self, [Actor(1, 0.2f, 10)], selfRole: PvpRole.Ranged));
        var away = Decide(Snapshot(self, [Actor(1, -0.2f, 10)], selfRole: PvpRole.Ranged));

        Assert.True(Vector3.Distance(toward.Destination, away.Destination) < 3f);
    }

    [Fact]
    public void AttackerAtOurSideIsTargetedOverADistantEnemyOnTheCrystal()
    {
        var plan = Decide(Snapshot(new Vector3(40, 0, 0), [Actor(1, 0), Actor(2, 45)]));

        Assert.Equal(2UL, plan.TargetId);
    }

    [Fact]
    public void RepositioningStillNamesATargetToAttack()
    {
        PvpActor Shooter(ulong id, float z) => Actor(id, 18, z) with { Role = PvpRole.Ranged, TargetId = 100 };

        var plan = Decide(Snapshot(new Vector3(40, 0, 0), [Shooter(1, 0), Shooter(2, 2), Shooter(3, -2)]));

        Assert.Equal(Posture.Reposition, plan.Posture);
        Assert.NotEqual(0UL, plan.TargetId);
    }
}
