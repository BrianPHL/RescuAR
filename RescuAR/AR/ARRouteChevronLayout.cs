using System;
using System.Collections.Generic;
using System.Numerics;
using RescuAR.Navigation.Projection;

namespace RescuAR.AR;

public static class ARRouteChevronLayout
{
    public const int Capacity = 6;
    public const double SpacingMeters = 1.25;
    // Includes the projected stroke ends as well as the chevron centerline.
    private const double FootprintHalfLengthMeters = 0.31;
    private const double LeadMeters = FootprintHalfLengthMeters + 0.025;
    private const double GuideHalfLengthMeters = 0.35;
    private const float MinimumTurnDot = 0.95f;

    public readonly record struct Mark(ArHorizontalRoutePoint Center, Vector2 Direction,
        double EndProgress, float Scale);

    public static bool TryGetGuidePose(IReadOnlyList<ArHorizontalRoutePoint> points,
        ReadOnlySpan<Mark> marks, out Mark pose)
    {
        pose = default;
        if (marks.IsEmpty) return false;
        if (marks.Length == 1)
        {
            // A shortened registered span can still fit both cues. Keep the
            // figure on the same straight stretch and outside the mark.
            double markCenter = marks[0].Center.DistanceFromWindowStartMeters;
            double separation = LeadMeters + GuideHalfLengthMeters;
            return TryBuildMark(points, markCenter + separation, GuideHalfLengthMeters, out pose) ||
                TryBuildMark(points, markCenter - separation, GuideHalfLengthMeters, out pose);
        }
        // The first gap can straddle a bend. Use the earliest gap that can
        // hold the figure on a straight section of the qualified window.
        for (int i = 1; i < marks.Length; i++)
        {
            double start = marks[i - 1].Center.DistanceFromWindowStartMeters;
            double end = marks[i].Center.DistanceFromWindowStartMeters;
            if (TryBuildMark(points, (start + end) * 0.5, GuideHalfLengthMeters, out pose))
                return true;
        }
        return false;
    }

    /// <summary>Place marks on a fixed route-distance grid, inside the visible forward window.</summary>
    public static int Fill(IReadOnlyList<ArHorizontalRoutePoint> points, RouteVisualKind kind,
        double windowStartProgress, Span<Mark> target)
    {
        if (kind is not (RouteVisualKind.RouteWindow or RouteVisualKind.ApproachConnector) ||
            points.Count < 2 || target.IsEmpty ||
            (kind == RouteVisualKind.RouteWindow && !double.IsFinite(windowStartProgress)))
            return 0;

        for (int i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Z) ||
                !double.IsFinite(point.DistanceFromWindowStartMeters))
                return 0;
            if (i == 0) continue;
            var preceding = points[i - 1];
            double span = point.DistanceFromWindowStartMeters - preceding.DistanceFromWindowStartMeters;
            if (span < 0 || span == 0 && (point.X != preceding.X || point.Z != preceding.Z)) return 0;
        }

        double start = points[0].DistanceFromWindowStartMeters;
        double end = points[^1].DistanceFromWindowStartMeters;
        double routeOffset = kind == RouteVisualKind.RouteWindow ? windowStartProgress : 0;
        double first = start + LeadMeters;
        double limit = Math.Min(end - FootprintHalfLengthMeters, first + Capacity * SpacingMeters);
        double distance = Math.Ceiling((routeOffset + first) / SpacingMeters) * SpacingMeters - routeOffset;
        int count = 0;
        for (int slot = 0; slot <= Capacity && count < Math.Min(Capacity, target.Length) && distance <= limit;
             slot++, distance += SpacingMeters)
        {
            if (TryBuildMark(points, distance, FootprintHalfLengthMeters, out Mark mark))
                target[count++] = mark;
        }

        // Hold the final shorter mark against the mapped endpoint as the window start advances.
        if (count == 0 && end - start is >= 0.65 and <= LeadMeters + SpacingMeters + FootprintHalfLengthMeters)
        {
            if (TryBuildMark(points, end - FootprintHalfLengthMeters, 0.25, out Mark mark))
                target[count++] = mark;
        }
        return count;
    }

    private static bool TryBuildMark(IReadOnlyList<ArHorizontalRoutePoint> points, double distance,
        double halfLength, out Mark mark)
    {
        mark = default;
        if (!TrySample(points, distance - halfLength, out Vector2 before) ||
            !TrySample(points, distance, out Vector2 center) ||
            !TrySample(points, distance + halfLength, out Vector2 after))
            return false;

        Vector2 incoming = center - before;
        Vector2 outgoing = after - center;
        if (incoming.LengthSquared() < 0.0001f || outgoing.LengthSquared() < 0.0001f ||
            Vector2.Dot(Vector2.Normalize(incoming), Vector2.Normalize(outgoing)) < MinimumTurnDot)
            return false;

        // Reject a mark spanning an intervening kink, including S-shaped bends with matching ends.
        Vector2 direction = Vector2.Normalize(after - before);
        for (int i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point.DistanceFromWindowStartMeters <= distance - halfLength) continue;
            if (point.DistanceFromWindowStartMeters >= distance + halfLength) break;
            Vector2 delta = new(point.X - center.X, point.Z - center.Y);
            if (MathF.Abs(delta.X * direction.Y - delta.Y * direction.X) > 0.035f) return false;
        }

        float availableLength = MathF.Min(incoming.Length(), outgoing.Length());
        if (availableLength < 0.12f) return false;
        mark = new(new(center.X, center.Y, distance), direction, distance + halfLength,
            MathF.Min(availableLength, (float)halfLength) / (float)FootprintHalfLengthMeters);
        return true;
    }

    private static bool TrySample(IReadOnlyList<ArHorizontalRoutePoint> points, double distance,
        out Vector2 position)
    {
        position = default;
        if (distance < points[0].DistanceFromWindowStartMeters || distance > points[^1].DistanceFromWindowStartMeters)
            return false;
        for (int i = 1; i < points.Count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            double span = b.DistanceFromWindowStartMeters - a.DistanceFromWindowStartMeters;
            if (span <= 0.0001 || distance > b.DistanceFromWindowStartMeters) continue;
            float t = (float)((distance - a.DistanceFromWindowStartMeters) / span);
            position = Vector2.Lerp(new(a.X, a.Z), new(b.X, b.Z), t);
            return true;
        }
        return false;
    }
}
