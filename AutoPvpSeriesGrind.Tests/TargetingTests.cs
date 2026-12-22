using AutoPvpSeriesGrind.Core.Combat;
using System.Numerics;
using Xunit;

namespace AutoPvpSeriesGrind.Tests;

public sealed class TargetingTests
{
    private static PvpActor Actor(ulong id, float x, float hp = 1, bool canAttack = true, bool guard = false,
        PvpRole role = PvpRole.Melee, ulong targetId = 0)
        => new(id, new Vector3(x, 0, 0), hp, role, guard, false, false, targetId, Math.Abs(x), canAttack);

    private static PvpSnapshot Snapshot(PvpActor[] enemies, PvpActor[]? allies = null, PvpActor[]? regroup = null,
        PvpRole selfRole = PvpRole.Melee) => new()
    {
        Self = Vector3.Zero, SelfRotation = 0, SelfId = 100, SelfHp = 1, SelfRole = selfRole,
        Objective = null, CurrentTarget = null, Enemies = enemies, Allies = allies ?? [], RegroupAllies = regroup,
        EnemyCentroid = null, FocusCount = 0, Hazards = [], Structures = [],
    };

    [Fact]
    public void ProtectedKillTargetDoesNotBeatAnAttackableTarget()
    {
        var snapshot = Snapshot([Actor(1, 1, .01f, false), Actor(2, 10, .8f)]);
        Assert.Equal(2UL, TargetScoring.Best(snapshot, 25, 1)?.Id);
        Assert.Equal(2UL, TargetScoring.LowestHp(snapshot, 25)?.Id);
    }

    [Fact]
    public void NoEligibleTargetDoesNotFallBackToProtectedOrOutOfRangeEnemy()
    {
        var snapshot = Snapshot([Actor(1, 1, .01f, false), Actor(2, 40)]);
        Assert.Null(TargetScoring.Best(snapshot, 25, 0));
        Assert.Null(TargetScoring.LowestHp(snapshot, 25));
    }

    [Fact]
    public void GuardIsASoftPreferenceSoGuardBreakingRemainsPossible()
    {
        var guarded = Actor(1, 1, .2f, guard: true);
        Assert.Equal(1UL, TargetScoring.LowestHp(Snapshot([guarded]), 25)?.Id);
        Assert.Equal(2UL, TargetScoring.LowestHp(Snapshot([guarded, Actor(2, 5, .8f)]), 25)?.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void OpenEnemyBeatsAGuardedOneDespiteEveryScoreBonus(int alliesOnGuarded)
    {
        var guarded = Actor(1, 10, .1f, guard: true, role: PvpRole.Healer);
        var allies = new PvpActor[alliesOnGuarded];
        for (var allyIndex = 0; allyIndex < allies.Length; allyIndex++)
        {
            allies[allyIndex] = Actor(10UL + (ulong)allyIndex, 2, targetId: guarded.Id);
        }

        Assert.Equal(2UL, TargetScoring.Best(Snapshot([guarded, Actor(2, 12)], allies), 25, guarded.Id)?.Id);
        Assert.Equal(1UL, TargetScoring.Best(Snapshot([guarded], allies), 25, guarded.Id)?.Id);
    }

    [Theory]
    [InlineData((int)PvpRole.Melee, 1UL)]
    [InlineData((int)PvpRole.Tank, 1UL)]
    [InlineData((int)PvpRole.Ranged, 2UL)]
    public void OnlyMeleeJobsPreferTheEnemyTheyCanReachOverABetterOneFarAway(int selfRole, ulong expected)
    {
        var snapshot = Snapshot([Actor(1, 3), Actor(2, 20, role: PvpRole.Healer)], selfRole: (PvpRole)selfRole);

        Assert.Equal(expected, TargetScoring.Best(snapshot, 25, 0)?.Id);
    }

    [Fact]
    public void HiddenEnemyIsOnlyAFallback()
    {
        var snapshot = Snapshot([Actor(1, 8), Actor(2, 10, .1f, role: PvpRole.Healer)]);

        Assert.Equal(1UL, TargetScoring.Best(snapshot, 25, 2, (_, to) => to.X != 10)?.Id);
        Assert.Equal(2UL, TargetScoring.Best(snapshot, 25, 0, (_, _) => false)?.Id);
    }

    [Fact]
    public void HiddenOpenEnemyStillBeatsAVisibleGuardedOne()
    {
        var snapshot = Snapshot([Actor(1, 8, guard: true), Actor(2, 10)]);

        Assert.Equal(2UL, TargetScoring.Best(snapshot, 25, 0, (_, to) => to.X == 8)?.Id);
    }

    [Fact]
    public void LowestHpModePrefersAVisibleEnemyOverALowerHiddenOne()
    {
        var snapshot = Snapshot([Actor(1, 8, .1f), Actor(2, 10, .8f)]);

        Assert.Equal(2UL, TargetScoring.LowestHp(snapshot, 25, (_, to) => to.X != 8)?.Id);
        Assert.Equal(1UL, TargetScoring.LowestHp(snapshot, 25, (_, _) => false)?.Id);
    }

    [Fact]
    public void RosterHintsGuideRegroupingWithoutInventingCombatAllies()
    {
        var snapshot = Snapshot([], [], [Actor(1, 80, canAttack: false), Actor(2, 85, canAttack: false), Actor(3, 90, canAttack: false)]);
        var picker = new CrowdPicker();
        picker.MarkBase(Vector3.Zero);
        var group = picker.Pick(snapshot, null, 10_000);
        Assert.NotNull(group);
        Assert.Equal(3, group.Value.Size);
        Assert.Equal(85f, group.Value.Centroid.X);
        Assert.Empty(snapshot.Allies);
        Assert.Equal(0, snapshot.AlliesWithin(100));
    }
}
