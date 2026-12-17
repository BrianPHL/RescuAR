using RescuAR.AR;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Timing;
using RescuAR.Navigation.State;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private static bool ForceOfflineRouterForFieldTest()
    {
#if ANDROID && RESCUAR_DIAGNOSTICS
        try
        {
            return string.Equals(Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Intent?.GetStringExtra(
                "rescuar.navigation.provider"), "astar", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
#else
        return false;
#endif
    }

    private readonly NavigationRecoveryPolicy navigationRecovery = new();
    private (long Trip, bool Allowed, NavigationBlockers Blockers, NavigationBlockers Dominant,
        long Epoch, long World, RouteWalkingLineEvidenceStatus WalkingLineEvidence)? lastNavigationQuality;
    private long lastNavigationQualityAt;

    private ARGuidanceConfidencePolicy.GuidanceConfidenceSnapshot PresentNavigationQuality(
        ARGuidanceConfidencePolicy.GuidanceConfidenceSnapshot confidence,
        ARRouteBridge.RouteSnapshot window, ARCameraPoseBridge.SpatialSnapshot frame,
        bool headingTrusted, bool gpsFresh)
    {
        if (!pageIsVisible || cameraMapWindowStopped || currentCameraModuleView != CameraModuleViewMode.ArCamera ||
            !NavigationDestinationBridge.Current.IsAvailable || safeZoneConfirmed)
        {
            navigationRecovery.Reset();
            return confidence;
        }
        long monoNow = Environment.TickCount64;
        var route = activeRoute;
        var walkingLineEvidence = route?.WalkingLineEvidenceStatus ?? RouteWalkingLineEvidenceStatus.NotApplicable;
        var blockers = NavigationBlockers.None;
        if (route is null) blockers |= NavigationBlockers.Route;
        if (!ARCameraPresentationPolicy.HasRecentPresentation(ARRenderGenerationBridge.Current, monoNow))
            blockers |= NavigationBlockers.CameraPresentation;
        if (!frame.IsFresh || !frame.IsTracking || !frame.Pose.IsTracking) blockers |= NavigationBlockers.Tracking;
        if (!gpsFresh || lastGpsConfidence < GpsPdrFusionPolicy.GpsConfidence.Medium) blockers |= NavigationBlockers.Gps;
        if (!headingTrusted) blockers |= NavigationBlockers.Heading;
        if (!frame.Anchor.IsAvailable) blockers |= NavigationBlockers.Ground;
        if (positionObservationHeld || arPositionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended) blockers |= NavigationBlockers.Position;
        if (walkingLineEvidence == RouteWalkingLineEvidenceStatus.Pending)
            blockers |= NavigationBlockers.WalkingLinePending;
        else if (lastFloorWalkingLine is { Aligned: false } line &&
            ReferenceEquals(line.Route, route) && line.Trip == activeDestinationVersion)
            blockers |= line.Mapped ? NavigationBlockers.Registration : NavigationBlockers.WalkingLine;
        else if (!window.IsAvailable || _routeDisplayProgressPolicy.RegistrationSupportedAt is null)
            blockers |= NavigationBlockers.Registration;
        if (!confidence.AllowsRouteGeometry && blockers == NavigationBlockers.None) blockers |= NavigationBlockers.Geometry;
        var heading = _headingAlignmentService.LastResult;
        var activeBlockers = confidence.AllowsRouteGeometry ? blockers & NavigationBlockers.CameraPresentation : blockers;
        var recovery = navigationRecovery.Evaluate(activeDestinationVersion, activeBlockers, monoNow,
            headingNeedsMovementEvidence: heading is { RequiresMovementValidation: true },
            walkingLineEvidence: walkingLineEvidence);
        if (!confidence.AllowsRouteGeometry && !routeHazardBlocksGuidance && !lowLightFallbackActive &&
            (recovery.RecommendMap ||
             (activeBlockers & (NavigationBlockers.Registration | NavigationBlockers.WalkingLinePending)) != 0))
            confidence = confidence with { DisplayMessage = recovery.Message };
        // GPS and compass repeatability do not certify a surveyed walking line.
        if (confidence.AllowsRouteGeometry && confidence.State == ARGuidanceConfidencePolicy.GuidanceConfidenceState.Full)
            confidence = confidence with { State = ARGuidanceConfidencePolicy.GuidanceConfidenceState.Degraded,
                DisplayMessage = "Approximate route — follow the street and marked walking access" };

        var signature = (activeDestinationVersion, confidence.AllowsRouteGeometry, activeBlockers,
            recovery.DominantBlocker, frame.TrackingEpoch, frame.WorldFrame, walkingLineEvidence);
        if (signature != lastNavigationQuality || monoNow - lastNavigationQualityAt >= 5000)
        {
            lastNavigationQuality = signature;
            lastNavigationQualityAt = monoNow;
            var reading = latestRouteStartupReading;
            long skew = -1;
            bool paired = reading?.AcquisitionMonotonicMilliseconds is { } acquired &&
                ARCameraPoseBridge.TryGetObservationFrame(acquired, monoNow, out _, out skew);
            var rendered = ARRouteRenderer.Visibility;
            AndroidLog.Info("RescuAR-NavigationQuality",
                $"NAV_QUALITY trip={activeDestinationVersion}; algorithm='{route?.Algorithm ?? "none"}'; " +
                $"allowed={confidence.AllowsRouteGeometry}; blockers={activeBlockers}; recoverySec={recovery.Seconds:F1}; " +
                $"firstBlocker={recovery.FirstBlocker}; dominantBlocker={recovery.DominantBlocker}; dominantSec={recovery.DominantSeconds:F1}; " +
                $"gpsProvider={reading?.Provider ?? "none"}; gpsAccuracy={reading?.AccuracyMeters:F2}; " +
                $"gpsAgeMs={(reading is null ? -1 : (NavigationClock.UtcNow - reading.ObservationTime).TotalMilliseconds):F0}; " +
                $"nativeClock={reading?.AcquisitionMonotonicMilliseconds is not null}; paired={paired}; poseSkewMs={skew}; " +
                $"headingSource={heading?.Source ?? "none"}; headingTrusted={headingTrusted}; " +
                $"headingNeedsMovementEvidence={heading?.RequiresMovementValidation}; headingDecision={lastLoggedHeadingDisposition}; " +
                $"registration={_routeDisplayProgressPolicy.LastRegistrationDecision.State}; " +
                $"geographicHeld={positionObservationHeld}; arObservationHeld={arPositionObservationHeld}; " +
                $"epoch={frame.TrackingEpoch}; world={frame.WorldFrame}; ground={frame.Anchor.ReferenceGeneration}; " +
                $"renderRoot={rendered.RootEnabled}; enabledChevrons={rendered.EnabledMarks}; guideEnabled={rendered.GuideEnabled}; " +
                $"inFront={rendered.InFrontMarks}; " +
                $"viewport={rendered.ViewportMidpoints}; routeVersion={window.Version}; " +
                $"walkingLineEvidence={walkingLineEvidence}; appDataset={NavigationDataBootstrap.DatasetId}; " +
                $"routeDataVersion={route?.Provenance.DataVersion ?? "unreported"}.");
        }
        return confidence;
    }
}
