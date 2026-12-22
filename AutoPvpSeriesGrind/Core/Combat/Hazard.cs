using System.Numerics;

namespace AutoPvpSeriesGrind.Core.Combat;

internal enum HazardShape : byte
{
    Circle,
    Cone,
    Line,
}

internal readonly record struct Hazard(HazardShape Shape, Vector3 Origin, Vector3 Direction, float Length, float HalfWidth, string Source)
{
    private const float ConeHalfAngleRadians = MathF.PI / 3f;
    private const float MinVectorSq = 0.0001f;

    public bool Contains(Vector3 point, float margin)
    {
        var offset = Flat(point - Origin);
        switch (Shape)
        {
            case HazardShape.Circle:
                return offset.LengthSquared() <= Square(Length + margin);
            case HazardShape.Cone:
                var distance = offset.Length();
                if (distance > Length + margin)
                {
                    return false;
                }
                return distance * distance <= MinVectorSq || Vector3.Dot(offset / distance, Direction) >= MathF.Cos(ConeHalfAngleRadians);
            default:
                var along = Vector3.Dot(offset, Direction);
                if (along < -margin || along > Length + margin)
                {
                    return false;
                }
                return (offset - Direction * along).LengthSquared() <= Square(HalfWidth + margin);
        }
    }

    public Vector3 ExitPoint(Vector3 point, Vector3 preferTowards, float clearance)
    {
        var offset = Flat(point - Origin);
        if (Shape == HazardShape.Circle)
        {
            var away = offset.LengthSquared() > MinVectorSq ? Vector3.Normalize(offset) : FallbackDirection(Flat(preferTowards - Origin));
            return WithHeight(Origin + away * (Length + clearance), point.Y);
        }

        var along = Vector3.Dot(offset, Direction);
        var perpendicular = offset - Direction * along;
        var perpendicularDistance = perpendicular.Length();
        var side = perpendicularDistance * perpendicularDistance > MinVectorSq
            ? perpendicular / perpendicularDistance
            : SideToward(Flat(preferTowards - point));
        var limit = Shape == HazardShape.Line ? HalfWidth : MathF.Max(0f, along) * MathF.Tan(ConeHalfAngleRadians);
        return WithHeight(point + side * (limit + clearance - perpendicularDistance), point.Y);
    }

    private Vector3 SideToward(Vector3 preference)
    {
        var left = new Vector3(-Direction.Z, 0f, Direction.X);
        return Vector3.Dot(left, preference) >= 0f ? left : -left;
    }

    private static Vector3 FallbackDirection(Vector3 preference)
        => preference.LengthSquared() > MinVectorSq ? Vector3.Normalize(preference) : Vector3.UnitX;

    private static Vector3 Flat(Vector3 vector) => vector with { Y = 0f };

    private static Vector3 WithHeight(Vector3 vector, float height) => vector with { Y = height };

    private static float Square(float value) => value * value;
}

internal static class HazardAvoidance
{
    private const float MarginYalms = 1.5f;
    private const float ClearanceYalms = 3f;
    private const int RingCandidates = 16;
    private const float PreferenceWeight = 0.5f;
    private const float DodgeStopRange = 1.5f;
    private const float MinWaypointYalms = 4.5f;
    private static readonly float[] RingDistances = [6f, 10f, 15f, 22f];

    public static MovePlan Apply(PvpSnapshot snapshot, in MovePlan plan, Func<Vector3, bool>? reachable = null)
    {
        if (TryDodge(snapshot, plan.Destination, out var exit, out var standingIn, reachable))
        {
            return new MovePlan(MoveKind.Retreat, exit, exit, DodgeStopRange, Sprint: true, $"dodge {standingIn.Source}",
                Pursue: false, Posture.Reposition, plan.TargetId);
        }

        var destination = KeepClear(snapshot, plan.Destination, reachable, out var skirted);
        if (skirted is { } hazard)
        {
            return plan with { Destination = destination, Fallback = destination, Reason = $"{plan.Reason}, skirting {hazard.Source}" };
        }
        if (TryDetour(snapshot, plan.Destination, reachable, out var waypoint, out var crossed))
        {
            // A travel stop range could end the walk short of the waypoint, with the line still crossing the zone.
            return plan with { Destination = waypoint, StopRange = MathF.Min(plan.StopRange, DodgeStopRange), Reason = $"{plan.Reason}, around {crossed.Source}" };
        }
        return plan;
    }

