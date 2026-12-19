using System.Numerics;
using RescuAR.AR;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.State;
using RescuAR.Navigation.Timing;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private readonly RouteRelativeCueConfidencePolicy relativeChevronConfidence = new();
    private bool relativeChevronPublished;
    private DateTimeOffset relativeChevronResumeAfter;

    private void ClearRelativeChevronCue(bool requireFreshFix = false)
    {
        lock (routeProgressFusionSync)
        {
            relativeChevronConfidence.Reset();
            if (requireFreshFix) relativeChevronResumeAfter = NavigationClock.UtcNow;
            SetRelativeChevronHidden();
        }
    }

    private void SetRelativeChevronHidden()
    {
        ARUserRelativeChevronBridge.Clear();
        if (!relativeChevronPublished) return;
        relativeChevronPublished = false;
        AndroidLog.Debug(RouteLogTag, "NAV_RELATIVE_CHEVRON visible=False");
    }

    private bool RefreshRelativeChevronCue(ARCameraPoseBridge.SpatialSnapshot frame,
        bool headingTrusted, bool groundGeometryAllowed)
    {
        lock (routeProgressFusionSync)
        {
            var destination = NavigationDestinationBridge.Current;
            var progress = _routeProgressTracker.Current;
            if (activeRoute is not { } route || !destination.IsAvailable ||
                destination.Version != activeDestinationVersion)
            {
                relativeChevronConfidence.Reset();
                SetRelativeChevronHidden();
                return false;
            }

            long monotonicNow = Environment.TickCount64;
            var now = NavigationClock.AtMonotonicMilliseconds(monotonicNow);
            var owner = new RouteRelativeCueConfidencePolicy.Owner(route, destination.Version,
                _headingAlignmentService.CalibrationRevision, frame.Generation.SessionGeneration,
                frame.TrackingEpoch, frame.WorldFrame);
            bool blocked = !pageIsVisible || cameraMapWindowStopped ||
                currentCameraModuleView != CameraModuleViewMode.ArCamera ||
                cameraPipelineTerminalFailureVisible || lowLightFallbackActive ||
                !ARCameraPresentationPolicy.HasRecentPresentation(frame.Generation, monotonicNow) ||
                emergencyAdvisoryVisible || safeZoneConfirmed || dynamicRerouteInProgress ||
                routeHazardBlocksGuidance || IsIndoorRouteTestModeEnabled ||
                ARRouteRenderer.CurrentRoadDiagnosticPlacement.Active ||
                !progress.HasRoute || progress.IsOffRoute || lastOffRouteCandidate ||
                arPositionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended ||
                ARCameraSpatialController.CurrentRouteWorldCorrectionRequest.IsPending ||
                ARCameraSpatialController.GetRouteObstruction(destination.Version).BlocksGuidance ||
                _headingAlignmentService.LastResult is { RequiresMovementValidation: true };
            if (blocked)
            {
                relativeChevronConfidence.Evaluate(owner, now, null, false, false, blocked: true);
                SetRelativeChevronHidden();
                return false;
            }
            if (groundGeometryAllowed ||
                acceptedGpsPosition is not { } accepted || !ReferenceEquals(accepted.Route, route) ||
                !RouteCenterlineCuePolicy.TryGetCue(route, accepted.Update.RawProgressMeters, out var cue))
            {
                relativeChevronConfidence.Reset();
                SetRelativeChevronHidden();
                return false;
            }

            RouteRelativeCueConfidencePolicy.Evidence? evidence = null;
            if (headingTrusted && !positionObservationHeld &&
                accepted.Reading.ObservationTime > relativeChevronResumeAfter &&
                latestGpsTimestampForRouting == accepted.Reading.ObservationTime &&
                accepted.Update.SegmentIndex == cue.SegmentIndex &&
                lastGpsConfidence >= GpsPdrFusionPolicy.GpsConfidence.Medium &&
                lastGpsReliabilityWeight >= 0.35)
            {
                double azimuth = MapToArCoordinates.CalculateArAzimuthDegrees(cue.BearingDegrees, activeMapToArYawDegrees);
                double radians = azimuth * Math.PI / 180;
                evidence = new(accepted.Reading.ObservationTime, accepted.Update,
                    (float)Math.Sin(radians), (float)Math.Cos(radians));
            }

            bool trackingReady = ARCameraPoseBridge.IsCurrentTrackingFrame(frame);
            var decision = relativeChevronConfidence.Evaluate(owner, now, evidence, trackingReady,
                headingTrusted, blocked: false);
            long remainingMs = (long)(decision.ValidUntil - now).TotalMilliseconds;
            if (!trackingReady || !decision.IsVisible || decision.SegmentIndex != cue.SegmentIndex || remainingMs <= 0)
            {
                SetRelativeChevronHidden();
                return false;
            }

            ARUserRelativeChevronBridge.Publish(destination.Version, frame,
                new Vector2(decision.DirectionX, decision.DirectionZ),
                monotonicNow + remainingMs, cue.AvailableMeters);
            if (!relativeChevronPublished)
            {
                relativeChevronPublished = true;
                AndroidLog.Debug(RouteLogTag,
                    $"NAV_RELATIVE_CHEVRON visible=True; trip={destination.Version}; provider={route.Provenance.Provider}; state={decision.State}");
            }
            return true;
        }
    }
}
