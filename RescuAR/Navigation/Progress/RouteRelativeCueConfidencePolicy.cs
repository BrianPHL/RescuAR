using System;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Progress;

/// <summary>
/// Retains a short-lived direction over a confirmed road corridor. Permission here
/// never qualifies ground placement, route progress or arrival.
/// </summary>
public sealed class RouteRelativeCueConfidencePolicy
{
    private static readonly TimeSpan FreshFixAge = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SoftGap = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan ConfirmationSpacing = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ConfirmationWindow = TimeSpan.FromSeconds(4);
    private const double MaximumAccuracyMeters = 10;
    private const double MaximumCrossTrackMeters = 12;
    private const float MinimumDirectionAgreement = 0.7071f;

    public readonly record struct Owner(RouteResult Route, long Trip, long Calibration, long Session,
        long TrackingEpoch, long World);

    public readonly record struct Evidence(DateTimeOffset At, RouteProgressTracker.RouteProgressUpdate Match,
        float DirectionX, float DirectionZ);

    public enum Confidence { Unavailable, Acquiring, Live, Retained }

    public readonly record struct Decision(Confidence State, float DirectionX = 0, float DirectionZ = 0,
        DateTimeOffset ValidUntil = default, int SegmentIndex = -1)
    {
        public bool IsVisible => State is Confidence.Live or Confidence.Retained;
    }

    private readonly record struct Sample(DateTimeOffset At, int Segment, float X, float Z);

    private Owner owner;
    private DateTimeOffset lastEvaluatedAt, lastObservationAt, deniedThrough;
    private DateTimeOffset? gapStartedAt;
    private Sample? pending, qualified;
    private bool pendingDirectionChange;

    public void Reset()
    {
        owner = default;
        lastEvaluatedAt = lastObservationAt = deniedThrough = default;
        pending = qualified = null;
        pendingDirectionChange = false;
        gapStartedAt = null;
    }

    public Decision Evaluate(Owner owner, DateTimeOffset now, Evidence? evidence,
        bool trackingReady, bool headingTrusted, bool blocked)
    {
        if (owner != this.owner)
        {
            Reset();
            this.owner = owner;
        }
        if (blocked || owner.Route is null || now < lastEvaluatedAt ||
            evidence is { } fix && fix.At >= lastObservationAt && fix.At <= now &&
            fix.Match.IsOffRoute)
        {
            Invalidate(now);
            return default;
        }
        lastEvaluatedAt = now;

        if (qualified is { } retained && (now - retained.At > FreshFixAge + SoftGap ||
            gapStartedAt is { } gap && now - gap > SoftGap))
        {
            qualified = null;
            gapStartedAt = null;
        }

        bool current = false;
        if (trackingReady && headingTrusted && evidence is { } observation &&
            observation.At > deniedThrough && observation.At >= lastObservationAt &&
            now >= observation.At && now - observation.At <= FreshFixAge)
        {
            if (TryReadSample(owner.Route, observation, out var sample))
            {
                if (sample.At > lastObservationAt)
                    Observe(owner.Route, sample, observation.Match);
                current = qualified is { } accepted && accepted.At == sample.At;
            }
            else if (observation.At > lastObservationAt)
            {
                pending = null;
            }
            lastObservationAt = observation.At;
        }

        if (pendingDirectionChange)
        {
            gapStartedAt ??= now;
            return new(Confidence.Acquiring);
        }
        if (qualified is not { } previous)
            return new(pending.HasValue ? Confidence.Acquiring : Confidence.Unavailable);
        if (current)
        {
            gapStartedAt = null;
            return new(Confidence.Live, previous.X, previous.Z, previous.At + FreshFixAge + SoftGap, previous.Segment);
        }

        // A missing live pose cannot draw, even while we retain the prior
        // direction for a rapid recovery in the same tracking frame.
        gapStartedAt ??= now;
        DateTimeOffset softEnd = gapStartedAt.Value + SoftGap;
        DateTimeOffset evidenceEnd = previous.At + FreshFixAge + SoftGap;
        DateTimeOffset validUntil = softEnd < evidenceEnd ? softEnd : evidenceEnd;
        return trackingReady ? new(Confidence.Retained, previous.X, previous.Z, validUntil, previous.Segment) : default;
    }

    private void Invalidate(DateTimeOffset now)
    {
        lastEvaluatedAt = now;
        if (now > deniedThrough) deniedThrough = now;
        pending = qualified = null;
        pendingDirectionChange = false;
        gapStartedAt = null;
    }

    private void Observe(RouteResult route, Sample sample, RouteProgressTracker.RouteProgressUpdate match)
    {
        bool strong = match.MatchConfidence == RouteMatchConfidence.High && match.AccuracyMeters <= 5 &&
            match.CrossTrackErrorMeters <= 10;
        bool continues = false;
        if (qualified is { } current)
        {
            bool agrees = Agrees(route, current, sample);
            if (!agrees) pendingDirectionChange = true;
            continues = agrees && sample.At - current.At <= FreshFixAge;
        }
        bool confirmed = pending is { } candidate && sample.At - candidate.At >= ConfirmationSpacing &&
            sample.At - candidate.At <= ConfirmationWindow && Agrees(route, candidate, sample);
        if (confirmed || continues || strong && !pendingDirectionChange)
        {
            qualified = sample;
            pending = null;
            pendingDirectionChange = false;
            return;
        }

        if (pending is not { } prior || sample.At - prior.At >= ConfirmationSpacing || !Agrees(route, prior, sample))
            pending = sample;
    }

    private static bool TryReadSample(RouteResult route, Evidence evidence, out Sample sample)
    {
        sample = default;
        var match = evidence.Match;
        float length = MathF.Sqrt(evidence.DirectionX * evidence.DirectionX + evidence.DirectionZ * evidence.DirectionZ);
        if (!match.IsAccepted || match.IsOffRoute || match.MatchConfidence < RouteMatchConfidence.Medium ||
            match.AccuracyMeters is not (>= 0 and <= MaximumAccuracyMeters) ||
            match.CrossTrackErrorMeters is not (>= 0 and <= MaximumCrossTrackMeters) ||
            double.IsFinite(match.CourseAlignmentErrorDegrees) && Math.Abs(match.CourseAlignmentErrorDegrees) > 90 ||
            !double.IsFinite(match.CorridorRadiusMeters) || match.CorridorRadiusMeters <= 0 ||
            match.CrossTrackErrorMeters > match.CorridorRadiusMeters || match.SegmentIndex < 0 ||
            match.SegmentIndex >= route.Points.Count - 1 || !float.IsFinite(length) || length < 0.1f)
            return false;

        sample = new(evidence.At, match.SegmentIndex, evidence.DirectionX / length, evidence.DirectionZ / length);
        return true;
    }

    private static bool Agrees(RouteResult route, Sample first, Sample second) =>
        RouteProgressTracker.IsSameCorridorNeighbor(route, first.Segment, second.Segment) &&
        first.X * second.X + first.Z * second.Z >= MinimumDirectionAgreement;
}
