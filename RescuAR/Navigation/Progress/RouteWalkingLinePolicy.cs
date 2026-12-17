using System;
using RescuAR.AR;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Projection;

namespace RescuAR.Navigation.Progress;

/// <summary>Checks pedestrian evidence for the display window of an accepted route.</summary>
public static class RouteWalkingLinePolicy
{
    private const double MinimumWalkingWindowMeters = 0.05;

    public static bool RequiresWalkingLine(RouteResult route) =>
        AStarRouteDisplayPolicy.AppliesTo(route) ||
        string.Equals(route.Provenance.Provider, "MLD", StringComparison.OrdinalIgnoreCase) ||
        MldGuidanceBridge.IsMld(route.Algorithm);

    public static double GetWalkableWindowMeters(RouteResult route, double progressMeters, double requestedMeters)
    {
        if (!RequiresWalkingLine(route)) return requestedMeters;
        if (!double.IsFinite(progressMeters) || !double.IsFinite(requestedMeters) || requestedMeters <= 0 ||
            route.Points.Count < 2 || progressMeters < route.Points[0].DistanceFromStartMeters)
            return 0;

        double coveredUntil = progressMeters;
        double end = progressMeters + requestedMeters;
        var resolvedEvidence = route.GetResolvedWalkingLineEvidence();
        for (int i = RouteDistanceIndex.After(route.Points, progressMeters);
            i < route.Points.Count && coveredUntil < end; i++)
        {
            var point = route.Points[i];
            var source = resolvedEvidence?[i] ?? point.IncomingSegment;
            if (source?.WalkingLine is not (WalkingLineKind.MappedWalkway or WalkingLineKind.MarkedCrossing) ||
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
        if (!RequiresWalkingLine(route)) return true;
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
            ? (route.GetResolvedWalkingLineEvidence()?[end] ?? route.Points[end].IncomingSegment)?.WalkingLine ??
                WalkingLineKind.Unknown
            : WalkingLineKind.Unknown;
    }
}
