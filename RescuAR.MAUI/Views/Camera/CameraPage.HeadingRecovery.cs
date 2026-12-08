using RescuAR.AR;
using RescuAR.Diagnostics;
using RescuAR.MAUI.Services.Location;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.State;
using RescuAR.Navigation.Timing;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private async Task RecoverRouteHeadingAsync(RouteResult route, LocationReading reading)
    {
        long trip = activeDestinationVersion;
        var cancellationToken = routeProgressCancellation?.Token ?? CancellationToken.None;
        try
        {
            var candidate = await _headingAlignmentService.CaptureAsync(reading.Coordinate,
                reading.AltitudeMeters, cancellationToken);
            lock (routeProgressFusionSync)
            {
                var frame = ARCameraPoseBridge.CurrentFrame;
                if (cancellationToken.IsCancellationRequested || !pageIsVisible || cameraMapWindowStopped ||
                    safeZoneConfirmed || dynamicRerouteInProgress || routeHazardBlocksGuidance ||
                    currentCameraModuleView != CameraModuleViewMode.ArCamera || _arCoreService.IsSessionPaused ||
                    activeDestinationVersion != trip || NavigationDestinationBridge.Current.Version != trip ||
                    !ReferenceEquals(route, activeRoute) ||
                    candidate is not { IsAvailable: true, IsStable: true, RequiresMovementValidation: false } heading ||
                    _headingAlignmentService.LastResult != heading ||
                    !frame.IsFresh || !frame.IsTracking || !frame.Pose.IsTracking ||
                    heading.SessionGeneration != frame.Generation.SessionGeneration ||
                    heading.TrackingEpoch != frame.TrackingEpoch || heading.WorldFrame != frame.WorldFrame)
                    return;

                lastHeadingAlignment = heading;
                activeMapToArYawDegrees = heading.MapToArYawDegrees;
                pendingInitialRoute = null;
                routeStartupFailureMessage = null;
                ResetArRouteVisualMode("AR heading recovered; require fresh road-entry observations");
                initialRoadApproachPending = true;
                roadEntryConfirmation.Reset();
                TryPublishReadyRouteWindow(route, "AR/HEADING-RECOVERED");
            }
            AndroidLog.Info(HeadingLogTag, "AR heading recovered without recalculating the geographic route.");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            AndroidLog.Warn(HeadingLogTag, "AR heading recovery deferred: " +
                DiagnosticPrivacyPolicy.FormatException(exception));
        }
    }

    private void TryResetExpiredNavigationHeading()
    {
        if (!pageIsVisible || cameraMapWindowStopped || safeZoneConfirmed || dynamicRerouteInProgress ||
            routeRequestInProgress || currentCameraModuleView != CameraModuleViewMode.ArCamera ||
            !_arCoreService.IsInitialized || _arCoreService.IsSessionPaused ||
            activeRoute is not { } route || navigationSessionStartedAt is not { } startedAt) return;

        lock (routeProgressFusionSync)
        {
            if (!ReferenceEquals(activeRoute, route) || navigationSessionStartedAt != startedAt ||
                !CanApplyRouteRequest(activeDestinationVersion, CancellationToken.None)) return;
            var previous = _headingAlignmentService.LastResult;
            if (!_headingAlignmentService.TryPrepareForNavigationRoute(route, startedAt,
                    routeStartupPublishedVersion >= 0)) return;
            lastHeadingAlignment = null;
            _headingRevalidationPolicy.Reset("navigation frame heading acquisition");
            _pdrHeadingSmoother.Reset();
            _routeDisplayProgressPolicy.Reset();
            LogReplayPolicyReset("navigation heading reacquisition", registration: true);
            verifiedPosition = null;
            lastRegisteredPublication = null;
            _verifiedRouteWindowHoldPolicy.Reset();
            approachRoutePreviewPublished = false;
            MldGuidanceBridge.Suppress("navigation heading acquisition");
            ARRouteBridge.Clear();
            ARCameraSpatialController.SetRouteRenderingEnabled(false, "acquiring a fresh navigation heading");
            nextHeadingRetryAt = NavigationClock.UtcNow;
            AndroidLog.Info(HeadingLogTag,
                $"NAV_HEADING_REACQUIRE trip={activeDestinationVersion}; algorithm='{route.Algorithm}'; " +
                $"previousSource={previous?.Source}; previousCalibrationAt={previous?.Timestamp:O}; " +
                $"tripStartedAt={startedAt:O}; geographicProgressRetained=True.");
        }
    }
}
