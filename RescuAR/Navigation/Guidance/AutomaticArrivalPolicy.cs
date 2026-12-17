using System;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Guidance;

/// <summary>Completes a navigation trip after a measured walk to a reviewed pedestrian entrance.</summary>
public sealed class AutomaticArrivalPolicy
{
    private const double MaximumAccuracyMeters = 6;
    public const double EntranceRadiusMeters = 8;
    public const double MaximumRemainingRouteMeters = 8;
    private const double MinimumApproachMeters = 9;
    private const int RequiredCloseFixes = 3;
    private static readonly TimeSpan MinimumDwell = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaximumApproachAge = TimeSpan.FromSeconds(45);

    private RouteResult? route;
    private VerifiedArrivalEntrance? entrance;
    private bool routeMatchesEntrance;
    private long trip;
    private DateTimeOffset? latestFix;
    private DateTimeOffset? approachAt;
    private DateTimeOffset? firstCloseFix;
    private int closeFixCount;

    public enum Status { NoVerifiedEntrance, AwaitingApproach, Confirming, Ready }

    public void Reset()
    {
        trip = 0;
        route = null;
        entrance = null;
        routeMatchesEntrance = false;
        latestFix = null;
        ResetApproach();
    }

    private void ResetApproach()
    {
        approachAt = null;
        firstCloseFix = null;
        closeFixCount = 0;
    }

    public Status Observe(long destinationVersion, RouteResult acceptedRoute, VerifiedArrivalEntrance? verifiedEntrance,
        ArrivalGuidancePolicy.Observation fix, DateTimeOffset now, double committedRemainingMeters,
        bool matchAccepted, bool barrierOrHold)
    {
        if (trip != destinationVersion || !ReferenceEquals(route, acceptedRoute) || entrance != verifiedEntrance)
        {
            Reset();
            trip = destinationVersion;
            route = acceptedRoute;
            entrance = verifiedEntrance;
            routeMatchesEntrance = verifiedEntrance is { IsValid: true } && verifiedEntrance.MatchesRoute(acceptedRoute);
        }

        if (!routeMatchesEntrance || entrance is not { } verified) return Status.NoVerifiedEntrance;
        TimeSpan age = now - fix.ObservedAt;
        if (latestFix is { } preceding && fix.ObservedAt <= preceding)
            return Status.AwaitingApproach;
        bool continuous = latestFix is { } previous &&
            fix.ObservedAt - previous <= UserArrivalConfirmationPolicy.MaximumFixAge;
        latestFix = fix.ObservedAt;

        if (barrierOrHold || !matchAccepted || !fix.Coordinate.IsValid ||
            !IsMeasuredProvider(fix.Provider) || fix.AccuracyMeters is not double accuracy ||
            accuracy is <= 0 or > MaximumAccuracyMeters || !double.IsFinite(accuracy) ||
            age < TimeSpan.Zero || age > UserArrivalConfirmationPolicy.MaximumFixAge ||
            !double.IsFinite(committedRemainingMeters) || committedRemainingMeters < 0)
        {
            ResetApproach();
            return Status.AwaitingApproach;
        }

        if (!continuous || approachAt is { } approach && fix.ObservedAt - approach > MaximumApproachAge)
            ResetApproach();
        var (along, lateral) = verified.Project(fix.Coordinate);
        if (lateral + accuracy > verified.ClearHalfWidthMeters || along < -4 ||
            along > verified.ApproachLengthMeters)
        {
            ResetApproach();
            return Status.AwaitingApproach;
        }

        if (along >= MinimumApproachMeters && committedRemainingMeters <= verified.ApproachLengthMeters + 4 &&
            Math.Abs(along - committedRemainingMeters) <= EntranceRadiusMeters)
            approachAt = fix.ObservedAt;

        if (!approachAt.HasValue || committedRemainingMeters > MaximumRemainingRouteMeters ||
            verified.Entrance.DistanceTo(fix.Coordinate) + accuracy > EntranceRadiusMeters)
        {
            firstCloseFix = null;
            closeFixCount = 0;
            return Status.AwaitingApproach;
        }

        firstCloseFix ??= fix.ObservedAt;
        closeFixCount++;
        return closeFixCount >= RequiredCloseFixes && fix.ObservedAt - firstCloseFix.Value >= MinimumDwell
            ? Status.Ready : Status.Confirming;
    }

    private static bool IsMeasuredProvider(string provider) =>
        string.Equals(provider, "gps", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, "fused", StringComparison.OrdinalIgnoreCase);
}
