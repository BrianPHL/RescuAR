using RescuAR.AR;
using RescuAR.MAUI.Services.Navigation;

internal static class ARCameraPresentationChecks
{
    public static void Run(Action<bool, string> check)
    {
        var previous = ARRenderGenerationBridge.Current;
        bool accepting = ARRenderGenerationBridge.IsAcceptingFrames;
        var generation = new ARRenderGenerationToken(101, 102, 103);
        var metadata = new ARFrameMetadata(generation, 9000, new(103, 0, 1080, 2340))
            { AcquiredAtMonotonicMilliseconds = 1000 };
        ARRenderGenerationBridge.Activate(generation);
        try
        {
            check(ARCameraPresentationPolicy.CanPresent(102, metadata, true, 1000),
                "a fresh current camera frame permits AR scene presentation");
            check(!ARCameraPresentationPolicy.CanPresent(102, metadata, false, 1000),
                "a missing or in-flight camera texture cannot expose the scene skybox");
            check(!ARCameraPresentationPolicy.CanPresent(102, metadata, true, 1751) &&
                !ARCameraPresentationPolicy.CanPresent(102, metadata, true, 999),
                "stale and future acquisition timestamps cannot present a camera frame");
            check(ARCameraPresentationPolicy.RecordPresented(metadata, 1000),
                "the first current camera draw records a completion receipt");
            check(!ARCameraPresentationPolicy.RecordPresented(metadata, 1490) &&
                ARCameraPresentationPolicy.HasRecentPresentation(generation, 1500) &&
                !ARCameraPresentationPolicy.HasRecentPresentation(generation, 1751),
                "drawing the same camera image again cannot extend its acquisition freshness budget");
            var newer = metadata with { FrameTimestamp = 9001, AcquiredAtMonotonicMilliseconds = 1510 };
            check(ARCameraPresentationPolicy.RecordPresented(newer, 1520) &&
                !ARCameraPresentationPolicy.RecordPresented(metadata, 1525),
                "an out-of-order draw cannot replace a newer completed camera image");

            ARCameraPresentationPolicy.BeginRecovery(generation, 1530);
            ARRenderGenerationBridge.Suspend(generation.SessionGeneration, generation.GraphicsGeneration);
            ARRenderGenerationBridge.Activate(generation);
            var capturedAtRecovery = newer with { FrameTimestamp = 9002, AcquiredAtMonotonicMilliseconds = 1530 };
            check(!ARCameraPresentationPolicy.HasRecentPresentation(generation, 1535) &&
                !ARCameraPresentationPolicy.CanPresent(102, newer, true, 1535) &&
                !ARCameraPresentationPolicy.RecordPresented(capturedAtRecovery, 1535),
                "resuming the same render generation cannot revive an already presented or in-flight recovery frame");
            var recovered = newer with { FrameTimestamp = 9003, AcquiredAtMonotonicMilliseconds = 1531 };
            check(ARCameraPresentationPolicy.CanPresent(102, recovered, true, 1540) &&
                !ARCameraPresentationPolicy.HasRecentPresentation(generation, 1540) &&
                ARCameraPresentationPolicy.RecordPresented(recovered, 1540) &&
                ARCameraPresentationPolicy.HasRecentPresentation(generation, 1540),
                "a post-recovery frame becomes live only after its completed draw");
            check(!ARCameraPresentationPolicy.CanPresent(104, metadata, true, 1000),
                "another graphics context cannot present the old camera texture");
            foreach (var changed in new[] { generation with { SessionGeneration = 104 },
                generation with { GraphicsGeneration = 104 }, generation with { GeometryGeneration = 104 } })
            {
                ARRenderGenerationBridge.Activate(changed);
                check(!ARCameraPresentationPolicy.CanPresent(102, recovered, true, 1540) &&
                    !ARCameraPresentationPolicy.HasRecentPresentation(changed, 1540),
                    "session, graphics or display changes invalidate camera presentation");
            }
            ARRenderGenerationBridge.Activate(generation);
            ARRenderGenerationBridge.Suspend(generation.SessionGeneration, generation.GraphicsGeneration);
            check(!ARCameraPresentationPolicy.CanPresent(102, recovered, true, 1540),
                "suspended AR processing cannot present retained camera content");
            check(ARCameraPresentationPolicy.CanPresent(0, default, false, 1000),
                "ordinary desktop rendering does not acquire an Android camera requirement");
        }
        finally
        {
            if (accepting) ARRenderGenerationBridge.Activate(previous);
            else ARRenderGenerationBridge.Invalidate();
        }

        var state = new CameraStartupState();
        var run = new CameraStartupRun(1, 2);
        state.Update(true, true, true, run, TimeSpan.Zero, monotonicNow: 1000);
        var view = state.Update(true, true, true, run, TimeSpan.Zero, monotonicNow: 1100);
        check(!view.Visible, "a recent completed draw between polls avoids flashing the camera cover");
        view = state.Update(true, true, false, run, TimeSpan.Zero, monotonicNow: 1751);
        check(view.Visible && view.Busy && view.IsRecovery && view.Title == "Recovering camera view…",
            "the first expired camera receipt immediately masks a stale composite");
        view = state.Update(true, false, false, run, TimeSpan.Zero, monotonicNow: 1800);
        check(view.Visible && view.IsRecovery, "pausing a previously live camera keeps its recovery cover");
        var nextRun = run with { Graphics = 3 };
        view = state.Update(true, true, false, nextRun, TimeSpan.Zero, monotonicNow: 21_751);
        check(view.Visible && view.IsRecovery && !view.Busy && view.Message.Contains("2D Map"),
            "a prolonged interruption provides an actionable map fallback");
        view = state.Update(true, true, true, nextRun, TimeSpan.Zero, monotonicNow: 21_800);
        check(!view.Visible, "a fresh completed draw of the replacement graphics run clears recovery");
        view = state.Update(true, true, false, nextRun, TimeSpan.Zero, monotonicNow: 23_000);
        check(view.Visible && view.IsRecovery && view.Busy, "a separate interruption starts a new recovery interval");
        state.Update(false, true, false, nextRun, TimeSpan.Zero, monotonicNow: 23_100);
        view = state.Update(true, true, false, nextRun, TimeSpan.Zero, monotonicNow: 23_200);
        check(view.Visible && !view.IsRecovery && view.Title == "Preparing camera view…",
            "leaving AR clears recovery and still requires a fresh startup draw on return");
        view = state.Update(true, true, true, nextRun, TimeSpan.Zero, monotonicNow: 23_300);
        check(!view.Visible, "the first draw completed after re-entry clears the startup cover");
    }
}
