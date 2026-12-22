using AutoPvpSeriesGrind.Core.Combat;
using System.Numerics;
using Xunit;

namespace AutoPvpSeriesGrind.Tests;

public sealed class HazardAvoidanceTests
{
    private const ulong TargetId = 7;

    private static readonly Hazard CircleAtOrigin = new(HazardShape.Circle, Vector3.Zero, Vector3.UnitZ, 5f, 0f, "Test Circle");

    private static PvpSnapshot Snapshot(Vector3 self, params Hazard[] hazards) => new()
    {
        Self = self, SelfRotation = 0, SelfId = 100, SelfHp = 1, SelfRole = PvpRole.Melee,
        Objective = null, CurrentTarget = null, Enemies = [], Allies = [],
        EnemyCentroid = null, FocusCount = 0, Hazards = hazards, Structures = [],
    };

    private static MovePlan HoldAt(Vector3 destination)
        => new(MoveKind.Hold, destination, destination, 2f, Sprint: false, "with the team", Pursue: false, Posture.Hold, TargetId);

    [Fact]
    public void StandingInATelegraphDodgesOutOfIt()
    {
        var snapshot = Snapshot(Vector3.Zero, CircleAtOrigin);
        var plan = HazardAvoidance.Apply(snapshot, HoldAt(new Vector3(1f, 0f, 0f)));

        Assert.Equal(MoveKind.Retreat, plan.Kind);
        Assert.Equal(Posture.Reposition, plan.Posture);
        Assert.True(plan.Sprint);
        Assert.Equal(TargetId, plan.TargetId);
        Assert.False(CircleAtOrigin.Contains(plan.Destination, 0f));
    }

    [Fact]
    public void DestinationInsideATelegraphIsMovedClear()
    {
        var snapshot = Snapshot(new Vector3(30f, 0f, 0f), CircleAtOrigin);
        var plan = HazardAvoidance.Apply(snapshot, HoldAt(new Vector3(2f, 0f, 0f)));

        Assert.Equal(MoveKind.Hold, plan.Kind);
        Assert.False(CircleAtOrigin.Contains(plan.Destination, 0f));
        Assert.Equal(plan.Destination, plan.Fallback);
        Assert.Contains("skirting Test Circle", plan.Reason);
    }

    [Fact]
    public void PathThroughAZoneGoesBesideItWithoutBecomingADodge()
    {
        var zone = new Hazard(HazardShape.Circle, Vector3.Zero, Vector3.UnitZ, 8f, 0f, "Test Zone");
        var self = new Vector3(-20f, 0f, 0f);
        var plan = HazardAvoidance.Apply(Snapshot(self, zone), HoldAt(new Vector3(20f, 0f, 0f)));

        for (var step = 0; step <= 100; step++)
        {
            Assert.False(zone.Contains(Vector3.Lerp(self, plan.Destination, step / 100f), 0f));
        }
        Assert.Equal(MoveKind.Hold, plan.Kind);
        Assert.Equal(Posture.Hold, plan.Posture);
    }

    [Fact]
    public void DetourWaypointIsNeverSoCloseThatItCountsAsReached()
    {
        var zone = new Hazard(HazardShape.Circle, Vector3.Zero, Vector3.UnitZ, 8f, 0f, "Test Zone");
        var self = new Vector3(9.12f, 0f, 2.86f);
        var destination = new Vector3(-5.5f, 0f, 24.79f);
        var plan = HazardAvoidance.Apply(Snapshot(self, zone), HoldAt(destination));

        Assert.True(plan.Destination == destination || Vector3.Distance(self, plan.Destination) >= 4.5f);
    }

    [Fact]
    public void DetourStartedCloseToAZoneStaysOutOfItsMargin()
    {
        var zone = new Hazard(HazardShape.Circle, Vector3.Zero, Vector3.UnitZ, 8f, 0f, "Test Zone");
        var self = new Vector3(-11f, 0f, 0f);
        var plan = HazardAvoidance.Apply(Snapshot(self, zone), HoldAt(new Vector3(20f, 0f, 0f)));

        for (var step = 0; step <= 100; step++)
        {
            Assert.False(zone.Contains(Vector3.Lerp(self, plan.Destination, step / 100f), 1.5f));
        }
        Assert.NotEqual(self, plan.Destination);
    }

    [Fact]
    public void DodgeSkipsExitsThatCannotBeReached()
    {
        var snapshot = Snapshot(Vector3.Zero, CircleAtOrigin);
        var dodged = HazardAvoidance.TryDodge(snapshot, new Vector3(20f, 0f, 0f), out var exit, out _, point => point.X <= 0f);

        Assert.True(dodged);
        Assert.True(exit.X <= 0f);
        Assert.False(CircleAtOrigin.Contains(exit, 0f));
    }

    [Fact]
    public void PlanWithoutHazardsIsUnchanged()
    {
        var original = HoldAt(new Vector3(2f, 0f, 0f));
        Assert.Equal(original, HazardAvoidance.Apply(Snapshot(new Vector3(30f, 0f, 0f)), original));
    }
}
