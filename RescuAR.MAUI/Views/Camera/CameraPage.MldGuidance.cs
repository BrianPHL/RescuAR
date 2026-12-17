using RescuAR.Navigation.Timing;
using RescuAR.AR;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.State;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private RouteResult? watchedMldWalkingLineRoute;

    private void WatchMldWalkingLineEvidence(RouteResult route, long trip)
    {
        if (!route.HasPendingWalkingLineEvidence) return;
        if (Dispatcher.IsDispatchRequired)
        {
            Dispatcher.Dispatch(() => WatchMldWalkingLineEvidence(route, trip));
            return;
        }
        if (ReferenceEquals(watchedMldWalkingLineRoute, route) || !pageIsVisible ||
            cameraMapWindowStopped || currentCameraModuleView != CameraModuleViewMode.ArCamera ||
            !ReferenceEquals(activeRoute, route) || activeDestinationVersion != trip)
            return;

        watchedMldWalkingLineRoute = route;
        _ = RefreshWhenMldWalkingLineIsReadyAsync(route, trip);
    }

    private async Task RefreshWhenMldWalkingLineIsReadyAsync(RouteResult route, long trip)
    {
        await route.WaitForWalkingLineEvidenceAsync(CancellationToken.None);
        Dispatcher.Dispatch(() =>
        {
            if (ReferenceEquals(watchedMldWalkingLineRoute, route)) watchedMldWalkingLineRoute = null;
            if (pageIsVisible && !cameraMapWindowStopped && !safeZoneConfirmed &&
                currentCameraModuleView == CameraModuleViewMode.ArCamera &&
                activeDestinationVersion == trip && NavigationDestinationBridge.Current.Version == trip &&
                ReferenceEquals(activeRoute, route))
                RefreshArTrackingStatusBanner();
        });
    }

    private ARGuidanceConfidencePolicy.GuidanceConfidenceSnapshot ResolveMldPresentation(
        ARGuidanceConfidencePolicy.GuidanceConfidenceSnapshot confidence, ARRouteBridge.RouteSnapshot window,
        ARCameraPoseBridge.SpatialSnapshot frame)
    {
        if (activeRoute is not { } route || !IsMldRoute(route)) return confidence;
        if (positionObservationHeld)
            confidence = confidence with { AllowsRouteGeometry = false,
                State = ARGuidanceConfidencePolicy.GuidanceConfidenceState.Recovery,
                DisplayMessage = "Position uncertain — follow text guidance" };
        else if (confidence.AllowsRouteGeometry)
            confidence = confidence with {
                State = ARGuidanceConfidencePolicy.GuidanceConfidenceState.Degraded,
                DisplayMessage = "Approximate route placement — GPS accuracy applies" };
        var decision = MldGuidanceBridge.Publish(route, activeDestinationVersion,
            _headingAlignmentService.CalibrationRevision, window, frame, confidence.AllowsRouteGeometry &&
                pageIsVisible && currentCameraModuleView == CameraModuleViewMode.ArCamera,
            confidence.DisplayMessage, routeHazardBlocksGuidance, safeZoneConfirmed);
        return confidence with { AllowsRouteGeometry = decision.AllowsPath, DisplayMessage = decision.Message,
            State = confidence.AllowsRouteGeometry && !decision.AllowsPath
                ? ARGuidanceConfidencePolicy.GuidanceConfidenceState.Recovery : confidence.State };
    }

    private void BindMldPublishedWindow(RouteResult route, ARCameraPoseBridge.SpatialSnapshot frame)
    {
        if (!IsMldRoute(route)) return;
        MldGuidanceBridge.RebindPublishedWindow(route, activeDestinationVersion,
            _headingAlignmentService.CalibrationRevision, ARRouteBridge.Current, frame,
            routeHazardBlocksGuidance, routeHazardNotice);
    }

    private bool MldPathIsCurrent() => activeRoute is { } route && IsMldRoute(route) &&
        MldGuidanceBridge.CanRenderPath(ARRouteBridge.Current, ARCameraPoseBridge.CurrentFrame,
            NavigationDestinationBridge.Current.Version);

    // Computed MLD guidance uses the mapped window and its route chevrons.
    // An independent nearest-road/destination arrow must not replace it.
    private bool TryShowMldRecoveryState()
    {
        if (activeRoute is not { } route || !IsMldRoute(route)) return false;
        ARRoadApproachBridge.Clear("computed MLD route owns navigation cues");
        if (MldPathIsCurrent()) return false;
        routeLocatorIcon.IsVisible = false;
        routeLocatorPanel.IsVisible = false;
        return true;
    }

    // Heading and floor readiness can complete after the GPS observation was
    // accepted in either view. Both providers must bind that observation once
    // AR is ready; waiting for another GPS sample can leave A* unpublished.
    private void TryPublishReadyRouteWindow(RouteResult route, string reason)
    {
        if (!pageIsVisible || cameraMapWindowStopped ||
            currentCameraModuleView != CameraModuleViewMode.ArCamera) return;
        lock (routeProgressFusionSync)
        {
            var accepted = acceptedGpsPosition;
            if (accepted is null || !ReferenceEquals(accepted.Route, route) ||
                !ReferenceEquals(activeRoute, route) || safeZoneConfirmed || dynamicRerouteInProgress ||
                positionObservationHeld || arPositionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended ||
                !HasCurrentRouteHeading() || latestRouteStartupReading is not { } reading ||
                accepted.Reading.ObservationTime != reading.ObservationTime || latestGpsTimestampForRouting != reading.ObservationTime ||
                lastGpsConfidence < GpsPdrFusionPolicy.GpsConfidence.Medium || lastGpsReliabilityWeight < .35)
                return;
            if (verifiedPosition?.Motion is { } old && GetTrackedRouteMotion() is { } current &&
                (!old.IsContinuousWith(current) ||
                 Math.Abs(Math.IEEERemainder(old.YawDegrees - current.YawDegrees, 360)) >= .001))
            {
                _routeDisplayProgressPolicy.Reset();
                LogReplayPolicyReset("ready route changed tracking frame or heading", registration: true);
                verifiedPosition = null;
                lastRegisteredPublication = null;
            }
            ObserveVerifiedGpsPosition(route, accepted.Update, accepted.Reading);
            if (verifiedPosition is not { } verified || verified.At != accepted.Reading.ObservationTime) return;

            // Reuse the qualified GPS match. Placement still uses the live
            // registered pose, and this refresh cannot add a progress sample.
            var match = accepted.Update;
            long previousWindow = ARRouteBridge.Current.Version;
            bool published = arRouteVisualMode == ArRouteVisualMode.RoadFollowingLong
                ? TryPublishMovingRouteWindow(route, match, reason)
                : TryPublishApproachToRouteVisual(route, match, reason);
            if (previousWindow != ARRouteBridge.Current.Version)
                LogDetailedDebug(ProgressLogTag, $"NAV_ROUTE_READY sample={reading.ObservationTime.ToUnixTimeMilliseconds()}; " +
                $"trip={activeDestinationVersion}; algorithm='{route.Algorithm}'; published={published}; source='{reason}'.");
        }
    }
}
