using System;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Progress;

/// <summary>Filters trip distance only. Raw fixes still feed matching, heading and arrival.</summary>
public sealed class RouteProgressMotionPolicy
{
    private const double PreciseAccuracyMeters = 5;
    private const double MaximumPreciseCrossTrackMeters = 6;
    private const double MinimumFixSpacingSeconds = 0.75;
    private const double AgreementGapSeconds = 6;
    private const int RequiredPreciseFixes = 3;
    private const double MaximumWalkingSpeedMetersPerSecond = 3;

    private RouteResult? route;
    private GeoCoordinate anchor;
    private double anchorAccuracy;
    private DateTimeOffset? lastAt;
    private RouteBacktrackingPolicy.TrackedMotion? anchorMotion;
    private PreciseFix? preciseCandidate;
    private int precisionConfirmations;
    private PreciseFix? refinedReference;
    private PreciseFix? movementCandidate;

    private readonly record struct PreciseFix(GeoCoordinate Coordinate, double Accuracy, DateTimeOffset Time,
        int Segment, double Progress);

    public enum ReferenceDecision { None, CollectingPrecision, Refined, ConfirmingMovement, MovementConfirmed }
    public ReferenceDecision LastReferenceDecision { get; private set; }

    public void Reset()
    {
        route = null;
        lastAt = null;
        anchorMotion = null;
        ClearPrecisionRecovery();
        LastReferenceDecision = ReferenceDecision.None;
    }

    public void RebindForAStarReplacement(RouteResult previous, RouteResult replacement)
    {
        if (AStarRouteDisplayPolicy.AppliesTo(replacement) && ReferenceEquals(route, previous))
        {
            route = replacement;
            // Segment indexes and progress are relative to the old geometry.
            ClearPrecisionRecovery();
            LastReferenceDecision = ReferenceDecision.None;
        }
    }

    public double Filter(RouteResult currentRoute, GeoCoordinate coordinate, double? accuracy,
        DateTimeOffset at, double previousProgress, double proposedProgress,
        RouteBacktrackingPolicy.TrackedMotion? motion, out bool held,
        RouteProgressTracker.RouteProgressUpdate? match = null)
    {
        held = false;
        LastReferenceDecision = ReferenceDecision.None;
        if (!ReferenceEquals(route, currentRoute)) { Reset(); route = currentRoute; }
        if (accuracy is not double precision || !double.IsFinite(precision) || precision < 0 ||
            !coordinate.IsValid || !double.IsFinite(previousProgress + proposedProgress))
        {
            preciseCandidate = movementCandidate = null;
            precisionConfirmations = 0;
            held = true;
            return previousProgress;
        }
        if (lastAt is { } previousAt && at <= previousAt)
        { held = true; return previousProgress; }
        bool initialized = lastAt.HasValue;
        lastAt = at;
        bool tracked = anchorMotion is { } from && motion is { } to && from.IsContinuousWith(to);
        bool insideOriginalUncertainty = initialized && !tracked &&
            coordinate.DistanceTo(anchor) <= CombinedAccuracy(anchorAccuracy, precision);
        if (motion is not null) ClearPrecisionRecovery();
        else if (refinedReference is { } refined && insideOriginalUncertainty)
        {
            double budget = ConfirmMovement(currentRoute, refined, coordinate, precision, at, match,
                proposedProgress - previousProgress);
            held = LastReferenceDecision != ReferenceDecision.MovementConfirmed;
            if (held) return previousProgress;
            anchor = coordinate;
            anchorAccuracy = precision;
            return previousProgress + Math.Clamp(proposedProgress - previousProgress, -budget, budget);
        }

        bool stationary = tracked
            ? Math.Sqrt(Math.Pow(motion!.Value.X - anchorMotion!.Value.X, 2) +
                Math.Pow(motion.Value.Z - anchorMotion.Value.Z, 2)) <= RoutePositionObservationPolicy.MotionAllowanceMeters
            : insideOriginalUncertainty;
        if (!tracked) anchorMotion = motion;
        // Keep the anchor fixed across held samples: successive tiny movements
        // must accumulate, while repeated GPS noise must not ratchet distance.
        if (initialized && stationary)
        {
            if (motion is null && anchorAccuracy > PreciseAccuracyMeters)
                ObservePrecision(currentRoute, coordinate, precision, at, match);
            held = true;
            return previousProgress;
        }
        ClearPrecisionRecovery();
        anchor = coordinate;
        anchorAccuracy = precision;
        anchorMotion = motion;
        return proposedProgress;
    }

