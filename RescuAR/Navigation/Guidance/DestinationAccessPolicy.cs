using System;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;

namespace RescuAR.Navigation.Guidance;

/// <summary>Describes an unmapped final approach without treating the route end as arrival.</summary>
public static class DestinationAccessPolicy
{
    private const double MaximumRemainingRouteMeters = 6;

    public static double? GetUnmappedGapMeters(RouteResult route, GeoCoordinate destination)
    {
        if ((!AStarRouteDisplayPolicy.AppliesTo(route) && route.Provenance.Provider != "MLD") || !destination.IsValid ||
            route.Points.Count < 2 || !route.Points[^1].Coordinate.IsValid) return null;

        double gap = route.Points[^1].Coordinate.DistanceTo(destination);
        return double.IsFinite(gap) && gap > ArrivalGuidancePolicy.MaximumAnnouncementDistanceMeters ? gap : null;
    }

    public static bool ShouldShow(RouteResult route, GeoCoordinate destination, double remainingRouteMeters,
        GeoCoordinate position, double? accuracyMeters, DateTimeOffset observedAt, DateTimeOffset now, bool positionHeld)
    {
        if (positionHeld || !double.IsFinite(remainingRouteMeters) ||
            remainingRouteMeters < 0 || remainingRouteMeters > MaximumRemainingRouteMeters ||
            GetUnmappedGapMeters(route, destination) is null) return false;

        return UserArrivalConfirmationPolicy.CanOffer(position, route.Points[^1].Coordinate,
            accuracyMeters, observedAt, now) ||
            UserArrivalConfirmationPolicy.CanOffer(position, destination, accuracyMeters, observedAt, now);
    }
}
