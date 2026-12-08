using System;
using System.Collections.Generic;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Guidance;

/// <summary>Qualifies geographic vicinity evidence independently of AR and
/// keeps vicinity detection separate from explicit user-reported arrival.</summary>
public sealed class ArrivalGuidancePolicy
{
    public const double MaximumEvidenceAccuracyMeters = 20;
    public static readonly TimeSpan ProviderReferenceLifetime = TimeSpan.FromSeconds(15);
    public const double MaximumAnnouncementDistanceMeters = 10;
    public const double MaximumArrivalCueExitDistanceMeters = 13;
    private static readonly TimeSpan MinimumAnnouncementSampleGap = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaximumAnnouncementSampleGap = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, Observation> providers = new();
    private Observation? accepted;
    private Observation? confirmationObservation;
    private DateTimeOffset? latestConfirmationObservationAt;
    private DateTimeOffset? firstAnnouncementObservationAt;
    private DateTimeOffset? latestAnnouncementObservationAt;
    private bool hasQualifiedAnnouncementEvidence;
    private bool hasQualifiedArrivalCueEvidence;
    private bool hasPreviouslyQualifiedArrivalCue;
    private bool currentObservationHasMajorRoadBarrier;
    private long? announcedDestinationVersion;
    private long destinationVersion;
    private GeoCoordinate? destination;

    public readonly record struct Observation(GeoCoordinate Coordinate, double? AccuracyMeters,
        string Provider, DateTimeOffset ObservedAt);
    public readonly record struct EvidenceDecision(bool IsAccepted, string Reason, string Provider,
        DateTimeOffset ObservedAt);
    public EvidenceDecision LastEvidence { get; private set; }
    public long ConfirmationRevision { get; private set; }

    public Observation? GetConfirmationObservation(long trip, GeoCoordinate target) =>
        destinationVersion == trip && destination == target ? confirmationObservation : null;

    public bool HasArrivalCue(long trip, GeoCoordinate target, DateTimeOffset now) =>
        hasQualifiedArrivalCueEvidence && HasFreshArrivalObservation(trip, target, now);

    public bool HasArrivalAnnouncementEvidence(long trip, GeoCoordinate target, DateTimeOffset now) =>
        hasQualifiedAnnouncementEvidence && HasFreshArrivalObservation(trip, target, now);

    public bool HasEntranceReminder(long trip, GeoCoordinate target, DateTimeOffset now) =>
        hasPreviouslyQualifiedArrivalCue && !hasQualifiedArrivalCueEvidence &&
        !currentObservationHasMajorRoadBarrier && HasFreshArrivalObservation(trip, target, now) &&
        confirmationObservation is { } observation && UserArrivalConfirmationPolicy.CanOffer(
            observation.Coordinate, target, observation.AccuracyMeters, observation.ObservedAt, now);

    private bool HasFreshArrivalObservation(long trip, GeoCoordinate target, DateTimeOffset now) =>
        GetConfirmationObservation(trip, target) is { } observation &&
        observation.ObservedAt == latestAnnouncementObservationAt && IsFresh(observation, now);

    public bool CanClaimAnnouncement(long trip, GeoCoordinate target, DateTimeOffset now, bool voiceEnabled) =>
        voiceEnabled && announcedDestinationVersion != trip && HasArrivalAnnouncementEvidence(trip, target, now);

    public bool TryClaimAnnouncement(long trip, GeoCoordinate target, DateTimeOffset now, bool voiceEnabled)
    {
        if (!CanClaimAnnouncement(trip, target, now, voiceEnabled)) return false;
        announcedDestinationVersion = trip;
        return true;
    }

    public void ReleaseUnqueuedAnnouncement(long trip)
    {
        if (announcedDestinationVersion == trip) announcedDestinationVersion = null;
    }

    public void Reset()
    {
        providers.Clear();
        accepted = null;
        confirmationObservation = null;
        latestConfirmationObservationAt = null;
        firstAnnouncementObservationAt = latestAnnouncementObservationAt = null;
        hasQualifiedAnnouncementEvidence = false;
        hasQualifiedArrivalCueEvidence = false;
        hasPreviouslyQualifiedArrivalCue = false;
        currentObservationHasMajorRoadBarrier = false;
        ConfirmationRevision++;
        destination = null;
        destinationVersion = 0;
        LastEvidence = default;
    }

