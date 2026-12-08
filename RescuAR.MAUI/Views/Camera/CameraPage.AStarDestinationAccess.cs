using RescuAR.AR;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.State;
using RescuAR.Navigation.Timing;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private bool TryShowAStarDestinationAccess(RouteResult? route)
    {
        lock (routeProgressFusionSync)
        {
            var destination = NavigationDestinationBridge.Current;
            var progress = _routeProgressTracker.Current;
            if (route is null || !ReferenceEquals(activeRoute, route) || !destination.IsAvailable ||
                activeDestinationVersion != destination.Version || !pageIsVisible || cameraMapWindowStopped ||
                currentCameraModuleView == CameraModuleViewMode.FloodDepth ||
                _activeRouteUsesCustom2DOrigin || routeHazardBlocksGuidance || emergencyAdvisoryVisible ||
                dynamicRerouteInProgress || safeZoneConfirmed || !progress.HasRoute || !progress.HasProgress ||
                latestRouteStartupReading is not { } reading ||
                !AStarDestinationAccessPolicy.ShouldShow(route, destination.Coordinate, progress.RemainingMeters,
                    reading.Coordinate, reading.AccuracyMeters, reading.ObservationTime, NavigationClock.UtcNow,
                    positionObservationHeld || _gpsPdrFusionPolicy.IsRouteIdentitySuspended))
                return false;
        }

        ARRoadApproachBridge.Clear("final approach is not mapped");
        locatorConfirmation.Reset();
        routeLocatorPanel.IsVisible = false;
        arrivalNoticeCategory = "ASTAR_DESTINATION_ACCESS_UNMAPPED";
        if (!string.IsNullOrEmpty(_lastSpokenInstruction)) CancelCameraInstructionSpeech();
        SetTurnGuidanceStyle(correctiveGuidance: false);
        turnDirectionIconLabel.Source = "lucide_map_teal.png";
        turnInstructionLabel.Text = "Mapped route ends before the destination";
        turnDistanceLabel.Text = "Use marked pedestrian access or ask staff for the entrance.";
        SetTurnGuidanceVisible(true);
        LogNavigationUiState();
        return true;
    }
}
