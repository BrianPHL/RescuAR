using Microsoft.Maui.Dispatching;
using RescuAR.AR;
using RescuAR.MAUI.Services;
using RescuAR.MAUI.Services.Navigation;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private const int CameraRecoveryCoverZIndex = 20;
    private const int CameraStartupCoverZIndex = 70;
    private readonly CameraStartupState cameraStartupState = new();
    private CameraStartupPresentation? lastCameraStartupPresentation;
    private IDispatcherTimer? cameraStartupTimer;
    private long? cameraStartupWaitingSince;

    private bool IsCameraRecoveryCovered => lastCameraStartupPresentation is { IsRecovery: true };

    private void RefreshCameraStartupPresentation()
    {
        if (Dispatcher.IsDispatchRequired) { Dispatcher.Dispatch(RefreshCameraStartupPresentation); return; }
        bool active = pageIsVisible && !cameraMapWindowStopped && currentCameraModuleView != CameraModuleViewMode.Map2D;
        long now = Environment.TickCount64;
        if (active) cameraStartupWaitingSince ??= now;

        var lifecycle = _arCoreService.LifecycleSnapshot;
        string? failure = CameraStartupPresentation.GetFailureMessage(lifecycle, cameraPipelineTerminalFailureVisible);
        var generation = ARRenderGenerationBridge.Current;
        var presentation = cameraStartupState.Update(active,
            lifecycle.State == ArCoreLifecycleState.Running && !_arCoreService.IsSessionPaused,
            ARCameraPresentationPolicy.HasRecentPresentation(generation, now),
            new CameraStartupRun(generation.SessionGeneration, generation.GraphicsGeneration),
            TimeSpan.FromMilliseconds(cameraStartupWaitingSince.HasValue ? Math.Max(0, now - cameraStartupWaitingSince.Value) : 0), failure, now);

        bool recoveryChanged = IsCameraRecoveryCovered != presentation.IsRecovery;
        if (active && !presentation.Visible && lastCameraStartupPresentation is not { Visible: false })
            LogCameraStartupPresentation(generation, IsCameraRecoveryCovered);
        if (lastCameraStartupPresentation != presentation)
        {
            lastCameraStartupPresentation = presentation;
            // During recovery, cover the frozen compositor while leaving route
            // instructions, hazards and map controls above the opaque surface.
            cameraStartupOverlay.ZIndex = presentation.IsRecovery ? CameraRecoveryCoverZIndex : CameraStartupCoverZIndex;
            cameraStartupOverlay.IsVisible = presentation.Visible;
            cameraStartupSpinner.IsRunning = presentation.Busy;
            cameraStartupTitle.Text = presentation.Title ?? string.Empty;
            cameraStartupMessage.Text = presentation.Message ?? string.Empty;
        }
        if (recoveryChanged && active && currentCameraModuleView == CameraModuleViewMode.ArCamera)
            RefreshArTrackingStatusBanner();
        if (!presentation.Visible) cameraStartupWaitingSince = null;
        if (!active)
        {
            cameraStartupTimer?.Stop();
            cameraStartupWaitingSince = null;
            return;
        }

        if (cameraStartupTimer is null)
        {
            cameraStartupTimer = Dispatcher.CreateTimer();
            cameraStartupTimer.IsRepeating = true;
            cameraStartupTimer.Tick += (_, _) => RefreshCameraStartupPresentation();
        }
        TimeSpan interval = TimeSpan.FromMilliseconds(!presentation.Visible || presentation.Busy ? 250 : 1000);
        if (cameraStartupTimer.Interval != interval) cameraStartupTimer.Interval = interval;
        if (!cameraStartupTimer.IsRunning) cameraStartupTimer.Start();
    }
}