    public SafeZoneConfirmationService.SafeZoneDecision Evaluate(SafeZoneConfirmationService vicinity,
        Observation observation, GeoCoordinate target, double radius, double remaining,
        DateTimeOffset now, long trip, bool majorRoadBarrier = false, bool geographicHeld = false)
    {
        if (trip < destinationVersion)
        {
            LastEvidence = new(false, "older destination observation ignored", observation.Provider, observation.ObservedAt);
            return SafeZoneConfirmationService.SafeZoneDecision.Unavailable with { DestinationVersion = trip };
        }
        if (destinationVersion != trip || destination != target)
        {
            Reset();
            destinationVersion = trip;
            destination = target;
            vicinity.Reset(trip);
        }
        LastEvidence = target.IsValid ? Qualify(observation, now, geographicHeld)
            : new(false, "destination coordinate is invalid", observation.Provider, observation.ObservedAt);
        UpdateConfirmationEvidence(observation, now);
        UpdateAnnouncementEvidence(observation, target, now, majorRoadBarrier);
        if (!LastEvidence.IsAccepted)
        {
            double effectiveRadius = Math.Min(SafeZoneConfirmationService.MaximumAutomaticConfirmationRadiusMeters,
                double.IsFinite(radius) ? Math.Clamp(radius, SafeZoneConfirmationService.MinimumSupportedArrivalRadiusMeters,
                    SafeZoneConfirmationService.MaximumSupportedArrivalRadiusMeters) : SafeZoneConfirmationService.ArrivalRadiusMeters);
            return vicinity.Current with
            {
                IsAvailable = true, IsCandidate = false, IsConfirmed = false, IsObservationHeld = true,
                DestinationVersion = trip, ObservedAt = observation.ObservedAt,
                AccuracyMeters = observation.AccuracyMeters,
                DistanceToDestinationMeters = observation.Coordinate.IsValid && target.IsValid
                    ? observation.Coordinate.DistanceTo(target) : double.PositiveInfinity,
                ArrivalRadiusMeters = effectiveRadius, RemainingRouteMeters = remaining,
                MaximumRemainingRouteMeters = Math.Max(SafeZoneConfirmationService.MaximumRemainingRouteMeters,
                    effectiveRadius + 30),
                Reason = "Arrival position held: " + LastEvidence.Reason
            };
        }
        // Vicinity is a current observation, not a terminal trip latch. A
        // qualified departure or mapped crossing starts a new proximity vote.
        if (vicinity.Current.IsConfirmed && (majorRoadBarrier ||
            observation.Coordinate.DistanceTo(target) > vicinity.Current.ArrivalRadiusMeters))
            vicinity.Reset(trip);
        return vicinity.Evaluate(observation.Coordinate, target, radius, observation.AccuracyMeters,
            remaining, observation.ObservedAt, majorRoadBarrier, now, trip);
    }

    public static bool ShouldComplete(SafeZoneConfirmationService.SafeZoneDecision decision,
        bool userReported, bool explicitActionEligible) =>
        userReported && explicitActionEligible && decision.IsAvailable &&
        decision.IsConfirmed && !decision.IsObservationHeld;

    private void UpdateConfirmationEvidence(Observation observation, DateTimeOffset now)
    {
        if (!IsFresh(observation, now) ||
            latestConfirmationObservationAt is { } latest && observation.ObservedAt < latest)
            return;

        if (!LastEvidence.IsAccepted)
        {
            if (confirmationObservation.HasValue) ConfirmationRevision++;
            confirmationObservation = null;
        }
        else if (observation.ObservedAt != latestConfirmationObservationAt || confirmationObservation.HasValue)
        {
            // A competing reading with the same acquisition time cannot undo a hold.
            confirmationObservation = observation;
        }

        latestConfirmationObservationAt = observation.ObservedAt;
    }

