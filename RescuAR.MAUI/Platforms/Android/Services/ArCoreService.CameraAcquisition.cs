using Android.Util;
using RescuAR.AR;
using RescuAR.MAUI.Services;

namespace RescuAR.MAUI.Platforms.Android.Services;

public sealed partial class ArCoreService
{
    private readonly ArCameraFrameAcquisitionPolicy cameraFrameAcquisition = new();
    private readonly object cameraAcquisitionSync = new();
    private (ArCameraFrameRun Run, long Cycle)? scheduledFrameRecovery;

    private enum CameraFrameStage { Acquired, ConversionStarted, Submitted, Converted }

#if RESCUAR_DIAGNOSTICS
    private readonly object cameraFrameStagesSync = new();
    private readonly CameraFrameStageStamp[] cameraFrameStages = new CameraFrameStageStamp[Enum.GetValues<CameraFrameStage>().Length];
    private readonly record struct CameraFrameStageStamp(ARFrameMetadata Metadata, long Cycle, long At);
#endif

    private readonly record struct CameraFrameAttempt(ArCameraFrameRun Run, long PublicationCycle,
        ArCameraFrameAcquisitionEvent Event, Exception? Error = null);

    private ArCameraFrameRun CurrentCameraFrameRun() => new(
        Interlocked.Read(ref currentSessionGeneration), Interlocked.Read(ref graphicsGeneration),
        Interlocked.Read(ref lifecycleRequestGeneration));

    private bool OwnsCameraFrameRun(ArCameraFrameRun run) =>
        run.Owns(CurrentCameraFrameRun(), runIntent.ShouldRun && graphicsContext is not null);

    private bool CanPublishCameraFrame(ARRenderGenerationToken generation, long publicationCycle) =>
        runIntent.ShouldRun && graphicsContext is not null && ARRenderGenerationBridge.IsCurrent(generation) &&
        publicationCycle == Interlocked.Read(ref cameraFramePublicationCycle);

    private void AdvanceCameraFramePublicationCycle()
    {
        lock (pendingCameraFrameLock) Interlocked.Increment(ref cameraFramePublicationCycle);
    }

    // Called after releasing updateGate. The retiring producer must exit so the
    // lifecycle owner can drain it before invoking native Session.Pause/Resume.
    private bool HandleCameraFrameAttempt(CameraFrameAttempt attempt, CancellationToken cancellationToken)
    {
        ArCameraFrameAcquisitionDecision decision;
        lock (cameraAcquisitionSync)
        {
            if (cancellationToken.IsCancellationRequested || !OwnsCameraFrameRun(attempt.Run) ||
                attempt.PublicationCycle != Interlocked.Read(ref cameraFramePublicationCycle)) return true;
            if (scheduledFrameRecovery == (attempt.Run, attempt.PublicationCycle)) return false;

            long now = Environment.TickCount64;
            if (attempt.Event == ArCameraFrameAcquisitionEvent.FrameReady &&
                !ARCameraPresentationPolicy.HasRecentPresentation(ARRenderGenerationBridge.Current, now))
                attempt = attempt with { Event = ArCameraFrameAcquisitionEvent.MissingPresentation };

            decision = cameraFrameAcquisition.Observe(attempt.Run, attempt.Event, now);
            if (decision.Action is ArCameraFrameAcquisitionAction.RecoverSession or ArCameraFrameAcquisitionAction.Fault)
                return !TryScheduleCameraFrameRecovery(attempt, decision);
        }

        if (decision.Action == ArCameraFrameAcquisitionAction.Wait)
        {
            Log.Warn(Tag, $"ARCORE_FRAME_ACQUISITION_RETRY delayMs={decision.DelayMilliseconds}; " +
                $"failure={attempt.Error?.GetType().Name ?? "Unavailable"}.");
            return !cancellationToken.WaitHandle.WaitOne(decision.DelayMilliseconds);
        }
        return true;
    }

