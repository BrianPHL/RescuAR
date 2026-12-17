namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
#if ANDROID
    private long cameraSurfaceVisibilityRevision;
#endif

    private void SetCameraSurfaceVisibility(bool visible)
    {
#if ANDROID
        long revision = ++cameraSurfaceVisibilityRevision;
        if (evergineView.Handler is RescuAR.MAUI.Evergine.EvergineViewHandler handler)
        {
            if (visible)
                handler.ResumePresentation();
            else if (evergineView.IsVisible)
            {
                // The map is already on screen. Leave the native surface
                // attached until its in-flight presentation has finished.
                _ = HideCameraSurfaceAtFrameBoundaryAsync(handler, revision);
                return;
            }
        }
#endif
        evergineView.IsVisible = visible;
    }

#if ANDROID
    private async Task HideCameraSurfaceAtFrameBoundaryAsync(
        RescuAR.MAUI.Evergine.EvergineViewHandler handler, long revision)
    {
        await handler.SuspendPresentationAtFrameBoundaryAsync().ConfigureAwait(false);
        Dispatcher.Dispatch(() =>
        {
            if (revision != cameraSurfaceVisibilityRevision) return;
            if (ReferenceEquals(evergineView.Handler, handler) || evergineView.Handler is null)
                evergineView.IsVisible = false;
            else
                SetCameraSurfaceVisibility(false);
        });
    }
#endif
}
