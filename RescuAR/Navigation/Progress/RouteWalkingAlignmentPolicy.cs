using System;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Progress;

/// <summary>Evidence for showing a ground cue. Geographic navigation uses its own gates.</summary>
public sealed class RouteWalkingAlignmentPolicy
{
    private const double MaximumFixAccuracyMeters = 5;
    private const double MaximumCrossTrackMeters = 1.75;
    private const double MaximumHeadingDeviationDegrees = 10;
    private const double MaximumHeadingDisplacementMeters = 1.25;
    private static readonly TimeSpan MaximumEvidenceAge = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan MinimumObservationSpacing = TimeSpan.FromSeconds(1);

    public readonly record struct Owner(RouteResult Route, long Destination, long Calibration,
        long Session, long TrackingEpoch, long World);

    private Owner owner;
    private DateTimeOffset latestObservation;
    private int confirmationCount;

    public void Reset() => confirmationCount = 0;

    public void Observe(Owner observedOwner, DateTimeOffset at, RouteProgressTracker.RouteProgressUpdate match,
        RouteDisplayProgressPolicy.RegistrationDecision registration)
    {
        if (observedOwner != owner)
        {
            owner = observedOwner;
            latestObservation = default;
            Reset();
        }
        if (at <= latestObservation) return;

        if (!match.IsAccepted || match.IsOffRoute || match.MatchConfidence != RouteMatchConfidence.High ||
            match.AccuracyMeters is not (>= 0 and <= MaximumFixAccuracyMeters) ||
            match.CrossTrackErrorMeters is not (>= 0 and <= MaximumCrossTrackMeters) ||
            double.IsFinite(match.CourseAlignmentErrorDegrees) && Math.Abs(match.CourseAlignmentErrorDegrees) > 45 ||
            registration.InnovationMeters is not (>= 0 and <= RoutePositionObservationPolicy.MotionAllowanceMeters))
        {
            latestObservation = at;
            Reset();
            return;
        }
        if (at - latestObservation < MinimumObservationSpacing) return;
        confirmationCount = at - latestObservation > MaximumEvidenceAge ? 1 : Math.Min(2, confirmationCount + 1);
        latestObservation = at;
    }

    public bool IsSupported(Owner current, DateTimeOffset now) =>
        current == owner && confirmationCount >= 2 && now >= latestObservation &&
        now - latestObservation <= MaximumEvidenceAge;

    public static double LimitWindow(double windowMeters, double headingDeviationDegrees, double trackedCrossTrackMeters)
    {
        if (!double.IsFinite(windowMeters) || windowMeters <= 0 ||
            headingDeviationDegrees is not (>= 0 and <= MaximumHeadingDeviationDegrees) ||
            trackedCrossTrackMeters is not (>= 0 and <= MaximumCrossTrackMeters))
            return 0;

        // Angular error grows with distance. Keep the display short while
        // retaining the complete geographic route and its source corners.
        double headingDisplacementPerMeter = Math.Sin(headingDeviationDegrees * Math.PI / 180);
        return headingDisplacementPerMeter > 0
            ? Math.Min(windowMeters, MaximumHeadingDisplacementMeters / headingDisplacementPerMeter)
            : windowMeters;
    }
}