    private void UpdateAnnouncementEvidence(Observation observation, GeoCoordinate target, DateTimeOffset now,
        bool majorRoadBarrier)
    {
        if (!IsFresh(observation, now) ||
            latestAnnouncementObservationAt is { } latest && observation.ObservedAt < latest) return;

        var previous = latestAnnouncementObservationAt;
        bool independent = observation.ObservedAt != previous;
        bool gapExpired = previous is { } previousAt && observation.ObservedAt - previousAt > MaximumAnnouncementSampleGap;
        bool retainCue = hasQualifiedArrivalCueEvidence && previous is { } lastCueFix &&
            now - lastCueFix <= UserArrivalConfirmationPolicy.MaximumFixAge;
        latestAnnouncementObservationAt = observation.ObservedAt;
        currentObservationHasMajorRoadBarrier = majorRoadBarrier;
        if (!LastEvidence.IsAccepted || confirmationObservation != observation ||
            !UserArrivalConfirmationPolicy.CanOffer(observation.Coordinate, target, observation.AccuracyMeters,
                observation.ObservedAt, now, majorRoadBarrier))
        {
            firstAnnouncementObservationAt = null;
            hasQualifiedAnnouncementEvidence = false;
            hasQualifiedArrivalCueEvidence = false;
            return;
        }

        double distance = observation.Coordinate.DistanceTo(target);
        // A qualified card can survive a short walk around the entrance while
        // each fresh fix still supports the user's confirmation action.
        hasQualifiedArrivalCueEvidence = retainCue && distance <= MaximumArrivalCueExitDistanceMeters;
        if (distance > MaximumAnnouncementDistanceMeters)
        {
            firstAnnouncementObservationAt = null;
            hasQualifiedAnnouncementEvidence = false;
        }
        else if (independent)
        {
            if (gapExpired || firstAnnouncementObservationAt is null)
            {
                firstAnnouncementObservationAt = observation.ObservedAt;
                hasQualifiedAnnouncementEvidence = false;
            }
            else if (observation.ObservedAt - firstAnnouncementObservationAt.Value >= MinimumAnnouncementSampleGap)
            {
                hasQualifiedAnnouncementEvidence = true;
            }
        }
        hasQualifiedArrivalCueEvidence |= hasQualifiedAnnouncementEvidence;
        hasPreviouslyQualifiedArrivalCue |= hasQualifiedArrivalCueEvidence;
    }

    private static bool IsFresh(Observation observation, DateTimeOffset now)
    {
        TimeSpan age = now - observation.ObservedAt;
        return age >= TimeSpan.FromSeconds(-2) && age <= UserArrivalConfirmationPolicy.MaximumFixAge;
    }

    private EvidenceDecision Qualify(Observation observation, DateTimeOffset now, bool geographicHeld)
    {
        EvidenceDecision Result(bool allowed, string reason) => new(allowed, reason,
            observation.Provider, observation.ObservedAt);
        if (!observation.Coordinate.IsValid || observation.AccuracyMeters is not double accuracy ||
            !double.IsFinite(accuracy) || accuracy < 0 || accuracy > MaximumEvidenceAccuracyMeters)
            return Result(false, "a precise geographic observation is required");
        if (!IsFresh(observation, now))
            return Result(false, "a fresh geographic observation is required");
        if (geographicHeld) return Result(false, "navigation has not accepted this geographic observation");
        if (accepted is { } last && observation.ObservedAt < last.ObservedAt)
            return Result(false, "older geographic observation ignored");
        string provider = observation.Provider.ToLowerInvariant() switch
        {
            "gps" => "gps", "network" => "network", "fused" => "fused", _ => "other"
        };
        foreach (var reference in providers)
        {
            var previous = reference.Value;
            TimeSpan elapsed = observation.ObservedAt - previous.ObservedAt;
            if (reference.Key == provider || elapsed < TimeSpan.Zero || elapsed > ProviderReferenceLifetime ||
                previous.AccuracyMeters!.Value > accuracy) continue;
            if (previous.Coordinate.DistanceTo(observation.Coordinate) >
                previous.AccuracyMeters.Value + accuracy + 2 + elapsed.TotalSeconds * 3)
                return Result(false, "provider position contradicts a recent more precise geographic observation");
        }
        if (accepted is { } baseline)
        {
            TimeSpan elapsed = observation.ObservedAt - baseline.ObservedAt;
            if (elapsed >= TimeSpan.Zero && elapsed <= ProviderReferenceLifetime &&
                baseline.Coordinate.DistanceTo(observation.Coordinate) >
                    baseline.AccuracyMeters!.Value + accuracy + 2 + elapsed.TotalSeconds * 3)
                return Result(false, "geographic displacement exceeds pedestrian movement and reported uncertainty");
        }
        accepted = observation;
        providers[provider] = observation;
        return Result(true, "fresh consistent geographic observation");
    }
}
