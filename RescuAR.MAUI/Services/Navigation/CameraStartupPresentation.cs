using RescuAR.MAUI.Services;

namespace RescuAR.MAUI.Services.Navigation;

internal readonly record struct CameraStartupPresentation(bool Visible, bool Busy, string Title, string Message,
    bool IsRecovery = false)
{
    public static string? GetFailureMessage(ArCoreLifecycleSnapshot lifecycle, bool terminalPipelineFailure)
    {
        // The view can request startup before Android attaches its surface or
        // resumes the Activity. Those prerequisites can arrive on the next callback.
        if (!terminalPipelineFailure && lifecycle.Failure.Classification == ArCoreFailureClassification.Recoverable &&
            lifecycle.Failure.Code is ArCoreFailureCode.GraphicsUnavailable or
                ArCoreFailureCode.ActivityUnavailable or ArCoreFailureCode.AvailabilityPending)
            return null;

        if (!terminalPipelineFailure && lifecycle.State != ArCoreLifecycleState.Faulted &&
            lifecycle.Failure.Classification != ArCoreFailureClassification.Terminal)
            return null;

        return string.IsNullOrWhiteSpace(lifecycle.Failure.Message)
            ? "The camera could not start. Check camera access or switch to 2D Map."
            : lifecycle.Failure.Message;
    }

    public static CameraStartupPresentation Resolve(bool active, bool running, bool cameraReady,
        TimeSpan waiting, string? failure = null)
    {
        if (!active) return default;
        if (!string.IsNullOrWhiteSpace(failure))
            return new(true, false, "Camera unavailable", failure);
        // A visible camera feed does not require ground, heading or route acquisition.
        if (running && cameraReady) return default;
        if (waiting >= TimeSpan.FromSeconds(20))
            return new(true, false, "Camera is taking longer than expected",
                "Check camera access or switch to 2D Map. The live view will appear when ready.");
        return new(true, true, running ? "Preparing camera view…" : "Starting AR camera…",
            "The live view will appear as soon as the camera is ready.");
    }
}

internal readonly record struct CameraStartupRun(long Session, long Graphics)
{
    public bool IsValid => Session > 0 && Graphics > 0;
}

/// <summary>
/// Startup and recovery end on a recent presentation from the current run.
/// Camera textures that never reach the display cannot clear the cover.
/// </summary>
internal sealed class CameraStartupState
{
    private bool hasPresented;
    private long? missingSince;

    public CameraStartupPresentation Update(bool active, bool running, bool recentPresentation,
        CameraStartupRun run, TimeSpan waiting, string? failure = null, long? monotonicNow = null)
    {
        if (!active)
        {
            hasPresented = false;
            missingSince = null;
            return default;
        }

        if (!string.IsNullOrWhiteSpace(failure))
            return new(true, false, "Camera unavailable", failure, IsRecovery: hasPresented);

        if (running && run.IsValid && recentPresentation)
        {
            hasPresented = true;
            missingSince = null;
            return default;
        }

        if (!hasPresented)
            return CameraStartupPresentation.Resolve(active, running, false, waiting);

        if (monotonicNow is long now)
        {
            if (missingSince is null || missingSince > now) missingSince = now;
            if (now - missingSince.Value >= 20_000)
                return new(true, false, "Camera view interrupted",
                    "Switch to 2D Map to continue. The live view will return when ready.", IsRecovery: true);
        }

        return new(true, true, "Recovering camera view…", "Keep the street in view while the camera recovers.",
            IsRecovery: true);
    }
}
