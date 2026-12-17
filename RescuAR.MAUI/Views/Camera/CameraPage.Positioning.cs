using RescuAR.Navigation.Timing;
using RescuAR.AR;
using RescuAR.MAUI.Services.Location;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.State;
using RescuAR.Diagnostics;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private IDisposable? foregroundLocationLease;

    private void RefreshForegroundLocationOwnership()
    {
        if (pageIsVisible && !cameraMapWindowStopped &&
            (NavigationDestinationBridge.Current.IsAvailable || currentCameraModuleView == CameraModuleViewMode.Map2D))
            foregroundLocationLease ??= (_locationService as IForegroundLocationSource)?.AcquireForegroundUpdates();
        else
            Interlocked.Exchange(ref foregroundLocationLease, null)?.Dispose();
    }

    // Physical display references are separate from monotonic trip progress.
    // They never become routing origins, device locations or arrival evidence.
    private VerifiedPosition? verifiedPosition;
    private AcceptedGpsPosition? acceptedGpsPosition;
    private sealed record AcceptedGpsPosition(RouteResult Route, LocationReading Reading,
        RouteProgressTracker.RouteProgressUpdate Update);
    private readonly RoutePositionObservationPolicy positionObservationPolicy = new();
    private readonly RouteProgressMotionPolicy progressMotionPolicy = new();
    private readonly RouteWalkingAlignmentPolicy walkingAlignment = new();
    private readonly ARWorldCorrectionRecoveryPolicy worldCorrectionRecoveryPolicy = new();
    private volatile bool positionObservationHeld;
    private volatile bool arPositionObservationHeld;
    private readonly NavigationStabilityPolicy navigationStability;
    private RegisteredPublication? lastRegisteredPublication;
    private string? lastRegistrationRejection;
    private long lastRegistrationRejectionAt;
    private long routeWindowPublishedCount, routeWindowReusedCount;
    private (RouteResult Route, long Trip, bool Mapped, bool Aligned, WalkingLineKind Kind)? lastFloorWalkingLine;
    private sealed record RegisteredPublication(RouteResult Route, long BridgeVersion, long Ground,
        long Epoch, long World, long Calibration, string AlignmentSource, double Progress, double Window,
        GeoCoordinate Coordinate, float X, float Z);

    private void ResetGeographicPositionEvidence()
    {
        lock (routeProgressFusionSync)
        {
            navigationStability.Reset();
            positionObservationPolicy.Reset();
            progressMotionPolicy.Reset();
            walkingAlignment.Reset();
            LogReplayPolicyReset("geographic positioning evidence reset", position: true,
                stability: true, progressMotion: true);
            verifiedPosition = null;
            acceptedGpsPosition = null;
            ClearRelativeChevronCue();
            lastRegisteredPublication = null;
            lastRegistrationRejection = null;
            arPositionObservationHeld = false;
            Interlocked.Exchange(ref routeWindowPublishedCount, 0);
            Interlocked.Exchange(ref routeWindowReusedCount, 0);
        }
    }

    private void ObserveHeadingContinuity(LocationReading reading)
    {
        if (!_headingAlignmentService.ObserveIndependentContinuity(reading.Coordinate, reading.AltitudeMeters)) return;
        var calibration = _headingAlignmentService.LastResult;
        lastHeadingAlignment = calibration;
        ClearRoadApproachCue();
        AndroidLog.Info(HeadingLogTag,
            $"NAV_HEADING_TRUST revision={_headingAlignmentService.CalibrationRevision}; " +
            $"stable={calibration?.IsStable}; requiresMovement={calibration?.RequiresMovementValidation}; " +
            $"session={calibration?.SessionGeneration}; epoch={calibration?.TrackingEpoch}; world={calibration?.WorldFrame}; " +
            "reason=independent orientation continuity; compassRotationApplied=False.");
    }

    private void ObserveWorldCorrectionHeadingEvidence(long session, long generation)
    {
        lock (routeProgressFusionSync)
            if (worldCorrectionRecoveryPolicy.Observe(session, generation))
                _headingRevalidationPolicy.Reset("AR world correction");
    }

    private ARRoutePlacement CaptureRoutePlacement(ARCameraPoseBridge.SpatialSnapshot frame,
        string source, bool retainedObservation, DateTimeOffset? capturedObservation = null)
    {
        DateTimeOffset? observation;
        lock (routeProgressFusionSync)
            observation = capturedObservation ?? (retainedObservation ? verifiedPosition?.At : latestRouteStartupReading?.ObservationTime);
        var observed = ARCameraPoseBridge.SpatialSnapshot.Unavailable;
        long skew = long.MaxValue;
        bool paired = observation.HasValue && ARCameraPoseBridge.TryGetObservationFrame(observation.Value,
            NavigationClock.UtcNow, Environment.TickCount64, out observed, out skew);
        return new(frame.Generation, frame.Anchor.ReferenceGeneration, frame.Version,
            Environment.TickCount64, frame.Anchor.PositionX, frame.Anchor.PositionZ,
            frame.Pose.PositionX, frame.Pose.PositionZ, observation, source, activeMapToArYawDegrees,
            PosePublishedAt: frame.PublishedAtMonotonicMilliseconds, FrameTimestamp: frame.FrameTimestamp,
            TrackingEpoch: frame.TrackingEpoch,
            WorldFrame: frame.WorldFrame,
            AnchorRotation: frame.Anchor.HasRotation ? frame.Anchor.Rotation : null,
            ObservationPoseFrame: paired ? observed.FrameTimestamp : 0,
            ObservationPoseSkewMilliseconds: skew,
            ObservationCameraX: paired ? observed.Pose.PositionX : float.NaN,
            ObservationCameraZ: paired ? observed.Pose.PositionZ : float.NaN);
    }

    private sealed record VerifiedPosition(RouteResult Route, DateTimeOffset At,
        double Accuracy, double Progress, RouteBacktrackingPolicy.TrackedMotion? Motion,
        GeoCoordinate Coordinate, double DisplayProgress);

    private static RouteProgressTracker.RouteProgressUpdate HeldGpsObservation(
        RouteProgressTracker.ProgressSnapshot previous, LocationReading reading) =>
        new(false, false, false, previous.SegmentIndex, previous.RawProgressMeters,
            previous.CommittedProgressMeters, previous.RemainingMeters, previous.CrossTrackErrorMeters,
            reading.AccuracyMeters, reading.Coordinate, previous.SnappedCoordinate, "GPS_OBSERVATION_HELD",
            RouteCorridorPolicy.GetCorridorRadiusMeters(reading.AccuracyMeters, false),
            RouteMatchConfidence.Unavailable, double.NaN);

    private RouteBacktrackingPolicy.TrackedMotion? GetTrackedRouteMotion(bool requireTrustedHeading = true)
    {
        var frame = ARCameraPoseBridge.CurrentFrame;
        var tracking = ARTrackingStateBridge.Current;
        var correction = ARCameraSpatialController.CurrentRouteWorldCorrectionRequest;
        if (!frame.IsFresh || !frame.IsTracking || !frame.Pose.IsTracking ||
            !(requireTrustedHeading ? HasCurrentRouteHeading() : HasCurrentHeadingCandidate()) ||
            !tracking.IsRenderableFor(frame.Generation.SessionGeneration) ||
            frame.TrackingEpoch != tracking.ActivePauseTransitionCount + tracking.LifecyclePauseTransitionCount ||
            frame.WorldFrame != ARCameraSpatialController.WorldFrameGeneration ||
            !ARRenderGenerationBridge.IsCurrentSession(frame.Generation) ||
            !correction.AcceptsRequalificationFrame(frame.WorldFrame, frame.Version))
            return null;

        // Invalidate old walking evidence before the first new-frame sample,
        // rather than repeatedly clearing recovery at each diagnostic tick.
        if (correction.IsPending)
            ObserveWorldCorrectionHeadingEvidence(frame.Generation.SessionGeneration, correction.Generation);

        double yaw = activeMapToArYawDegrees;
        if (!requireTrustedHeading)
        {
            if (_headingAlignmentService.LastResult is not { IsAvailable: true } candidate ||
                candidate.SessionGeneration != frame.Generation.SessionGeneration ||
                !double.IsFinite(candidate.MapToArYawDegrees)) return null;
            yaw = candidate.MapToArYawDegrees;
        }
        var motion = new RouteBacktrackingPolicy.TrackedMotion(frame.Pose.PositionX,
            frame.Pose.PositionZ, yaw, frame.Generation.SessionGeneration,
            frame.Anchor.ReferenceGeneration,
            frame.TrackingEpoch, frame.WorldFrame);
        return motion.IsValid ? motion : null;
    }

    private RouteBacktrackingPolicy.TrackedMotion? GetAcquisitionMotion(LocationReading reading,
        bool requireTrustedHeading = true)
    {
        if (GetTrackedRouteMotion(requireTrustedHeading) is not { } current) return null;
        if (!TryGetLocationObservationFrame(reading, out var observed, out _)) return null;
        var motion = new RouteBacktrackingPolicy.TrackedMotion(observed.Pose.PositionX, observed.Pose.PositionZ,
            current.YawDegrees, observed.Generation.SessionGeneration, observed.Anchor.ReferenceGeneration,
            observed.TrackingEpoch, observed.WorldFrame);
        return motion.IsContinuousWith(current) ? motion : null;
    }

    private static bool TryGetLocationObservationFrame(LocationReading reading,
        out ARCameraPoseBridge.SpatialSnapshot observed, out long skewMilliseconds)
    {
        long monotonicNow = Environment.TickCount64;
        return reading.AcquisitionMonotonicMilliseconds is { } acquired
            ? ARCameraPoseBridge.TryGetObservationFrame(acquired, monotonicNow, out observed, out skewMilliseconds)
            : ARCameraPoseBridge.TryGetObservationFrame(reading.ObservationTime, NavigationClock.UtcNow,
                monotonicNow, out observed, out skewMilliseconds);
    }

    // The caller first applies the existing fusion confidence/identity gates.
    private void ObserveVerifiedGpsPosition(RouteResult route,
        RouteProgressTracker.RouteProgressUpdate update, LocationReading reading)
    {
        lock (routeProgressFusionSync)
        {
            if (!ReferenceEquals(route, activeRoute) ||
                !RouteDisplayProgressPolicy.TryResolveGps(route, update, out _)) return;
            // Geographic acceptance precedes AR readiness. Retain that exact
            // accepted observation so heading completion can bind it once.
            if (acceptedGpsPosition is null || !ReferenceEquals(acceptedGpsPosition.Route, route) ||
                reading.ObservationTime > acceptedGpsPosition.Reading.ObservationTime)
                acceptedGpsPosition = new(route, reading, update);
            if (arPositionObservationHeld)
            {
                walkingAlignment.Reset();
                _routeDisplayProgressPolicy.InterruptExpiredReferenceRecovery();
                return;
            }
            if (verifiedPosition is { } previous && ReferenceEquals(previous.Route, route) &&
                reading.ObservationTime <= previous.At) return;
            // Both providers can collect registration evidence before heading
            // trust completes. Publication still requires all shared gates.
            if (GetAcquisitionMotion(reading, requireTrustedHeading: false) is not { } motion)
            {
                walkingAlignment.Miss(reading.ObservationTime);
                _routeDisplayProgressPolicy.InterruptExpiredReferenceRecovery();
                return;
            }
            _routeDisplayProgressPolicy.ObserveGps(route, update, reading.ObservationTime);
            var registrationEvaluatedAt = NavigationClock.UtcNow;
            bool wasRequalifying = _routeDisplayProgressPolicy.IsRequalifyingExpiredReference;
            var registration = _routeDisplayProgressPolicy.ObserveRegistration(route, update, reading.ObservationTime,
                registrationEvaluatedAt, motion);
            walkingAlignment.Observe(GetWalkingAlignmentOwner(route, motion), reading.ObservationTime, update, registration);
            if (!wasRequalifying && _routeDisplayProgressPolicy.IsRequalifyingExpiredReference)
            {
                const string reason = "Expired AR registration needs fresh walking evidence";
                MldGuidanceBridge.Suppress(reason);
                ARCameraSpatialController.SetRouteRenderingEnabled(false, reason);
                ARRouteBridge.Clear();
                lastRegisteredPublication = null;
                approachRoutePreviewPublished = false;
                _verifiedRouteWindowHoldPolicy.Reset();
            }
            LogReplayRegistration(route, update, reading, motion, registration, registrationEvaluatedAt);
            LogDetailedDebug(ProgressLogTag,
                $"NAV_REGISTRATION_DECISION sample={reading.ObservationTime.ToUnixTimeMilliseconds()}; " +
                $"trip={activeDestinationVersion}; state={registration.State}; innovation={registration.InnovationMeters:F3}m; " +
                $"correctionAR=({registration.CorrectionX:F3},{registration.CorrectionZ:F3}); evidence={registration.EvidenceCount}; " +
                $"changed={registration.Changed}; " +
                $"supportAgeMs={(NavigationClock.UtcNow - _routeDisplayProgressPolicy.RegistrationSupportedAt)?.TotalMilliseconds:F0}; " +
                $"candidateAgeMs={(reading.ObservationTime - _routeDisplayProgressPolicy.PendingRegistrationAt)?.TotalMilliseconds:F0}; " +
                $"seedAccuracy={_routeDisplayProgressPolicy.RegistrationAccuracyMeters:F2}m; " +
                $"requalificationLifetimeSec={navigationStability.Options.RecoveryLifetime.TotalSeconds:F1}; " +
                $"session={motion.Session}; epoch={motion.TrackingEpoch}; world={motion.WorldFrame}.");
            positionObservationPolicy.Seed(route, reading.Coordinate, reading.AccuracyMeters,
                reading.ObservationTime, NavigationClock.UtcNow, motion);
            LogPositionInnovation(verifiedPosition, route, reading, motion);
            verifiedPosition = new(route, reading.ObservationTime, reading.AccuracyMeters!.Value,
                update.CommittedProgressMeters, motion, reading.Coordinate, update.RawProgressMeters);
            HoldWalkingLineIfUnqualified();
        }
    }

    private bool PublishRegisteredRouteWindow(RouteResult route, RouteDisplayProgressPolicy.DisplayPosition position,
        ARCameraPoseBridge.SpatialSnapshot frame, string source, bool boundedRecovery = false)
    {
        lock (routeProgressFusionSync)
        {
            if (!ReferenceEquals(route, activeRoute)) return RejectRegisteredWindow("route identity changed", source);
            double window = RouteWalkingLinePolicy.GetWalkableWindowMeters(route, position.ProgressMeters,
                GetCurrentArRouteVisualWindowMeters());
            if (window <= 0)
            {
                ClearWalkingLine();
                return RejectRegisteredWindow("no mapped walking line at the current progress", source);
            }
            if (arPositionObservationHeld) return RejectRegisteredWindow("GPS and AR registration disagree", source);
            if (GetTrackedRouteMotion() is not { } current)
                return RejectRegisteredWindow("tracking or heading not qualified", source);
            if (current.Session != frame.Generation.SessionGeneration || current.TrackingEpoch != frame.TrackingEpoch ||
                current.WorldFrame != frame.WorldFrame)
                return RejectRegisteredWindow("publication frame changed", source);
            if (verifiedPosition is not { } verified || !ReferenceEquals(verified.Route, route))
                return RejectRegisteredWindow("no verified geographic observation", source);
            if (!_routeDisplayProgressPolicy.TryGetRegisteredReference(route, position.RoadCoordinate,
                    NavigationClock.UtcNow, current, out var reference,
                    boundedRecovery ? navigationStability.Options.RecoveryLifetime : null))
                return RejectRegisteredWindow("registration unsupported or context changed", source);
            if (IsMldRoute(route))
                window = Math.Min(window, RescuAR.Navigation.Projection.LocalArNavigationPolicy.ApproachWindowMeters);
            if (routeHazardBlocksGuidance)
            {
                if (!ReferenceEquals(hazardPrefixRoute, route) || !double.IsFinite(hazardSafePrefixEnd))
                    return RejectRegisteredWindow("hazard has no validated forward prefix", source);
                window = Math.Min(window, hazardSafePrefixEnd - position.ProgressMeters);
                if (window < .5) return RejectRegisteredWindow("at reported hazard boundary", source);
            }
            window = LimitWalkingWindowForAlignment(route, window, current, reference, NavigationClock.UtcNow);
            if (window <= 0)
            {
                ClearWalkingLine("mapped walking alignment uncertain");
                return RejectRegisteredWindow("mapped walking alignment uncertain", source);
            }
            if (lastRegisteredPublication is { } cached && ReferenceEquals(cached.Route, route) &&
                cached.BridgeVersion == ARRouteBridge.Current.Version &&
                cached.Ground == frame.Anchor.ReferenceGeneration && cached.Epoch == frame.TrackingEpoch &&
                cached.World == frame.WorldFrame && cached.Calibration == _headingAlignmentService.CalibrationRevision &&
                cached.AlignmentSource == reference.Source && cached.Window == window &&
                CanRetainMappedGeometry(route, position.ProgressMeters, ARRouteBridge.Current) &&
                Math.Abs(cached.Progress - position.ProgressMeters) < 3)
            {
                var delta = RescuAR.Navigation.Projection.MapToArCoordinates.Rotate(
                    (position.RoadCoordinate.Longitude - cached.Coordinate.Longitude) * Math.PI / 180 *
                        6371008.8 * Math.Cos(cached.Coordinate.Latitude * Math.PI / 180),
                    (position.RoadCoordinate.Latitude - cached.Coordinate.Latitude) * Math.PI / 180 * 6371008.8,
                    activeMapToArYawDegrees);
                if (Math.Abs(reference.WorldX - cached.X - delta.X) < .02 &&
                    Math.Abs(reference.WorldZ - cached.Z - delta.Z) < .02)
                {
                    Interlocked.Increment(ref routeWindowReusedCount);
                    return true;
                }
            }
            bool published = _mldArIntegrationService.PublishProgressWindow(route, position.ProgressMeters,
                position.RoadCoordinate, activeMapToArYawDegrees,
                frame.Pose.PositionX - frame.Anchor.PositionX, frame.Pose.PositionZ - frame.Anchor.PositionZ,
                arWindowMeters: window, clearRouteOnFailure: false,
                // The registered reference owns geometry. Keep observation
                // diagnostics paired to the real fix, not the AR-derived estimate.
                sourceSegmentIndex: position.SegmentIndex, userCoordinate: verified.Coordinate,
                placement: CaptureRoutePlacement(frame, source, true, verified.At), registeredReference: reference,
                maximumRegistrationAge: boundedRecovery ? navigationStability.Options.RecoveryLifetime : null,
                destinationVersion: activeDestinationVersion);
            if (published) lastRegisteredPublication = new(route, ARRouteBridge.Current.Version,
                frame.Anchor.ReferenceGeneration, frame.TrackingEpoch, frame.WorldFrame,
                _headingAlignmentService.CalibrationRevision, reference.Source, position.ProgressMeters, window,
                position.RoadCoordinate, reference.WorldX, reference.WorldZ);
            if (published)
            {
                BindMldPublishedWindow(route, frame);
                BindAStarPublishedWindow(route, frame);
                Interlocked.Increment(ref routeWindowPublishedCount);
                lastRegistrationRejection = null;
            }
            else RejectRegisteredWindow("projector rejected local window", source);
            return published;
        }
    }

    private bool RejectRegisteredWindow(string reason, string source)
    {
        long now = Environment.TickCount64;
        if (lastRegistrationRejection != reason || now - lastRegistrationRejectionAt >= 5000)
        {
            lastRegistrationRejection = reason;
            lastRegistrationRejectionAt = now;
            var frame = ARCameraPoseBridge.CurrentFrame;
            AndroidLog.Info(ProgressLogTag, $"NAV_PUBLICATION_REJECTED trip={activeDestinationVersion}; " +
                $"source={source}; reason='{reason}'; registration={_routeDisplayProgressPolicy.LastRegistrationDecision.State}; " +
                $"revision={_headingAlignmentService.CalibrationRevision}; session={frame.Generation.SessionGeneration}; " +
                $"epoch={frame.TrackingEpoch}; world={frame.WorldFrame}.");
        }
        return false;
    }

    private bool TryPublishUncertainRouteEstimate(RouteResult route)
    {
        lock (routeProgressFusionSync)
        {
            if (safeZoneConfirmed || dynamicRerouteInProgress || routeHazardBlocksGuidance ||
                lastOffRouteCandidate || arPositionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended ||
                arRouteVisualMode != ArRouteVisualMode.RoadFollowingLong ||
                verifiedPosition is not { Motion: { } from } verified || !ReferenceEquals(verified.Route, route) ||
                GetTrackedRouteMotion() is not { } to ||
                !navigationStability.TryEstimate(route, verified.Coordinate, verified.DisplayProgress,
                    verified.At, NavigationClock.UtcNow, from, to, out var estimate)) return false;
            return PublishRegisteredRouteWindow(route, estimate, ARCameraPoseBridge.CurrentFrame,
                "BOUNDED_UNCERTAIN_ESTIMATE", boundedRecovery: true);
        }
    }

    private bool HasSupportedRouteRegistration(RouteResult route, double progress, DateTimeOffset now,
        TimeSpan? maximumSupportAge = null)
    {
        lock (routeProgressFusionSync)
            return ReferenceEquals(activeRoute, route) && GetTrackedRouteMotion() is { } motion &&
                HasWalkingAlignmentSupport(route, motion, now) &&
                RouteDisplayProgressPolicy.TryAtDistance(route, progress, out var position) &&
                _routeDisplayProgressPolicy.TryGetRegisteredReference(route, position.RoadCoordinate,
                    now, motion, out _, maximumSupportAge);
    }

    private bool TryGetObservedDisplayPosition(RouteResult route, out RouteDisplayProgressPolicy.DisplayPosition position)
    {
        lock (routeProgressFusionSync)
        {
            position = default;
            if (IsMldRoute(route) && GetTrackedRouteMotion(requireTrustedHeading: false) is { } motion)
                return _routeDisplayProgressPolicy.TryGetNavigationDisplayPosition(route, NavigationClock.UtcNow,
                    motion, lastGpsFusionAction, out position);
            if (AStarRouteDisplayPolicy.AppliesTo(route))
                return AStarRouteDisplayPolicy.TryGetDisplayPosition(route, _routeDisplayProgressPolicy,
                    NavigationClock.UtcNow, GetTrackedRouteMotion(), out position);
            return _routeDisplayProgressPolicy.TryGetObservedPosition(route, NavigationClock.UtcNow, out position);
        }
    }

    private bool CanRetainMldMappedPreview(RouteResult route)
    {
        if (!IsMldRoute(route) || !ReferenceEquals(activeRoute, route) || !approachRoutePreviewPublished ||
            safeZoneConfirmed || dynamicRerouteInProgress || positionObservationHeld ||
            _gpsPdrFusionPolicy.IsRouteIdentitySuspended || routeHazardBlocksGuidance ||
            verifiedPosition is not { } verified || !ReferenceEquals(verified.Route, route)) return false;
        if (verified.At != latestGpsTimestampForRouting) return false;
        var preview = ARRouteBridge.Current;
        var owner = MldGuidanceBridge.Current;
        var frame = ARCameraPoseBridge.CurrentFrame;
        if (!preview.IsAvailable || preview.NavigationState.VisualKind != RouteVisualKind.RouteWindow ||
            !owner.Active || owner.Trip != activeDestinationVersion || owner.Geometry != route.GeometryFingerprint ||
            owner.Window != preview.Version || !preview.Placement.IsFor(frame)) return false;
        double progress = TryGetObservedDisplayPosition(route, out var position)
            ? position.ProgressMeters : _routeProgressTracker.Current.CommittedProgressMeters;
        if (!CanRetainWalkingWindow(route, progress, preview)) return false;
        var now = NavigationClock.UtcNow;
        return RescuAR.Navigation.Projection.MappedRoutePreviewPolicy.CanRetain(verified.At, now,
            HasSupportedRouteRegistration(route, preview.NavigationState.WindowStartProgressMeters, now));
    }

    private bool TryGetBoundedDisplayPosition(RouteResult route, double committedProgress,
        DateTimeOffset now, out RouteDisplayProgressPolicy.DisplayPosition position,
        out double accuracy)
    {
        lock (routeProgressFusionSync)
        {
            position = default;
            accuracy = double.NaN;
            if (!ReferenceEquals(activeRoute, route) || verifiedPosition is not { } previous ||
                !ReferenceEquals(previous.Route, route) || now < previous.At ||
                now - previous.At > MaximumPdrRouteWindowGpsAge ||
                committedProgress < previous.Progress ||
                committedProgress - previous.Progress > MaximumPdrRouteWindowAdvanceMeters ||
                dynamicRerouteInProgress || safeZoneConfirmed ||
                _gpsPdrFusionPolicy.IsRouteIdentitySuspended || lastOffRouteCandidate ||
                previous.Motion is not { } from || GetTrackedRouteMotion() is not { } to ||
                !from.IsContinuousWith(to))
                return false;

            double dx = to.X - from.X, dz = to.Z - from.Z;
            if (dx * dx + dz * dz > MaximumPdrRouteWindowAdvanceMeters * MaximumPdrRouteWindowAdvanceMeters ||
                !(IsMldRoute(route)
                    ? _routeDisplayProgressPolicy.TryGetRegisteredDisplayPosition(route, now, to, out position)
                    : AStarRouteDisplayPolicy.AppliesTo(route)
                        ? AStarRouteDisplayPolicy.TryGetDisplayPosition(route, _routeDisplayProgressPolicy, now, to, out position)
                        : _routeDisplayProgressPolicy.TryResolvePdr(route, committedProgress, now, out position)))
                return false;
            accuracy = previous.Accuracy;
            return true;
        }
    }

    private bool TryRetainWindowAcrossGroundHandoff(ARCameraPoseBridge.SpatialSnapshot frame)
    {
        lock (routeProgressFusionSync)
        {
            if (activeRoute is not { } route || verifiedPosition is not { Motion: { } from } verified ||
                !ReferenceEquals(verified.Route, route) || GetTrackedRouteMotion() is not { } to ||
                !TryGetBoundedDisplayPosition(route, _routeProgressTracker.Current.CommittedProgressMeters,
                    NavigationClock.UtcNow, out var position, out _)) return false;
            var window = ARRouteBridge.Current;
            if (!string.Equals(window.Algorithm, route.Algorithm, StringComparison.Ordinal) ||
                Math.Abs(window.TotalDistanceMeters - route.TotalDistanceMeters) > 0.5 ||
                window.RouteGeometryFingerprint != route.GeometryFingerprint ||
                window.DestinationVersion != activeDestinationVersion ||
                !CanRetainWalkingWindow(route, position.ProgressMeters, window) ||
                !RouteAnchorRecoveryPolicy.TryRebaseWindow(window, frame, from, to,
                    NavigationClock.UtcNow, out var points, out var placement)) return false;
            ARRouteBridge.Publish(points, window.Algorithm, window.TotalDistanceMeters,
                window.NavigationState.VisualKind, window.NavigationState.WindowStartProgressMeters,
                window.NavigationState.SourceSegmentIndex, placement,
                routeGeometryFingerprint: route.GeometryFingerprint, destinationVersion: activeDestinationVersion);
            BindMldPublishedWindow(route, frame);
            BindAStarPublishedWindow(route, frame);
            AndroidLog.Info("RescuAR-AnchorRecovery",
                $"GROUND_HANDOFF_RETAINED oldReference={window.Placement.GroundReference}; " +
                $"newReference={placement.GroundReference}; worldPositionsPreserved=True; " +
                $"observationAgeMs={(NavigationClock.UtcNow - verified.At).TotalMilliseconds:F0}.");
            return true;
        }
    }

    private bool CompleteGroundHandoffAwaitingPosition()
    {
        ARRouteBridge.Clear();
        approachRoutePreviewPublished = false;
        AndroidLog.Info("RescuAR-AnchorRecovery",
            "GROUND_HANDOFF_COMPLETE: floor is ready; stale geometry cleared; waiting for a verified route position.");
        return true;
    }

    private bool HoldWalkingLineIfUnqualified()
    {
        lock (routeProgressFusionSync)
        {
            if (activeRoute is not { } route || !RouteWalkingLinePolicy.RequiresWalkingLine(route))
            {
                lastFloorWalkingLine = null;
                return false;
            }
            var progress = _routeProgressTracker.Current;
            bool positioned = TryGetObservedDisplayPosition(route, out var display);
            double position = positioned
                ? display.ProgressMeters : progress.CommittedProgressMeters;
            double walkingWindow = RouteWalkingLinePolicy.GetWalkableWindowMeters(route, position,
                LocalArNavigationPolicy.ApproachWindowMeters);
            bool hasWalkingLine = walkingWindow > 0;
            var window = ARRouteBridge.Current;
            bool diagnostic = IsIndoorRouteTestModeEnabled;
            double alignmentWindow = hasWalkingLine && positioned && !diagnostic
                ? GetAlignedWalkingWindow(route, display, LocalArNavigationPolicy.MaximumVisibleWindowMeters)
                : 0;
            bool canShow = hasWalkingLine && (diagnostic || alignmentWindow > 0);
            WalkingLineKind kind = RouteWalkingLinePolicy.GetWalkingLineKind(route, position);
            var state = (route, activeDestinationVersion, hasWalkingLine, canShow, kind);
            if (lastFloorWalkingLine != state)
            {
                lastFloorWalkingLine = state;
                string eventName = IsMldRoute(route) ? "NAV_MLD_WALKING_LINE" : "NAV_ASTAR_WALKING_LINE";
                AndroidLog.Info(ProgressLogTag,
                    $"{eventName} trip={activeDestinationVersion}; kind={kind}; " +
                    $"floorEligible={canShow}; mapped={hasWalkingLine}; progress={position:F2}m; " +
                    $"walkingWindow={walkingWindow:F2}m; alignmentWindow={alignmentWindow:F2}m.");
            }
            if (!canShow || window.IsAvailable &&
                (!CanRetainMappedGeometry(route, position, window) ||
                    !diagnostic && DistanceToWindowEnd(position, window) > alignmentWindow + .01))
                ClearWalkingLine(hasWalkingLine ? "mapped walking alignment uncertain" : "mapped walking line unavailable");
            return !canShow;
        }
    }

    private bool CanRetainWalkingWindow(RouteResult route, double progress, ARRouteBridge.RouteSnapshot window)
    {
        if (!CanRetainMappedGeometry(route, progress, window)) return false;
        if (!RouteWalkingLinePolicy.RequiresWalkingLine(route) || IsIndoorRouteTestModeEnabled) return true;
        if (!RouteDisplayProgressPolicy.TryAtDistance(route, progress, out var position)) return false;
        double limit = GetAlignedWalkingWindow(route, position, LocalArNavigationPolicy.MaximumVisibleWindowMeters);
        return limit > 0 && DistanceToWindowEnd(progress, window) <= limit + .01;
    }

    private bool CanRetainMappedGeometry(RouteResult route, double progress, ARRouteBridge.RouteSnapshot window) =>
        !RouteWalkingLinePolicy.RequiresWalkingLine(route) ||
        (window.IsAvailable && window.NavigationState.VisualKind == RouteVisualKind.RouteWindow &&
            window.RouteGeometryFingerprint == route.GeometryFingerprint && window.DestinationVersion == activeDestinationVersion &&
            RouteWalkingLinePolicy.CanRetainWalkingWindow(route, progress,
                window.NavigationState.WindowStartProgressMeters, window.Points[^1].DistanceFromWindowStartMeters));

    private static double DistanceToWindowEnd(double progress, ARRouteBridge.RouteSnapshot window) =>
        window.NavigationState.WindowStartProgressMeters + window.Points[^1].DistanceFromWindowStartMeters - progress;

    private RouteWalkingAlignmentPolicy.Owner GetWalkingAlignmentOwner(RouteResult route, RouteBacktrackingPolicy.TrackedMotion motion) =>
        new(route, activeDestinationVersion, _headingAlignmentService.CalibrationRevision,
            motion.Session, motion.TrackingEpoch, motion.WorldFrame);

    private bool HasWalkingAlignmentSupport(RouteResult route, RouteBacktrackingPolicy.TrackedMotion motion, DateTimeOffset now) =>
        !RouteWalkingLinePolicy.RequiresWalkingLine(route) || IsIndoorRouteTestModeEnabled ||
        !arPositionObservationHeld && !_gpsPdrFusionPolicy.IsRouteIdentitySuspended && !lastOffRouteCandidate &&
        walkingAlignment.IsSupported(GetWalkingAlignmentOwner(route, motion), now);

    private double GetAlignedWalkingWindow(RouteResult route, RouteDisplayProgressPolicy.DisplayPosition position, double requestedMeters)
    {
        var now = NavigationClock.UtcNow;
        return GetTrackedRouteMotion() is { } motion &&
            _routeDisplayProgressPolicy.TryGetRegisteredReference(route, position.RoadCoordinate, now, motion, out var reference)
            ? LimitWalkingWindowForAlignment(route, requestedMeters, motion, reference, now)
            : 0;
    }

    private double LimitWalkingWindowForAlignment(RouteResult route, double requestedMeters,
        RouteBacktrackingPolicy.TrackedMotion motion, RouteDisplayProgressPolicy.RegisteredReference reference, DateTimeOffset now)
    {
        if (!RouteWalkingLinePolicy.RequiresWalkingLine(route) || IsIndoorRouteTestModeEnabled) return requestedMeters;
        if (!HasWalkingAlignmentSupport(route, motion, now) || _headingAlignmentService.LastResult is not { } heading) return 0;
        double dx = motion.X - reference.WorldX, dz = motion.Z - reference.WorldZ;
        return RouteWalkingAlignmentPolicy.LimitWindow(requestedMeters, heading.MaxSampleDeviationDegrees,
            Math.Sqrt(dx * dx + dz * dz));
    }

    private void ClearWalkingLine(string reason = "mapped walking line unavailable")
    {
        if (ARRouteBridge.Current.IsAvailable || MldGuidanceBridge.Current.AllowsPath)
        {
            MldGuidanceBridge.Suppress(reason);
            ARCameraSpatialController.SetRouteRenderingEnabled(false, reason);
        }
        if (ARRouteBridge.Current.IsAvailable) ARRouteBridge.Clear();
        lastRegisteredPublication = null;
        aStarPreviewOwner = null;
        _verifiedRouteWindowHoldPolicy.Reset();
        approachRoutePreviewPublished = false;
    }

    private bool HasCurrentGuidancePosition(RouteProgressTracker.ProgressSnapshot progress, DateTimeOffset now) =>
        !progress.IsOffRoute && !lastOffRouteCandidate && !positionObservationHeld &&
        !_gpsPdrFusionPolicy.IsRouteIdentitySuspended &&
        lastGpsConfidence >= GpsPdrFusionPolicy.GpsConfidence.Medium &&
        latestGpsTimestampForRouting is { } gpsAt && now >= gpsAt && now - gpsAt <= TimeSpan.FromSeconds(5);

    private bool TryShowGeographicRecoveryGuidance(RouteResult? route, long trip)
    {
        PedestrianTurnGuidanceService.TurnGuidanceSnapshot guidance;
        bool currentPosition;
        lock (routeProgressFusionSync)
        {
            var progress = _routeProgressTracker.Current;
            if (route is null || !ReferenceEquals(route, activeRoute) ||
                activeDestinationVersion != trip || NavigationDestinationBridge.Current.Version != trip ||
                !pageIsVisible || cameraMapWindowStopped || currentCameraModuleView != CameraModuleViewMode.ArCamera ||
                dynamicRerouteInProgress || routeHazardBlocksGuidance || emergencyAdvisoryVisible || safeZoneConfirmed ||
                !progress.HasRoute || !progress.HasProgress ||
                !RouteDisplayProgressPolicy.TryAtDistance(route, progress.CommittedProgressMeters,
                    out var position)) return false;
            guidance = _turnGuidanceService.Evaluate(route, position.ProgressMeters, position.SegmentIndex)
                with { RemainingRouteMeters = progress.RemainingMeters };
            currentPosition = HasCurrentGuidancePosition(progress, NavigationClock.UtcNow);
        }
        if (!guidance.IsAvailable) return false;
        ApplyPrototypeTurnGuidance(guidance, positionStatus: currentPosition
            ? "Distance is approximate" : "Position uncertain · distance held", positionHeld: !currentPosition);
        SetTurnGuidanceVisible(true);
        return true;
    }
}
