using System;
using System.Collections.Generic;
using RescuAR.AR;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Progress;

/// <summary>The direction of a verified shared road span for a user-relative cue.</summary>
public static class RouteCenterlineCuePolicy
{
    private const double MaximumLookaheadMeters = 5.0;
    private const double MaximumBearingChangeDegrees = 15.0;
    private const int MaximumLookaheadSegments = 8;

    public readonly record struct Cue(int SegmentIndex, double BearingDegrees, double AvailableMeters);

    public static bool TryGetCue(RouteResult route, double progressMeters, out Cue cue)
    {
        cue = default;
        var points = route.Points;
        if (!double.IsFinite(progressMeters) || points.Count < 2 ||
            !double.IsFinite(points[0].DistanceFromStartMeters) ||
            progressMeters < points[0].DistanceFromStartMeters)
            return false;

        bool usesAStarEvidence = AStarRouteDisplayPolicy.AppliesTo(route);
        var verifiedMldSegments = route.GetResolvedWalkingLineEvidence();
        if (!usesAStarEvidence &&
            (verifiedMldSegments is null ||
             !(MldGuidanceBridge.IsMld(route.Algorithm) ||
               string.Equals(route.Provenance.Provider, "MLD", StringComparison.OrdinalIgnoreCase))))
            return false;

        int end = RouteDistanceIndex.After(points, progressMeters);
        if (end <= 0 || end >= points.Count ||
            !TryGetSharedRoadBearing(points, verifiedMldSegments, usesAStarEvidence, end, out double bearing))
            return false;

        // Keep the cue on the current tangent. Adjacent spans extend its
        // available space only while they are verified and nearly straight.
        double coveredUntil = points[end].DistanceFromStartMeters;
        double limit = progressMeters + MaximumLookaheadMeters;
        for (int next = end + 1; next < points.Count &&
             next - end < MaximumLookaheadSegments && coveredUntil < limit; next++)
        {
            if (!TryGetSharedRoadBearing(points, verifiedMldSegments, usesAStarEvidence, next, out double nextBearing) ||
                Math.Abs(Math.IEEERemainder(nextBearing - bearing, 360)) > MaximumBearingChangeDegrees)
                break;
            coveredUntil = points[next].DistanceFromStartMeters;
        }

        double length = Math.Min(MaximumLookaheadMeters, coveredUntil - progressMeters);
        if (length <= 0) return false;
        cue = new(end - 1, bearing, length);
        return true;
    }

    private static bool TryGetSharedRoadBearing(IReadOnlyList<RoutePoint> points,
        IReadOnlyList<RouteSegmentSource?>? verifiedMldSegments, bool usesAStarEvidence, int end, out double bearing)
    {
        bearing = 0;
        var start = points[end - 1];
        var point = points[end];
        var source = usesAStarEvidence ? point.IncomingSegment : verifiedMldSegments?[end];
        if (source?.WalkingLine != WalkingLineKind.SharedRoad ||
            !double.IsFinite(start.DistanceFromStartMeters) ||
            !double.IsFinite(point.DistanceFromStartMeters) ||
            point.DistanceFromStartMeters <= start.DistanceFromStartMeters ||
            !start.Coordinate.IsValid || !point.Coordinate.IsValid || start.Coordinate == point.Coordinate)
            return false;

        bearing = RouteProgressTracker.CalculateInitialBearingDegrees(start.Coordinate, point.Coordinate);
        return double.IsFinite(bearing);
    }
}
