using AutoPvpSeriesGrind.Core.Combat;
using AutoPvpSeriesGrind.Core.Humanize;
using AutoPvpSeriesGrind.Core.Util;
using System.Numerics;
using Xunit;

namespace AutoPvpSeriesGrind.Tests;

public sealed class RouteShaperTests
{
    private const float Radius = 3f;

    private static PvpStructure Ice(ulong id, float x) => new(id, new Vector3(x, 0, 0), Radius, 1, 0);

    private static List<Vector3> Skirt(Vector3 end, params PvpStructure[] structures)
    {
        List<Vector3> waypoints = [Vector3.Zero, end];
        RouteShaper.SkirtStructures(waypoints, structures, static point => point);
        return waypoints;
    }

    private static void AssertClear(List<Vector3> waypoints, params PvpStructure[] structures)
    {
        for (var segmentIndex = 0; segmentIndex < waypoints.Count - 1; segmentIndex++)
        {
            foreach (var structure in structures)
            {
                var closest = RouteShaper.ClosestOnSegment(waypoints[segmentIndex], waypoints[segmentIndex + 1], structure.Position);
                Assert.True(VectorMath.HorizontalDistance(closest, structure.Position) >= structure.Radius,
                    $"leg {segmentIndex} from {waypoints[segmentIndex]} to {waypoints[segmentIndex + 1]} crosses {structure.Position}");
            }
        }
    }

    [Fact]
    public void LegLeadingToADetourAlsoSkirtsTheNearerStructure()
    {
        var end = new Vector3(45, 0, 0);
        PvpStructure[] structures = [Ice(1, 30), Ice(2, 15)];
        var waypoints = Skirt(end, structures);

        Assert.Equal(end, waypoints[^1]);
        AssertClear(waypoints, structures);
    }

    [Fact]
    public void TwoCloseStructuresAreBothSkirtedWhenLegsThroughThemAreNotWalkable()
    {
        var end = new Vector3(45, 0, 0);
        PvpStructure[] structures = [Ice(1, 30), Ice(2, 15)];
        List<Vector3> waypoints = [Vector3.Zero, end];
        RouteShaper.SkirtStructures(waypoints, structures, static point => point,
            (from, to) => structures.All(structure =>
                VectorMath.HorizontalDistance(RouteShaper.ClosestOnSegment(from, to, structure.Position), structure.Position)
                >= structure.Radius));

        Assert.Equal(end, waypoints[^1]);
        AssertClear(waypoints, structures);
    }

    [Fact]
    public void UncheckedDetourLegIsDroppedWhenTheSecondStructureCannotBeSkirted()
    {
        var end = new Vector3(45, 0, 0);
        PvpStructure[] structures = [new(1, new Vector3(30, 0, -4), Radius, 1, 0), new(2, new Vector3(15, 0, 4), Radius, 1, 0)];
        List<Vector3> waypoints = [Vector3.Zero, end];
        RouteShaper.SkirtStructures(waypoints, structures,
            static Vector3? (point) => point.Z < 0f ? null : point,
            static (from, to) => from != Vector3.Zero || to.Z <= 1f);

        Assert.Equal(new[] { Vector3.Zero, end }, waypoints);
    }

    [Fact]
    public void StationJustBehindAStructureIsNotReachedThroughIt()
    {
        var end = new Vector3(20 + Radius + 1.2f, 0, 0);
        var structure = Ice(1, 20);
        var waypoints = Skirt(end, structure);

        Assert.Equal(end, waypoints[^1]);
        AssertClear(waypoints, structure);
    }
}