    // A blocked native update cannot report its own failure. Watch the worker
    // separately while leaving native Pause/Resume behind the existing gates.
    private async Task MonitorCameraFrameLoopAsync(long sessionGeneration, Func<long> lastIteration,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!ArCameraFrameAcquisitionPolicy.IsWorkerStalled(lastIteration(), Environment.TickCount64)) continue;
                lock (cameraAcquisitionSync)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    var run = CurrentCameraFrameRun();
                    long cycle = Interlocked.Read(ref cameraFramePublicationCycle);
                    if (run.Session != sessionGeneration || !OwnsCameraFrameRun(run) || sessionPaused ||
                        LifecycleSnapshot.State != ArCoreLifecycleState.Running ||
                        !ArCameraFrameAcquisitionPolicy.IsWorkerStalled(lastIteration(), Environment.TickCount64)) continue;
                    if (scheduledFrameRecovery == (run, cycle)) return;

                    var attempt = new CameraFrameAttempt(run, cycle, ArCameraFrameAcquisitionEvent.WorkerStalled);
                    if (TryScheduleCameraFrameRecovery(attempt,
                        cameraFrameAcquisition.Observe(run, attempt.Event, Environment.TickCount64))) return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private bool TryScheduleCameraFrameRecovery(CameraFrameAttempt attempt, ArCameraFrameAcquisitionDecision decision)
    {
        ARRenderGenerationToken generation;
        long now;
        lock (lifecycleStateLock)
        {
            if (!OwnsCameraFrameRun(attempt.Run) || sessionPaused ||
                attempt.PublicationCycle != Interlocked.Read(ref cameraFramePublicationCycle)) return false;
            scheduledFrameRecovery = (attempt.Run, attempt.PublicationCycle);
            generation = ARRenderGenerationBridge.Current;
            now = Environment.TickCount64;
            // Hide this generation immediately. The native owner may still
            // need to wait for the worker or draw-thread conversion to drain.
            ARCameraPresentationPolicy.BeginRecovery(generation, now);
            ARRenderGenerationBridge.Suspend(attempt.Run.Session, attempt.Run.Graphics);
            ARCameraTextureBridge.SuspendProcessing(TimeSpan.Zero);
            // Mark the producer as retiring before a competing start request
            // can mistake it for a healthy loop. The watchdog cannot release
            // the native update gate or close a camera it does not own.
            RequestCameraFrameLoopRetirement();
        }
        LogCameraRecoveryStages(attempt, decision, generation, now);
        TrackTransition(Task.Run(() => RecoverFrameAcquisitionAsync(attempt, decision)),
            "ARCore frame acquisition");
        return true;
    }

    [System.Diagnostics.Conditional("RESCUAR_DIAGNOSTICS")]
    private void RecordCameraFrameStage(CameraFrameStage stage, ARFrameMetadata metadata, long cycle, long now)
    {
#if RESCUAR_DIAGNOSTICS
        lock (cameraFrameStagesSync) cameraFrameStages[(int)stage] = new(metadata, cycle, now);
#endif
    }