    private void ObservePrecision(RouteResult currentRoute, GeoCoordinate coordinate, double precision,
        DateTimeOffset at, RouteProgressTracker.RouteProgressUpdate? match)
    {
        if (precision > anchorAccuracy * 0.65 ||
            !TryGetPreciseFix(currentRoute, coordinate, precision, at, match, out var fix))
        {
            preciseCandidate = null;
            precisionConfirmations = 0;
            return;
        }

        LastReferenceDecision = ReferenceDecision.CollectingPrecision;
        if (preciseCandidate is { } sample && (at - sample.Time).TotalSeconds < MinimumFixSpacingSeconds) return;
        precisionConfirmations = preciseCandidate is { } prior && CanFollow(currentRoute, prior, fix)
            ? precisionConfirmations + 1 : 1;
        preciseCandidate = fix;
        if (precisionConfirmations < RequiredPreciseFixes) return;

        // Use a tighter reference to measure future motion inside the old
        // uncertainty. Keep the original threshold if precise fixes stop.
        ClearPrecisionRecovery();
        refinedReference = fix;
        LastReferenceDecision = ReferenceDecision.Refined;
    }

    private double ConfirmMovement(RouteResult currentRoute, PreciseFix reference, GeoCoordinate coordinate,
        double precision, DateTimeOffset at, RouteProgressTracker.RouteProgressUpdate? match, double correction)
    {
        LastReferenceDecision = ReferenceDecision.ConfirmingMovement;
        if (!TryGetPreciseFix(currentRoute, coordinate, precision, at, match, out var fix))
        {
            movementCandidate = null;
            return 0;
        }

        double along = fix.Progress - reference.Progress;
        double observed = fix.Coordinate.DistanceTo(reference.Coordinate);
        double uncertainty = CombinedAccuracy(reference.Accuracy, precision);
        if (Math.Abs(along) <= uncertainty || observed <= uncertainty ||
            Math.Abs(along) > observed + uncertainty ||
            observed > (at - reference.Time).TotalSeconds * MaximumWalkingSpeedMetersPerSecond + uncertainty)
        {
            movementCandidate = null;
            return 0;
        }

        var prior = movementCandidate;
        if (prior is { } pending && (at - pending.Time).TotalSeconds < MinimumFixSpacingSeconds) return 0;
        movementCandidate = fix;
        if (prior is not { } previous || !CanFollow(currentRoute, previous, fix) ||
            Math.Sign(previous.Progress - reference.Progress) != Math.Sign(along) ||
            Math.Sign(correction) != Math.Sign(along))
            return 0;

        ClearPrecisionRecovery();
        LastReferenceDecision = ReferenceDecision.MovementConfirmed;
        return Math.Min(Math.Abs(along), observed);
    }

    private static bool TryGetPreciseFix(RouteResult route, GeoCoordinate coordinate, double accuracy,
        DateTimeOffset at, RouteProgressTracker.RouteProgressUpdate? match, out PreciseFix fix)
    {
        fix = default;
        if (accuracy > PreciseAccuracyMeters ||
            match is not { IsAccepted: true, IsOffRoute: false, MatchConfidence: RouteMatchConfidence.High } current ||
            current.SegmentIndex < 0 || current.SegmentIndex >= route.Points.Count - 1 ||
            !double.IsFinite(current.RawProgressMeters) ||
            !double.IsFinite(current.CrossTrackErrorMeters) || current.CrossTrackErrorMeters < 0 ||
            current.CrossTrackErrorMeters > Math.Min(MaximumPreciseCrossTrackMeters,
                accuracy + RoutePositionObservationPolicy.MotionAllowanceMeters) ||
            double.IsFinite(current.CourseAlignmentErrorDegrees) && Math.Abs(current.CourseAlignmentErrorDegrees) > 45)
            return false;
        fix = new(coordinate, accuracy, at, current.SegmentIndex, current.RawProgressMeters);
        return true;
    }

    private static bool CanFollow(RouteResult route, PreciseFix first, PreciseFix next)
    {
        double seconds = (next.Time - first.Time).TotalSeconds;
        if (seconds > AgreementGapSeconds ||
            !RouteProgressTracker.IsSameCorridorNeighbor(route, first.Segment, next.Segment)) return false;
        double uncertainty = CombinedAccuracy(first.Accuracy, next.Accuracy);
        double displacement = next.Coordinate.DistanceTo(first.Coordinate);
        return displacement <= seconds * MaximumWalkingSpeedMetersPerSecond + uncertainty &&
            Math.Abs(next.Progress - first.Progress) <= displacement + uncertainty;
    }

    private static double CombinedAccuracy(double first, double second) =>
        Math.Sqrt(first * first + second * second);

    private void ClearPrecisionRecovery()
    {
        preciseCandidate = refinedReference = movementCandidate = null;
        precisionConfirmations = 0;
    }
}
