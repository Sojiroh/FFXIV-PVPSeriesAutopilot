using AutoPvpSeriesGrind.Core.Combat;
using AutoPvpSeriesGrind.Core.Util;
using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Humanize;

internal sealed class RoutePlanner
{
    private const float MinTripYalms = 28f;
    private const float NewTripYalms = 12f;
    private const float ViaReachedYalms = 5f;
    private const float MinAlong = 0.35f;
    private const float MaxAlong = 0.65f;
    private const float MinLateralYalms = 4f;
    private const float MaxLateralYalms = 12f;
    private const float MaxLateralShare = 0.3f;
    private const double BaseViaChance = 0.3;
    private const double WanderViaChance = 0.6;
    private const float MaxDetourRatio = 1.6f;
    private const float DetourAllowanceYalms = 10f;

    private Vector3? tripDestination;
    private Vector3? via;

    public void Reset()
    {
        tripDestination = null;
        via = null;
    }

    public void Abandon() => via = null;

    public Vector3? Via(Vector3 self, Vector3 destination, in Persona persona, Func<Vector3, Vector3?> snap, out bool newTrip)
    {
        newTrip = tripDestination is not { } trip || Vector3.Distance(trip, destination) > NewTripYalms;
        if (newTrip)
        {
            tripDestination = destination;
            via ??= Pick(self, destination, in persona, snap);
        }

        if (via is { } point
            && (VectorMath.HorizontalDistance(self, point) <= ViaReachedYalms
                || VectorMath.HorizontalDistance(self, destination) <= VectorMath.HorizontalDistance(point, destination)))
        {
            via = null;
        }
        return via;
    }

    public static bool IsDetourTooLong(Vector3 self, Vector3 destination, float routeLength)
        => routeLength > VectorMath.HorizontalDistance(self, destination) * MaxDetourRatio + DetourAllowanceYalms;

    private static Vector3? Pick(Vector3 self, Vector3 destination, in Persona persona, Func<Vector3, Vector3?> snap)
    {
        if (persona.RouteWander <= 0f)
        {
            return null;
        }

        var trip = VectorMath.HorizontalDistance(self, destination);
        if (trip < MinTripYalms || !HumanTiming.Maybe(BaseViaChance + WanderViaChance * persona.RouteWander))
        {
            return null;
        }
        if (VectorMath.FlatDirection(destination - self) is not { } forward)
        {
            return null;
        }

        var random = HumanTiming.SharedRandom;
        var along = MinAlong + (float)random.NextDouble() * (MaxAlong - MinAlong);
        var lateral = MathF.Min((MinLateralYalms + (float)random.NextDouble() * (MaxLateralYalms - MinLateralYalms)) * persona.RouteWander,
            trip * MaxLateralShare);
        var side = HumanTiming.Maybe(0.5) ? 1f : -1f;
        return snap(Vector3.Lerp(self, destination, along) + VectorMath.RightOf(forward) * (lateral * side));
    }
}

internal static class RouteShaper
{
    private const float StructureClearanceYalms = 1.5f;
    private const float StructureDetourExtraYalms = 1f;
    private const int MaxStructureDetours = 4;
    private const float MinTurnCosine = 0.94f;
    private const float SnapToleranceYalms = 0.3f;
    private const float MaxCornerHeightShiftYalms = 0.5f;
    private const float DepthSlackYalms = 0.05f;
    private const float MinVectorSq = 0.0001f;

    public static void SkirtStructures(List<Vector3> waypoints, IReadOnlyList<PvpStructure> structures, Func<Vector3, Vector3?> snap,
        Func<Vector3, Vector3, bool>? walkable = null)
    {
        if (structures.Count == 0)
        {
            return;
        }

        Span<Vector3> detours = stackalloc Vector3[MaxStructureDetours];
        var inserted = 0;
        for (var segmentIndex = 0; segmentIndex < waypoints.Count - 1 && inserted < MaxStructureDetours; segmentIndex++)
        {
            if (DetourAround(waypoints[segmentIndex], waypoints[segmentIndex + 1], structures, snap, walkable) is not { } detour)
            {
                continue;
            }
            waypoints.Insert(segmentIndex + 1, detour);
            detours[inserted++] = detour;
            // The leg up to the detour can still clip a nearer structure, so look at it again.
            segmentIndex--;
        }
        DropBlockedDetours(waypoints, detours[..inserted], walkable);
    }

    // A leg into another structure skips the walkable check on the promise of its own detour, which may never come.
    private static void DropBlockedDetours(List<Vector3> waypoints, ReadOnlySpan<Vector3> detours,
        Func<Vector3, Vector3, bool>? walkable)
    {
        for (var pointIndex = 1; pointIndex < waypoints.Count - 1; pointIndex++)
        {
            if (!detours.Contains(waypoints[pointIndex])
                || LegsWalkable(walkable, waypoints[pointIndex - 1], waypoints[pointIndex], waypoints[pointIndex + 1]))
            {
                continue;
            }
            waypoints.RemoveAt(pointIndex);
            // Removing it joins two legs, so the point before has to be checked again.
            pointIndex = Math.Max(0, pointIndex - 2);
        }
    }