    [System.Diagnostics.Conditional("RESCUAR_DIAGNOSTICS")]
    private void LogCameraRecoveryStages(CameraFrameAttempt attempt, ArCameraFrameAcquisitionDecision decision,
        ARRenderGenerationToken generation, long now)
    {
#if RESCUAR_DIAGNOSTICS
        CameraFrameStageStamp acquired, conversionStarted, submitted, converted;
        lock (cameraFrameStagesSync)
        {
            acquired = cameraFrameStages[(int)CameraFrameStage.Acquired];
            conversionStarted = cameraFrameStages[(int)CameraFrameStage.ConversionStarted];
            submitted = cameraFrameStages[(int)CameraFrameStage.Submitted];
            converted = cameraFrameStages[(int)CameraFrameStage.Converted];
        }
        bool hasPresent = ARCameraPresentationPolicy.TryGetLastPresentation(generation,
            out var presented, out long presentedAt) && presentedAt <= now;
        Log.Warn(Tag, $"ARCORE_CAMERA_FREEZE atMs={now}; reason={attempt.Event}; action={decision.Action}; " +
            $"session={attempt.Run.Session}; graphics={attempt.Run.Graphics}; geometry={generation.GeometryGeneration}; " +
            $"request={attempt.Run.Request}; cycle={attempt.PublicationCycle}; " +
            $"{Stage("acquired", acquired)}; {Stage("convertStarted", conversionStarted)}; " +
            $"{Stage("submitted", submitted)}; {Stage("converted", converted)}; " +
            $"presentedNs={(hasPresent ? presented.FrameTimestamp : -1)}; " +
            $"presentedAgeMs={(hasPresent ? now - presentedAt : -1)}; " +
            $"thermal={ARPowerThermalPolicy.CurrentDecision.ThermalSeverity}.");

        string Stage(string name, CameraFrameStageStamp stamp)
        {
            bool current = stamp.Metadata.IsValid && stamp.Metadata.Generation == generation &&
                stamp.Cycle == attempt.PublicationCycle && stamp.At <= now;
            return $"{name}Ns={(current ? stamp.Metadata.FrameTimestamp : -1)}; {name}AgeMs={(current ? now - stamp.At : -1)}";
        }
#endif
    }

    private void HandleUnexpectedCameraFrameLoopExit(long sessionGeneration, Exception error,
        CancellationToken cancellationToken)
    {
        lock (cameraAcquisitionSync)
        {
            var run = CurrentCameraFrameRun();
            long cycle = Interlocked.Read(ref cameraFramePublicationCycle);
            if (cancellationToken.IsCancellationRequested || run.Session != sessionGeneration ||
                !OwnsCameraFrameRun(run) || scheduledFrameRecovery == (run, cycle)) return;

            // The loop is already exiting. A retry that waits for another
            // iteration cannot recover it, so use the serialized interruption path.
            var failure = ArCameraFrameAcquisitionPolicy.Classify(error) == ArCameraFrameAcquisitionEvent.FatalFailure
                ? ArCameraFrameAcquisitionEvent.FatalFailure
                : ArCameraFrameAcquisitionEvent.SessionInterrupted;
            var attempt = new CameraFrameAttempt(run, cycle, failure, error);
            TryScheduleCameraFrameRecovery(attempt, cameraFrameAcquisition.Observe(run, failure, Environment.TickCount64));
        }
    }

    private void RequestCameraFrameLoopRetirement()
    {
        try { frameLoopCancellation?.Cancel(); }
        catch (ObjectDisposedException) { /* The lifecycle owner already retired the worker. */ }
    }

