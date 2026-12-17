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
    private static readonly TimeSpan WeakFixGrace = TimeSpan.FromMilliseconds(1250);

    public readonly record struct Owner(RouteResult Route, long Destination, long Calibration,
        long Session, long TrackingEpoch, long World);

    private Owner owner;
    private DateTimeOffset latestObservation, latestConfirmation;
    private DateTimeOffset? weakFixAt;
    private int confirmationCount;

    public void Reset()
    {
        confirmationCount = 0;
        weakFixAt = null;
    }

    // Insufficient evidence can bridge one fix after qualification. It never
    // renews the source registration or adds a confirmation.
    public void Miss(DateTimeOffset at)
    {
        if (at <= latestObservation) return;
        latestObservation = at;
        if (confirmationCount < 2 || weakFixAt.HasValue || at - latestConfirmation > MaximumEvidenceAge)
        {
            Reset();
            return;
        }
        weakFixAt = at;
    }

    public void Observe(Owner observedOwner, DateTimeOffset at, RouteProgressTracker.RouteProgressUpdate match,
        RouteDisplayProgressPolicy.RegistrationDecision registration)
    {
        if (observedOwner != owner)
        {
            owner = observedOwner;
            latestObservation = latestConfirmation = default;
            Reset();
        }
        if (at <= latestObservation) return;

        bool precise = match.IsAccepted && match.MatchConfidence == RouteMatchConfidence.High &&
            match.AccuracyMeters is >= 0 and <= MaximumFixAccuracyMeters;
        if (match.IsOffRoute || precise && match.CrossTrackErrorMeters > MaximumCrossTrackMeters ||
            double.IsFinite(match.CourseAlignmentErrorDegrees) && Math.Abs(match.CourseAlignmentErrorDegrees) > 45 ||
            registration.InnovationMeters > RoutePositionObservationPolicy.MotionAllowanceMeters)
        {
            latestObservation = at;
            Reset();
            return;
        }
        if (!precise || match.CrossTrackErrorMeters is not (>= 0 and <= MaximumCrossTrackMeters) ||
            registration.InnovationMeters is not (>= 0 and <= RoutePositionObservationPolicy.MotionAllowanceMeters))
        {
            Miss(at);
            return;
        }
        if (at - latestConfirmation < MinimumObservationSpacing) return;
        confirmationCount = at - latestConfirmation > MaximumEvidenceAge ||
            weakFixAt is { } weak && at - weak > WeakFixGrace
            ? 1 : Math.Min(2, confirmationCount + 1);
        weakFixAt = null;
        latestConfirmation = at;
        latestObservation = at;
    }

    public bool IsSupported(Owner current, DateTimeOffset now) =>
        current == owner && confirmationCount >= 2 && now >= latestConfirmation &&
        now - latestConfirmation <= MaximumEvidenceAge &&
        (weakFixAt is not { } weak || now >= weak && now - weak <= WeakFixGrace);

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