    public static bool TryDodge(PvpSnapshot snapshot, Vector3 preferTowards, out Vector3 exit, out Hazard hazard, Func<Vector3, bool>? reachable = null)
    {
        if (!snapshot.InHazard(snapshot.Self, MarginYalms, out hazard))
        {
            exit = default;
            return false;
        }

        exit = SafestPointAround(snapshot, snapshot.Self, preferTowards, reachable) ?? hazard.ExitPoint(snapshot.Self, preferTowards, ClearanceYalms);
        return true;
    }

    private static Vector3 KeepClear(PvpSnapshot snapshot, Vector3 destination, Func<Vector3, bool>? reachable, out Hazard? skirted)
    {
        if (!snapshot.InHazard(destination, MarginYalms, out var hazard))
        {
            skirted = null;
            return destination;
        }

        skirted = hazard;
        return SafestPointAround(snapshot, destination, snapshot.Self, reachable) ?? hazard.ExitPoint(destination, snapshot.Self, ClearanceYalms);
    }

    // Both ends are clear, but walking a line through a zone only gets us dodged out and sent down the same line again.
    private static bool TryDetour(PvpSnapshot snapshot, Vector3 destination, Func<Vector3, bool>? reachable, out Vector3 waypoint, out Hazard crossed)
    {
        waypoint = default;
        crossed = default;
        var segment = destination - snapshot.Self;
        segment.Y = 0f;
        var lengthSquared = segment.LengthSquared();
        if (lengthSquared <= 0f)
        {
            return false;
        }

        var crossedAt = float.MaxValue;
        for (var hazardIndex = 0; hazardIndex < snapshot.Hazards.Count; hazardIndex++)
        {
            var hazard = snapshot.Hazards[hazardIndex];
            if (hazard.Shape != HazardShape.Circle)
            {
                continue;
            }

            if (LegEnters(hazard, snapshot.Self, destination, out var along) && along < crossedAt)
            {
                crossedAt = along;
                crossed = hazard;
            }
        }

        if (crossedAt > 1f)
        {
            return false;
        }

        // A line through the dead centre has no nearer side, so step off square to it.
        var besideLine = crossed.Origin + new Vector3(-segment.Z, 0f, segment.X);
        waypoint = crossed.ExitPoint(Vector3.Lerp(snapshot.Self, destination, crossedAt), besideLine, ClearanceYalms);
        // The executor counts a nearby waypoint as already reached, and a leg that clips the zone only gets us dodged out.
        if (((waypoint - snapshot.Self) with { Y = 0f }).Length() < MinWaypointYalms || LegEnters(crossed, snapshot.Self, waypoint, out _))
        {
            waypoint = StepAround(crossed, snapshot.Self, waypoint);
        }
        return !snapshot.InHazard(waypoint, MarginYalms, out _) && (reachable is null || reachable(waypoint));
    }

    private static bool LegEnters(in Hazard circle, Vector3 from, Vector3 to, out float closestAlong)
    {
        var leg = (to - from) with { Y = 0f };
        closestAlong = Math.Clamp(Vector3.Dot(circle.Origin - from, leg) / leg.LengthSquared(), 0f, 1f);
        return circle.Contains(Vector3.Lerp(from, to, closestAlong), MarginYalms);
    }

    // Never heads inward, so the leg stays as far from the zone as we already are.
    private static Vector3 StepAround(in Hazard circle, Vector3 self, Vector3 towards)
    {
        var outward = (self - circle.Origin) with { Y = 0f };
        var distance = outward.Length();
        var radial = outward / distance;
        var tangent = new Vector3(-radial.Z, 0f, radial.X);
        if (Vector3.Dot(tangent, towards - circle.Origin) < 0f)
        {
            tangent = -tangent;
        }
        var ring = circle.Length + ClearanceYalms;
        var point = circle.Origin + radial * MathF.Max(distance, ring) + tangent * ring;
        return point with { Y = towards.Y };
    }

    private static Vector3? SafestPointAround(PvpSnapshot snapshot, Vector3 center, Vector3 preferTowards, Func<Vector3, bool>? reachable)
    {
        for (var ringIndex = 0; ringIndex < RingDistances.Length; ringIndex++)
        {
            var distance = RingDistances[ringIndex];
            Vector3? best = null;
            var bestScore = float.MaxValue;
            for (var candidateIndex = 0; candidateIndex < RingCandidates; candidateIndex++)
            {
                var angle = candidateIndex * (MathF.Tau / RingCandidates);
                var candidate = center + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * distance;
                if (snapshot.InHazard(candidate, MarginYalms, out _))
                {
                    continue;
                }

                var score = distance + Vector3.Distance(candidate, preferTowards) * PreferenceWeight;
                if (score < bestScore && (reachable is null || reachable(candidate)))
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            if (best is not null)
            {
                return best;
            }
        }

        return null;
    }
}
