using RescuAR.AR;
using System;
using System.Threading;

namespace RescuAR;

/// <summary>
/// Draw-loop integration for the Android ARCore camera pipeline.
///
/// Kept in a separate partial file so the generated/default MyApplication.cs
/// service-registration code does not need to be edited.
/// </summary>
public partial class MyApplication
{
    private long arGraphicsGeneration;
    public bool WasArDrawSkipped { get; private set; }

    public void BindArGraphicsGeneration(
        long graphicsGeneration)
    {
        if (graphicsGeneration <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(graphicsGeneration));
        }

        Interlocked.Exchange(
            ref arGraphicsGeneration,
            graphicsGeneration);
    }

    public override void DrawFrame(
        TimeSpan gameTime)
    {
        long drawGraphicsGeneration =
            Interlocked.Read(ref arGraphicsGeneration);

        /*
         * Consume at most one pending ARCore camera frame immediately before
         * Evergine executes its normal draw/present cycle.
         *
         * The ARCore worker only acquires frames and prepares UV metadata.
         * The Vulkan camera conversion itself now happens here rather than on
         * the Task.Run worker that calls Session.Update().
         */
        bool skipEvergineDraw =
            ARCameraTextureBridge.ProcessDrawThreadWork(
                drawGraphicsGeneration);
        var camera = ARCameraTextureBridge.Current;
        skipEvergineDraw |= !ARCameraPresentationPolicy.CanPresent(drawGraphicsGeneration,
            camera.Metadata, camera.Texture is not null, Environment.TickCount64);
        WasArDrawSkipped = skipEvergineDraw;

        /*
         * Apply ARCore spatial state directly on the active Evergine draw
         * path. No Behavior lifecycle or intermediary callback is involved.
         */
        try
        {
            if (skipEvergineDraw)
            {
                ARRouteRenderer.ExpireGuidanceDraw(drawGraphicsGeneration, Environment.TickCount64);
                return;
            }

            // Texture replacement happens during import above, after UpdateFrame.
            // Bind it here so this draw cannot sample a disposed resize target.
            ARCameraBackgroundBehavior.ProcessDrawThreadWork(drawGraphicsGeneration);

            var guidance = ARCameraSpatialController.ProcessDrawThreadWork(
                drawGraphicsGeneration, camera.Metadata, out var relativeCue);

            // Recovery can start while the scene is being prepared. It cannot
            // cancel a native present already in flight, but this draw must not start one.
            if (!ARCameraPresentationPolicy.CanPresent(drawGraphicsGeneration, camera.Metadata,
                    camera.Texture is not null, Environment.TickCount64))
            {
                WasArDrawSkipped = true;
                ARRouteRenderer.ExpireGuidanceDraw(drawGraphicsGeneration, Environment.TickCount64);
                return;
            }

#if RESCUAR_DIAGNOSTICS
            long profileRun = drawGraphicsGeneration > 0 ? ARPerformanceProfile.CurrentRun : 0;
            long sceneDrawStarted = profileRun > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            base.DrawFrame(
                gameTime);
            if (drawGraphicsGeneration > 0)
            {
                long now = Environment.TickCount64;
#if RESCUAR_DIAGNOSTICS
                ARPerformanceProfile.RecordElapsed(profileRun, ARPerformanceProfile.Metric.SceneDrawPresent, sceneDrawStarted);
#endif
                if (!ARCameraPresentationPolicy.RecordPresented(camera.Metadata, now, relativeCue)) return;
#if RESCUAR_DIAGNOSTICS
                ARPerformanceProfile.RecordPresentation(profileRun, camera.Metadata, now);
#endif
                ARUserRelativeChevronRenderer.ReportCompletedDraw(drawGraphicsGeneration);
                ARRouteRenderer.CompleteGuidanceDraw(guidance, camera.Metadata, now);
            }
        }
        finally
        {
            ARCameraTextureBridge.CompleteDrawThreadFrame(
                drawGraphicsGeneration);
        }
    }
}
