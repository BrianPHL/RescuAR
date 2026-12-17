using System;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Progress;

[Flags]
public enum NavigationBlockers
{
    None = 0, Route = 1, Tracking = 2, Gps = 4, Heading = 8,
    Ground = 16, Registration = 32, Geometry = 64, Position = 128, CameraPresentation = 256,
    WalkingLine = 512, WalkingLinePending = 1024
}

/// <summary>Reports recovery without authorizing geometry, changing location,
/// or turning a temporary good frame into a fresh positioning baseline.</summary>
public sealed class NavigationRecoveryPolicy
{
    public const int ActionAfterSeconds = 15;
    private long trip = -1;
    private long? startedAt, healthyAt;
    private long? lastObservedAt;
    private NavigationBlockers firstBlocker, previousBlocker;
    private readonly System.Collections.Generic.Dictionary<NavigationBlockers, long> blockerDurations = new();

    public readonly record struct Status(NavigationBlockers Blockers, double Seconds,
        bool RecommendMap, string Message, NavigationBlockers FirstBlocker = NavigationBlockers.None,
        NavigationBlockers DominantBlocker = NavigationBlockers.None, double DominantSeconds = 0);

    public void Reset() { trip = -1; ClearIncident(); }

    private void ClearIncident()
    {
        startedAt = healthyAt = lastObservedAt = null;
        firstBlocker = previousBlocker = NavigationBlockers.None;
        blockerDurations.Clear();
    }

    public Status Evaluate(long selectedTrip, NavigationBlockers blockers, long monotonicNow,
        bool headingNeedsMovementEvidence = false,
        RouteWalkingLineEvidenceStatus walkingLineEvidence = RouteWalkingLineEvidenceStatus.NotApplicable)
    {
        if (trip != selectedTrip || lastObservedAt > monotonicNow)
        { Reset(); trip = selectedTrip; }

        if (lastObservedAt is { } last && previousBlocker != NavigationBlockers.None)
        {
            blockerDurations.TryGetValue(previousBlocker, out long recorded);
            blockerDurations[previousBlocker] = recorded + monotonicNow - last;
        }
        lastObservedAt = monotonicNow;
        var primary = PrimaryBlocker(blockers);
        previousBlocker = primary;

        if (blockers == NavigationBlockers.None)
        {
            healthyAt ??= monotonicNow;
            if (monotonicNow - healthyAt >= 2000) ClearIncident();
            return new(blockers, 0, false, "");
        }
        healthyAt = null;
        startedAt ??= monotonicNow;
        if (firstBlocker == NavigationBlockers.None) firstBlocker = primary;
        var dominant = primary;
        blockerDurations.TryGetValue(primary, out long longest);
        foreach (var duration in blockerDurations)
        {
            if (duration.Value <= longest) continue;
            longest = duration.Value;
            dominant = duration.Key;
        }
        double seconds = Math.Max(0, (monotonicNow - startedAt.Value) / 1000d);
        string message = primary switch
        {
            NavigationBlockers.Route => "Finding a walking route",
            NavigationBlockers.CameraPresentation => "Recovering camera view",
            NavigationBlockers.Tracking => "Camera tracking paused — keep the street in view",
            NavigationBlockers.Gps => "Waiting for recent GPS — check device location settings",
            NavigationBlockers.Heading when headingNeedsMovementEvidence => "Checking walking direction",
            NavigationBlockers.Heading => "Direction not confirmed — hold the phone upright and steady",
            NavigationBlockers.Position => "Position disagrees with tracking — waiting for it to settle",
            NavigationBlockers.Ground => "Ground placement not ready — keep the street in view",
            NavigationBlockers.WalkingLinePending => "Checking mapped pedestrian paths",
            NavigationBlockers.Registration => "Checking route alignment",
            _ => "Route display is recovering"
        };
        if (primary == NavigationBlockers.WalkingLine)
            return new(blockers, seconds, true, WalkingLineMessage(walkingLineEvidence),
                firstBlocker, dominant, longest / 1000d);
        bool recommend = seconds >= ActionAfterSeconds;
        return new(blockers, seconds, recommend, recommend ? message + ". Open 2D Map to continue." : message,
            firstBlocker, dominant, longest / 1000d);
    }

    private static string WalkingLineMessage(RouteWalkingLineEvidenceStatus evidence) => evidence switch
    {
        RouteWalkingLineEvidenceStatus.LocalBundleUnavailable =>
            "Pedestrian map data unavailable — follow text guidance or use 2D Map",
        RouteWalkingLineEvidenceStatus.DatasetMismatch =>
            "App and server pedestrian maps differ — follow text guidance or use 2D Map",
        RouteWalkingLineEvidenceStatus.ServerVersionMissing or
        RouteWalkingLineEvidenceStatus.InvalidNodeAnnotations or
        RouteWalkingLineEvidenceStatus.DirectedMatchUnavailable =>
            "Server route cannot be matched to the pedestrian map — follow text guidance or use 2D Map",
        _ => "Mapped walking line unavailable — follow text guidance or use 2D Map"
    };

    private static NavigationBlockers PrimaryBlocker(NavigationBlockers blockers) =>
        blockers.HasFlag(NavigationBlockers.Route) ? NavigationBlockers.Route :
        blockers.HasFlag(NavigationBlockers.CameraPresentation) ? NavigationBlockers.CameraPresentation :
        blockers.HasFlag(NavigationBlockers.Tracking) ? NavigationBlockers.Tracking :
        blockers.HasFlag(NavigationBlockers.Gps) ? NavigationBlockers.Gps :
        blockers.HasFlag(NavigationBlockers.Position) ? NavigationBlockers.Position :
        blockers.HasFlag(NavigationBlockers.WalkingLine) ? NavigationBlockers.WalkingLine :
        blockers.HasFlag(NavigationBlockers.Heading) ? NavigationBlockers.Heading :
        blockers.HasFlag(NavigationBlockers.WalkingLinePending) ? NavigationBlockers.WalkingLinePending :
        blockers.HasFlag(NavigationBlockers.Ground) ? NavigationBlockers.Ground :
        blockers.HasFlag(NavigationBlockers.Registration) ? NavigationBlockers.Registration :
        blockers.HasFlag(NavigationBlockers.Geometry) ? NavigationBlockers.Geometry : NavigationBlockers.None;

    public static string ProviderLabel(RouteResult? route) => route is null ? "Routing"
        : AStarRouteDisplayPolicy.AppliesTo(route) ? "A-STAR"
        : route.Algorithm.Contains("MLD", StringComparison.OrdinalIgnoreCase) ? "MLD" : route.Algorithm;
}