    public static void RoundCorners(List<Vector3> waypoints, float rounding, Func<Vector3, Vector3?> snap,
        Func<Vector3, Vector3, bool>? walkable = null)
    {
        if (rounding <= 0f)
        {
            return;
        }

        for (var cornerIndex = 1; cornerIndex < waypoints.Count - 1; cornerIndex++)
        {
            var corner = waypoints[cornerIndex];
            if (VectorMath.FlatDirection(corner - waypoints[cornerIndex - 1]) is not { } incoming
                || VectorMath.FlatDirection(waypoints[cornerIndex + 1] - corner) is not { } outgoing)
            {
                continue;
            }

            var cosine = Vector3.Dot(incoming, outgoing);
            if (cosine > MinTurnCosine || VectorMath.FlatDirection(incoming - outgoing) is not { } outward)
            {
                continue;
            }

            var candidate = corner + outward * (rounding * MathF.Min(1f, 1f - cosine));
            if (snap(candidate) is not { } snapped
                || VectorMath.HorizontalDistance(snapped, candidate) > SnapToleranceYalms
                || MathF.Abs(snapped.Y - corner.Y) > MaxCornerHeightShiftYalms
                || !LegsWalkable(walkable, waypoints[cornerIndex - 1], snapped, waypoints[cornerIndex + 1]))
            {
                continue;
            }
            waypoints[cornerIndex] = snapped;
        }
    }

    private static Vector3? DetourAround(Vector3 start, Vector3 end, IReadOnlyList<PvpStructure> structures, Func<Vector3, Vector3?> snap,
        Func<Vector3, Vector3, bool>? walkable)
    {
        for (var structureIndex = 0; structureIndex < structures.Count; structureIndex++)
        {
            var structure = structures[structureIndex];
            if (!Intrudes(start, end, structure, out var closest, out var offset))
            {
                continue;
            }

            var clearance = structure.Radius + StructureClearanceYalms;
            var distance = offset.Length();
            var side = distance * distance > MinVectorSq
                ? offset / distance
                : VectorMath.RightOf(VectorMath.FlatDirection(end - start) ?? Vector3.UnitX);
            if (snap((structure.Position + side * (clearance + StructureDetourExtraYalms)) with { Y = closest.Y }) is not { } detour
                || VectorMath.HorizontalDistance(detour, structure.Position) < clearance
                || !IsDetourLegUsable(start, detour, structures, structureIndex, walkable)
                || !IsDetourLegUsable(detour, end, structures, structureIndex, walkable))
            {
                continue;
            }
            return detour;
        }
        return null;
    }

    private static bool Intrudes(Vector3 start, Vector3 end, PvpStructure structure, out Vector3 closest, out Vector3 offset)
    {
        closest = ClosestOnSegment(start, end, structure.Position);
        offset = closest - structure.Position;
        offset.Y = 0f;
        // A leg that gets no deeper than its own ends stays: no detour can move those.
        var endsDistance = MathF.Min(VectorMath.HorizontalDistance(start, structure.Position),
            VectorMath.HorizontalDistance(end, structure.Position));
        return offset.Length() < MathF.Min(structure.Radius + StructureClearanceYalms, endsDistance) - DepthSlackYalms;
    }

    private static bool IsDetourLegUsable(Vector3 start, Vector3 end, IReadOnlyList<PvpStructure> structures, int detouredIndex,
        Func<Vector3, Vector3, bool>? walkable)
    {
        if (walkable is null)
        {
            return true;
        }

        // A leg into another structure gets its own detour on a later pass; vetoing it here would leave both unskirted.
        for (var structureIndex = 0; structureIndex < structures.Count; structureIndex++)
        {
            if (structureIndex != detouredIndex && Intrudes(start, end, structures[structureIndex], out _, out _))
            {
                return true;
            }
        }
        return walkable(start, end);
    }

    private static bool LegsWalkable(Func<Vector3, Vector3, bool>? walkable, Vector3 before, Vector3 point, Vector3 after)
        => walkable is null || (walkable(before, point) && walkable(point, after));

    internal static Vector3 ClosestOnSegment(Vector3 start, Vector3 end, Vector3 point)
    {
        var segmentX = end.X - start.X;
        var segmentZ = end.Z - start.Z;
        var lengthSquared = segmentX * segmentX + segmentZ * segmentZ;
        if (lengthSquared <= MinVectorSq)
        {
            return start;
        }

        var progress = ((point.X - start.X) * segmentX + (point.Z - start.Z) * segmentZ) / lengthSquared;
        return Vector3.Lerp(start, end, Math.Clamp(progress, 0f, 1f));
    }
}
