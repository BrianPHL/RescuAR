using RescuAR.AR;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.State;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private void RefreshRouteObstructionControl(long trip, bool showControls)
    {
        var obstruction = ARCameraSpatialController.GetRouteObstruction(trip);
        var route = ARRouteBridge.Current;
        bool routeWindow = route.IsAvailable && route.DestinationVersion == trip &&
            route.NavigationState.VisualKind == RouteVisualKind.RouteWindow;
        bool relativeCue = ARUserRelativeChevronBridge.IsAvailable(trip);
        routeObstructionPanel.IsVisible = showControls && (routeWindow || relativeCue || obstruction.BlocksGuidance);
        if (!routeObstructionPanel.IsVisible) return;

        string message = obstruction.Status switch
        {
            ARRouteObstructionStatus.DepthBlocked => "Possible obstruction ahead. Stop where safe and check the path.",
            ARRouteObstructionStatus.ManualBlocked => "AR paused. Check the path before resuming.",
            ARRouteObstructionStatus.ThermalPause => "AR paused while the device cools. Use the 2D Map.",
            ARRouteObstructionStatus.Unavailable => "Obstacle checks unavailable.",
            ARRouteObstructionStatus.Inactive when relativeCue => "Obstacle checks unavailable for this cue.",
            _ => string.Empty
        };
        routeObstructionLabel.Text = message;
        routeObstructionLabel.IsVisible = !string.IsNullOrEmpty(message);
        routeObstructionButton.IsVisible = obstruction.Status != ARRouteObstructionStatus.DepthBlocked;
        routeObstructionButton.Text = obstruction.ManualHold ? "Resume AR" : "Path blocked";
    }

    private void OnRouteObstructionClicked(object? sender, EventArgs e)
    {
        var destination = NavigationDestinationBridge.Current;
        if (!destination.IsAvailable || destination.Version != activeDestinationVersion ||
            currentCameraModuleView != CameraModuleViewMode.ArCamera)
            return;

        var obstruction = ARCameraSpatialController.GetRouteObstruction(destination.Version);
        if (obstruction.Status == ARRouteObstructionStatus.DepthBlocked) return;
        ARCameraSpatialController.SetManualRouteObstruction(destination.Version, !obstruction.ManualHold);
        if (!obstruction.ManualHold) ClearRelativeChevronCue(requireFreshFix: true);
        RefreshArTrackingStatusBanner();
    }
}
