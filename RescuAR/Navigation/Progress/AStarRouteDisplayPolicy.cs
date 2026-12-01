using System;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Projection;

namespace RescuAR.Navigation.Progress;

/// <summary>A* display uses tracked position in the qualified registration,
/// rather than allowing raw GPS progress to select a separate visual origin.</summary>
public static class AStarRouteDisplayPolicy
{
    private const double MinimumWalkingWindowMeters = 0.05;

    public static bool AppliesTo(RouteResult route) =>
        string.Equals(route.Provenance.Provider, "ASTAR", StringComparison.OrdinalIgnoreCase) ||
        (route.Provenance == RouteProvenance.Unreported &&
         (string.Equals(route.Algorithm, "AStar", StringComparison.OrdinalIgnoreCase) ||
          string.Equals(route.Algorithm, "AStar (Hazard-Aware)", StringComparison.OrdinalIgnoreCase)));

    // A long horizon multiplies small yaw errors into multi-metre lateral
    // offsets. Keep the near-field geometry useful without changing its yaw,
    // map coordinates, GPS accuracy or the complete geographic route.
    public static double LimitWindow(RouteResult route, double requestedMeters) =>
        AppliesTo(route) ? Math.Min(requestedMeters, LocalArNavigationPolicy.ApproachWindowMeters) : requestedMeters;

    /// <summary>Limits a floor ribbon to the contiguous mapped walking line from its current origin.</summary>
    public static double GetWalkableWindowMeters(RouteResult route, double progressMeters, double requestedMeters)
    {
        if (!AppliesTo(route)) return requestedMeters;
        if (!double.IsFinite(progressMeters) || !double.IsFinite(requestedMeters) || requestedMeters <= 0 ||
            route.Points.Count < 2 || progressMeters < route.Points[0].DistanceFromStartMeters)
            return 0;

        double coveredUntil = progressMeters;
        double end = progressMeters + requestedMeters;
        for (int i = RouteDistanceIndex.After(route.Points, progressMeters);
            i < route.Points.Count && coveredUntil < end; i++)
        {
            var point = route.Points[i];
            if (point.IncomingSegment?.WalkingLine is not (WalkingLineKind.MappedWalkway or WalkingLineKind.MarkedCrossing) ||
                !double.IsFinite(point.DistanceFromStartMeters) || point.DistanceFromStartMeters <= coveredUntil)
                break;
            coveredUntil = point.DistanceFromStartMeters;
        }

        double length = Math.Min(requestedMeters, coveredUntil - progressMeters);
        return length >= MinimumWalkingWindowMeters ? length : 0;
    }

    public static bool CanRetainWalkingWindow(RouteResult route, double currentProgress,
        double windowStart, double windowLength)
    {
        if (!AppliesTo(route)) return true;
        if (!double.IsFinite(currentProgress) || !double.IsFinite(windowStart) || windowLength < MinimumWalkingWindowMeters)
            return false;
        double end = windowStart + windowLength;
        double start = Math.Min(windowStart, currentProgress);
        return double.IsFinite(end) && currentProgress < end &&
            GetWalkableWindowMeters(route, start, end - start) >= end - start - 0.0001;
    }

    public static WalkingLineKind GetWalkingLineKind(RouteResult route, double progressMeters)
    {
        int end = RouteDistanceIndex.After(route.Points, progressMeters);
        return end > 0 && end < route.Points.Count
            ? route.Points[end].IncomingSegment?.WalkingLine ?? WalkingLineKind.Unknown
            : WalkingLineKind.Unknown;
    }

    public static bool TryGetDisplayPosition(RouteResult route, RouteDisplayProgressPolicy registration,
        DateTimeOffset now, RouteBacktrackingPolicy.TrackedMotion? motion,
        out RouteDisplayProgressPolicy.DisplayPosition position)
    {
        position = default;
        return AppliesTo(route) && motion is { IsValid: true } tracked &&
            registration.TryGetRegisteredDisplayPosition(route, now, tracked, out position);
    }
}