    private async Task<ArCoreLifecycleResult> RecoverFrameAcquisitionAsync(
        CameraFrameAttempt attempt, ArCameraFrameAcquisitionDecision decision)
    {
        ArCameraFrameRun run = attempt.Run;
        bool gateEntered = await EnterGateAsync(lifecycleGate, LifecycleGateTimeout, CancellationToken.None)
            .ConfigureAwait(false);
        try
        {
            if (!OwnsCameraFrameRun(run) || attempt.PublicationCycle != Interlocked.Read(ref cameraFramePublicationCycle))
                return SupersededLifecycleRequest(run.Request);

            if (!gateEntered)
                return ReportFrameAcquisitionFault(run, ArCoreFailureCode.TimedOut,
                    "The AR camera could not recover in time. Switch to 2D Map.");

            if (TryGetTerminalCameraPipelineFailure(out _)) return CurrentLifecycleResult(false);

            bool retry = decision.Action == ArCameraFrameAcquisitionAction.RecoverSession;
            Log.Warn(Tag, $"ARCORE_FRAME_ACQUISITION_STOP action={decision.Action}; " +
                $"failure={attempt.Error?.GetType().Name ?? attempt.Event.ToString()}; session={run.Session}; graphics={run.Graphics}; " +
                $"thermal={ARPowerThermalPolicy.CurrentDecision.ThermalSeverity}.");

            if (!SetLifecycleState(ArCoreLifecycleState.Pausing, ArCoreFailure.None, run.Request))
                return SupersededLifecycleRequest(run.Request);

            bool paused = await PauseSessionCoreAsync(CancellationToken.None).ConfigureAwait(false);
            if (!OwnsCameraFrameRun(run)) return SupersededLifecycleRequest(run.Request);
            if (!paused)
                return ReportFrameAcquisitionFault(run, ArCoreFailureCode.SessionPauseFailed,
                    "The AR camera did not respond. Switch to 2D Map to continue guidance.");

            if (!retry)
            {
                if (!HasCameraPermission())
                    return ReportFrameAcquisitionFault(run, ArCoreFailureCode.CameraPermissionDenied,
                        "Camera permission is required for AR. Switch to 2D Map or restore camera access.");

                return ReportFrameAcquisitionFault(run,
                    ArCoreLifecyclePolicy.ClassifyFailureCode(attempt.Error, ArCoreFailureCode.CameraUnavailable),
                    attempt.Event == ArCameraFrameAcquisitionEvent.MissingPresentation
                        ? "The live camera view could not resume. Switch to 2D Map or reopen Camera to try again."
                        : "The AR camera stopped supplying images. Switch to 2D Map or reopen Camera to try again.");
            }

            if (!SetLifecycleState(ArCoreLifecycleState.Paused, ArCoreFailure.None, run.Request))
                return SupersededLifecycleRequest(run.Request);

            await Task.Delay(decision.DelayMilliseconds).ConfigureAwait(false);
            if (!OwnsCameraFrameRun(run)) return SupersededLifecycleRequest(run.Request);
            if (TryGetTerminalCameraPipelineFailure(out _)) return CurrentLifecycleResult(false);
            if (!HasCameraPermission())
                return ReportFrameAcquisitionFault(run, ArCoreFailureCode.CameraPermissionDenied,
                    "Camera permission is required for AR. Switch to 2D Map or restore camera access.");

            bool resumed = await ResumeSessionCoreAsync(CancellationToken.None).ConfigureAwait(false);
            if (!OwnsCameraFrameRun(run)) return SupersededLifecycleRequest(run.Request);
            if (!resumed)
                return ReportFrameAcquisitionFault(run,
                    ArCoreLifecyclePolicy.ClassifyFailureCode(lastSessionOperationException, ArCoreFailureCode.SessionResumeFailed),
                    "The AR camera could not restart. Switch to 2D Map or reopen Camera to try again.");

            if (!SetLifecycleState(ArCoreLifecycleState.Running, ArCoreFailure.None, run.Request))
                return SupersededLifecycleRequest(run.Request);
            return CurrentLifecycleResult(true);
        }
        finally
        {
            if (gateEntered) lifecycleGate.Release();
        }
    }

    private ArCoreLifecycleResult ReportFrameAcquisitionFault(ArCameraFrameRun run, ArCoreFailureCode code, string message)
    {
        lock (lifecycleStateLock)
        {
            if (!OwnsCameraFrameRun(run)) return SupersededLifecycleRequest(run.Request);
            runIntent.Request(false);
            ARRenderGenerationBridge.Suspend(run.Session, run.Graphics);
            ARCameraTextureBridge.SuspendProcessing(TimeSpan.Zero);
            RequestCameraFrameLoopRetirement();
        }

        if (!SetLifecycleState(ArCoreLifecycleState.Faulted,
            new(code, ArCoreFailureClassification.Recoverable, message), run.Request))
            return SupersededLifecycleRequest(run.Request);

        return CurrentLifecycleResult(false);
    }
}
