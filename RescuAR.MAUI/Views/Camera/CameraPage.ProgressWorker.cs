using RescuAR.AR;
using RescuAR.MAUI.Services.Location;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Timing;
#if ANDROID
using Android.Util;
#endif

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private readonly record struct NavigationFixResult(bool PublishedWindow, bool HasProgressUpdate,
        bool ShouldReroute, GeoCoordinate RerouteOrigin, string RerouteReason,
        SafeZoneConfirmationService.SafeZoneDecision? Arrival);

    private NavigationFixResult? ProcessNavigationFix(RouteResult route, LocationReading reading,
        RoadGraph? arrivalGraph, long trip, CancellationToken cancellationToken)
    {
#if ANDROID && RESCUAR_DIAGNOSTICS
        using var trace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.ProcessGpsFix");
#endif
        bool shouldStartDynamicReroute = false;
        bool verifiedOffCourseThisCycle = false;
        GeoCoordinate rerouteOrigin = default;
        string rerouteReason = string.Empty;
        RouteProgressTracker.RouteProgressUpdate? turnGuidanceUpdate = null;
        SafeZoneConfirmationService.SafeZoneDecision? safeZoneDecision = null;
        bool publishedRealProgress = false;

#if ANDROID && RESCUAR_DIAGNOSTICS
        var waitTrace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.WaitForGpsFusionLock");
#endif
        lock (routeProgressFusionSync)
        {
#if ANDROID && RESCUAR_DIAGNOSTICS
            waitTrace.Dispose();
            using var fusionTrace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.HoldGpsFusionLock");
#endif
            if (!CanApplyRouteRequest(trip, cancellationToken) || activeDestinationVersion != trip ||
                !ReferenceEquals(route, activeRoute)) return null;

            latestRouteStartupReading = reading;
            latestGpsCoordinateForRouting = reading.Coordinate;
            latestGpsAccuracyForRouting = reading.AccuracyMeters;
            latestGpsTimestampForRouting = reading.ObservationTime;
            ObserveHeadingContinuity(reading);
            // This observer must remain reachable even when the
            // retained yaw rejects GPS-to-AR vector innovations.
            bool headingObservedForRecovery =
                _headingAlignmentService.LastResult is { IsStable: false };
            bool headingPublishedForRecovery = false;
            if (headingObservedForRecovery)
            {
                var recoveryMatch = _routeProgressTracker.Update(reading.Coordinate,
                    reading.AccuracyMeters, reading.QualifiedCourseDegrees, reading.SpeedMetersPerSecond,
                    observeOnly: true);
                headingPublishedForRecovery = TryApplyHeadingRevalidation(route, reading, recoveryMatch);
            }
            RouteProgressTracker.ProgressSnapshot beforeGps =
                _routeProgressTracker.Current;

            var replayObservationMotion = GetAcquisitionMotion(reading, requireTrustedHeading: false);
            var replayEvaluatedAt = NavigationClock.UtcNow;
            var observation = positionObservationPolicy.Evaluate(route, reading.Coordinate,
                reading.AccuracyMeters, reading.ObservationTime, replayEvaluatedAt,
                replayObservationMotion);
            var stability = navigationStability.ObserveGeographic(route, reading.Coordinate, reading.AccuracyMeters,
                reading.ObservationTime, replayEvaluatedAt);
            // AR disagreement suppresses placement, not
            // independently qualified map/text/voice/arrival GPS.
            arPositionObservationHeld = observation.IsHeld;
            positionObservationHeld = !stability.Reliable;
            LogDetailedDebug(ProgressLogTag,
                $"NAV_STABILITY sample={reading.ObservationTime.ToUnixTimeMilliseconds()}; trip={activeDestinationVersion}; " +
                $"reliable={stability.Reliable}; assess={stability.AssessDeviation}; prolonged={stability.ProlongedUncertainty}; " +
                $"reliableAgeSec={stability.ReliableAgeSeconds:F1}; intervalSec={navigationStability.Options.AssessmentInterval.TotalSeconds:F1}; " +
                $"reason='{stability.Reason}'.");
            if (observation.IsConfirmedCorrection)
            {
                _offRouteReroutePolicy.ResetConfirmation();
                _routeBacktrackingPolicy.ResetEvidence();
            }
            if (observation.IsHeld || observation.IsConfirmedCorrection)
                LogDetailedDebug(ProgressLogTag,
                    $"NAV_OBSERVATION held={observation.IsHeld}; confirmedCorrection={observation.IsConfirmedCorrection}; " +
                    $"sample={reading.ObservationTime.ToUnixTimeMilliseconds()}; residual={observation.ResidualMeters:F2}m; " +
                    $"reason='{observation.Reason}'.");

            RouteProgressTracker.RouteProgressUpdate matchedGps =
                positionObservationHeld ? HeldGpsObservation(beforeGps, reading) : _routeProgressTracker.Update(
                    reading.Coordinate,
                    reading.AccuracyMeters,
                    reading.QualifiedCourseDegrees,
                    reading.SpeedMetersPerSecond);

            /*
             * A rejected/no-fix GPS observation has no new
             * segment identity evidence. Preserve the last
             * real route match so one accuracy outage cannot
             * immediately disable otherwise valid PDR.
             */
            if (!positionObservationHeld && matchedGps.MatchConfidence !=
                RouteMatchConfidence.Unavailable)
            {
                lastRouteMatchConfidence =
                    matchedGps.MatchConfidence;
            }

            bool nearDestination = activeDestinationCoordinate.HasValue &&
                _destinationProximityReroutePolicy.ShouldHold(reading.Coordinate,
                    activeDestinationCoordinate.Value, reading.AccuracyMeters,
                    reading.ObservationTime, NavigationClock.UtcNow,
                    accessVerified: arrivalRoadGraph is not null &&
                        !arrivalRoadGraph.AccessCrossesMajorRoad(reading.Coordinate,
                            activeDestinationCoordinate.Value));
            var offRouteAssessment = _offRouteReroutePolicy.EvaluateReliableFix(matchedGps,
                reading.ObservationTime, scheduledAssessment: stability.AssessDeviation,
                allowEarlyAssessment: stability.Reliable && !observation.IsHeld && !observation.IsConfirmedCorrection,
                destinationProximityUncertain: stability.Reliable && nearDestination);
            var offRouteDecision = offRouteAssessment.GetValueOrDefault();

            DateTimeOffset evaluatedAt = NavigationClock.UtcNow;
            TimeSpan observationAge = evaluatedAt - reading.ObservationTime;
            if (stability.AssessDeviation) lastBacktrackingDecision = _routeBacktrackingPolicy.Evaluate(route,
                matchedGps, reading.ObservationTime, evaluatedAt, nearDestination,
                observationAge >= TimeSpan.Zero && observationAge <= TimeSpan.FromSeconds(3) &&
                    !_gpsPdrFusionPolicy.IsRouteIdentitySuspended
                    ? GetTrackedRouteMotion() : null);

            if (offRouteAssessment.HasValue)
            {
                lastOffRouteCandidate = offRouteDecision.IsCandidate;
                lastOffRouteConfirmationCount = offRouteDecision.ConfirmationCount;
            }
            if ((offRouteAssessment.HasValue || stability.AssessDeviation) && !dynamicRerouteInProgress)
                PublishRerouteAdmission(route, trip, offRouteDecision,
                    stability.AssessDeviation ? lastBacktrackingDecision : default);

#if ANDROID
            if (offRouteDecision.IsCandidate)
            {
                Log.Warn(
                    RerouteLogTag,
                    "OFF-ROUTE GPS candidate: " +
                    $"confirmation={offRouteDecision.ConfirmationCount}/" +
                    $"{offRouteDecision.RequiredConfirmationCount}, " +
                    $"crossTrack={offRouteDecision.CrossTrackErrorMeters:F1} m, " +
                    $"matchConfidence={offRouteDecision.MatchConfidence}, " +
                    $"accuracy=" +
                    $"{(offRouteDecision.AccuracyMeters.HasValue ? offRouteDecision.AccuracyMeters.Value.ToString("F1") : "<unknown>")} m, " +
                    $"reroute={offRouteDecision.ShouldReroute}, " +
                    $"reason='{offRouteDecision.Reason}'");
            }
            if (stability.AssessDeviation && lastBacktrackingDecision.IsCandidate)
                Log.Warn(RerouteLogTag,
                    $"ROUTE_BACKTRACKING algorithm='{route.Algorithm}'; " +
                    $"samples={lastBacktrackingDecision.ConfirmationCount}/" +
                    $"{lastBacktrackingDecision.RequiredConfirmationCount}; " +
                    $"displacement={lastBacktrackingDecision.DisplacementMeters:F1}m; " +
                    $"retreat={lastBacktrackingDecision.RetreatMeters:F1}m; " +
                    $"arRetreat={lastBacktrackingDecision.ArRetreatMeters:F1}m; " +
                    $"evidence={lastBacktrackingDecision.EvidenceSource}; " +
                    $"accuracy={reading.AccuracyMeters:F1}m; " +
                    $"replan={lastBacktrackingDecision.ShouldReplan}; " +
                    $"reason='{lastBacktrackingDecision.Reason}'.");
#endif

            if (offRouteDecision.ShouldReroute)
            {
                shouldStartDynamicReroute =
                    true;

                verifiedOffCourseThisCycle =
                    true;

                rerouteOrigin =
                    reading.Coordinate;

                rerouteReason =
                    offRouteDecision.Reason;
            }
            else if (stability.AssessDeviation && lastBacktrackingDecision.ShouldReplan)
            {
                shouldStartDynamicReroute = true;
                rerouteOrigin = reading.Coordinate;
                rerouteReason = lastBacktrackingDecision.Reason;
            }

            RouteProgressTracker.RouteProgressUpdate fusedGps =
                matchedGps;

            GpsPdrFusionPolicy.GpsFusionDecision gpsFusionDecision =
                positionObservationHeld
                    ? new(GpsPdrFusionPolicy.GpsConfidence.Low, GpsPdrFusionPolicy.GpsFusionAction.HoldLowReliability,
                        beforeGps.CommittedProgressMeters, 0, 0, lastGpsRouteIdentityConfirmationCount, 0,
                        observation.Reason)
                    : _gpsPdrFusionPolicy.EvaluateGps(
                    beforeGps.HasProgress
                        ? beforeGps.CommittedProgressMeters
                        : 0.0,
                    beforeGps.HasProgress,
                    matchedGps,
                    reading.ObservationTime);

            if (!positionObservationHeld && matchedGps.IsAccepted && !matchedGps.IsOffRoute)
            {
                double motionFilteredProgress = progressMotionPolicy.Filter(route,
                    reading.Coordinate, reading.AccuracyMeters, reading.ObservationTime,
                    beforeGps.CommittedProgressMeters, gpsFusionDecision.TargetProgressMeters,
                    motion: null, out bool stationary, match: matchedGps);
                gpsFusionDecision = gpsFusionDecision with { TargetProgressMeters = motionFilteredProgress };
                if (stationary)
                    gpsFusionDecision = gpsFusionDecision with {
                        Action = GpsPdrFusionPolicy.GpsFusionAction.HoldStationary,
                        Reason = progressMotionPolicy.LastReferenceDecision switch
                        {
                            RouteProgressMotionPolicy.ReferenceDecision.Refined =>
                                "Updated the precise position reference without advancing trip distance.",
                            RouteProgressMotionPolicy.ReferenceDecision.CollectingPrecision =>
                                "Checking whether precise fixes agree on the route.",
                            RouteProgressMotionPolicy.ReferenceDecision.ConfirmingMovement =>
                                "Checking movement from the more precise position reference.",
                            _ => "Stationary positioning noise; retaining accepted trip distance."
                        } };
            }

            lastGpsConfidence =
                gpsFusionDecision.Confidence;

            lastGpsFusionAction =
                gpsFusionDecision.Action;

            lastGpsPdrDivergenceMeters =
                gpsFusionDecision.RawGpsMinusPreviousProgressMeters;

            lastGpsBackwardConfirmationCount =
                gpsFusionDecision.BackwardConfirmationCount;

            lastGpsRouteIdentityConfirmationCount =
                gpsFusionDecision.RouteIdentityConfirmationCount;

            lastGpsReliabilityWeight =
                gpsFusionDecision.ReliabilityWeight;

            if (matchedGps.IsAccepted &&
                !matchedGps.IsOffRoute)
            {
                if (Math.Abs(
                        gpsFusionDecision.TargetProgressMeters -
                        matchedGps.CommittedProgressMeters) >
                    0.001)
                {
                    fusedGps =
                        _routeProgressTracker.ApplyFusionCorrection(
                            gpsFusionDecision.TargetProgressMeters,
                            matchedGps,
                            $"GPS_PDR_{gpsFusionDecision.Action}");
                }

                turnGuidanceUpdate =
                    fusedGps;

            }

            // Record each stage in its actual evaluation order:
            // registration/Position.Seed runs only after this GPS stage.
            LogReplayObservation(route, reading, beforeGps, matchedGps, fusedGps,
                gpsFusionDecision, observation, stability, replayObservationMotion, replayEvaluatedAt);
            if (matchedGps.IsAccepted && !matchedGps.IsOffRoute &&
                matchedGps.MatchConfidence >= RouteMatchConfidence.Medium &&
                gpsFusionDecision.Confidence >= GpsPdrFusionPolicy.GpsConfidence.Medium &&
                gpsFusionDecision.ReliabilityWeight >= 0.35 &&
                !_gpsPdrFusionPolicy.IsRouteIdentitySuspended && reading.AccuracyMeters <= 20.0)
                ObserveVerifiedGpsPosition(route, fusedGps, reading);
            else if (matchedGps.IsOffRoute || arPositionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended)
                walkingAlignment.Reset();
            else
                walkingAlignment.Miss(reading.ObservationTime);

#if ANDROID
            LogDetailedDebug(
                FusionLogTag,
                "GPS/PDR fusion: " +
                $"confidence={gpsFusionDecision.Confidence}, " +
                $"reliability={gpsFusionDecision.ReliabilityWeight:F2}, " +
                $"action={gpsFusionDecision.Action}, " +
                $"rawGps={matchedGps.RawProgressMeters:F1} m, " +
                $"before=" +
                $"{(beforeGps.HasProgress ? beforeGps.CommittedProgressMeters.ToString("F1") : "0.0")} m, " +
                $"target={gpsFusionDecision.TargetProgressMeters:F1} m, " +
                $"motionReference={progressMotionPolicy.LastReferenceDecision}, " +
                $"gpsMinusPrevious=" +
                $"{gpsFusionDecision.RawGpsMinusPreviousProgressMeters:F1} m, " +
                $"backConfirmations=" +
                $"{gpsFusionDecision.BackwardConfirmationCount}, " +
                $"identityConfirmations=" +
                $"{gpsFusionDecision.RouteIdentityConfirmationCount}, " +
                $"routeIdentitySuspended=" +
                $"{_gpsPdrFusionPolicy.IsRouteIdentitySuspended}, " +
                $"reason='{gpsFusionDecision.Reason}'");
#endif

            if (verifiedOffCourseThisCycle)
            {
                /*
                 * Switch before publishing this GPS cycle so
                 * the cyan visual immediately becomes the
                 * access arrow instead of waiting for another
                 * location poll after the 3/3 confirmation.
                 */
                EnterVerifiedOffCourseVisualMode(
                    rerouteReason);
            }

            LogPositionPipeline(route, reading, matchedGps, fusedGps);
            bool routeVisualModeChanged =
                !positionObservationHeld && UpdateRoadFollowingVisualModeFromAcceptedGps(
                    fusedGps);

            publishedRealProgress = headingObservedForRecovery ? headingPublishedForRecovery :
                !positionObservationHeld && TryApplyHeadingRevalidation(
                    route,
                    reading,
                    fusedGps);

            if (!positionObservationHeld && !publishedRealProgress &&
                arRouteVisualMode ==
                ArRouteVisualMode.ApproachOrOffCourseShort)
            {
                /*
                 * Use the raw matched GPS update here even
                 * when it is outside the accuracy-aware route
                 * corridor. RouteProgressTracker still gives
                 * us the nearest snapped route coordinate,
                 * which is exactly where the access arrow
                 * needs to point.
                 */
                publishedRealProgress =
                    TryPublishApproachToRouteVisual(
                        route,
                        matchedGps,
                        "GPS");
            }
            else if (!positionObservationHeld && !publishedRealProgress &&
                     fusedGps.IsAccepted &&
                     (fusedGps.ShouldPublishWindow ||
                      !ARRouteBridge.Current.IsAvailable ||
                      Math.Abs(fusedGps.RawProgressMeters -
                          ARRouteBridge.Current.NavigationState.WindowStartProgressMeters) >= 3.0 ||
                      routeVisualModeChanged))
            {
                publishedRealProgress =
                    TryPublishMovingRouteWindow(
                        route,
                        fusedGps,
                        routeVisualModeChanged
                            ? "GPS/FUSION/VISUAL-MODE"
                            : "GPS/FUSION");
            }

            RouteProgressTracker.ProgressSnapshot afterGps =
                _routeProgressTracker.Current;

            if (activeDestinationCoordinate.HasValue)
            {
                GeoCoordinate safeZoneEvaluationCoordinate =
                    activeDestinationCoordinate.Value;

                double safeZoneEvaluationRadiusMeters =
                    activeDestinationSafeZoneRadiusMeters;

                double safeZoneEvaluationRemainingMeters =
                    afterGps.RemainingMeters;

                bool developerArrivalTest = false;

#if RESCUAR_DIAGNOSTICS
                if (EnableDeveloperSafeZoneValidation &&
                    developerSafeZoneValidationArmed &&
                    developerSafeZoneTargetCoordinate.HasValue &&
                    double.IsFinite(
                        developerSafeZoneTargetProgressMeters))
                {
                    developerArrivalTest = true;
                    safeZoneEvaluationCoordinate =
                        developerSafeZoneTargetCoordinate.Value;

                    /*
                     * Keep the Stage 5 synthetic test on the
                     * original 30 m production baseline so
                     * existing developer-validation behavior
                     * remains deterministic.
                     */
                    safeZoneEvaluationRadiusMeters =
                        SafeZoneConfirmationService.ArrivalRadiusMeters;

                    safeZoneEvaluationRemainingMeters =
                        Math.Max(
                            0.0,
                            developerSafeZoneTargetProgressMeters -
                            afterGps.CommittedProgressMeters);
                }
#endif

                SafeZoneConfirmationService.SafeZoneDecision decision =
                    EvaluateArrivalReading(
                        reading,
                        safeZoneEvaluationCoordinate,
                        safeZoneEvaluationRadiusMeters,
                        safeZoneEvaluationRemainingMeters,
                        majorRoadBarrier: !developerArrivalTest &&
                            (arrivalGraph is null || arrivalGraph.AccessCrossesMajorRoad(
                                reading.Coordinate,
                                safeZoneEvaluationCoordinate)),
                        trip: trip,
                        geographicHeld: positionObservationHeld);

                safeZoneDecision =
                    decision;
                EvaluateAutomaticArrival(route, reading, arrivalGraph, trip, matchedGps,
                    afterGps.RemainingMeters, positionObservationHeld || developerArrivalTest,
                    shouldStartDynamicReroute);

                // Vicinity evidence cannot suppress navigation
                // or a separately confirmed route deviation.
            }

            if (currentCameraModuleView == CameraModuleViewMode.ArCamera)
                RefreshRelativeChevronCue(ARCameraPoseBridge.CurrentFrame, HasCurrentRouteHeading(),
                    lastArGuidanceConfidence.AllowsRouteGeometry && ARRouteBridge.Current.IsAvailable);
        }

        return new NavigationFixResult(publishedRealProgress, turnGuidanceUpdate.HasValue,
            shouldStartDynamicReroute, rerouteOrigin, rerouteReason, safeZoneDecision);
    }
}
