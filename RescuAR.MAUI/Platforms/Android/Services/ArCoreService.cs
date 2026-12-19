using Android.Content;
using Android.Hardware;
using Android.Util;
using Evergine.Vulkan;
using Google.AR.Core;
using RescuAR.AR;
using RescuAR.MAUI.Services;
using RescuAR.Navigation.Projection;
using Frame = Google.AR.Core.Frame;
using ArCoreCamera = Google.AR.Core.Camera;
using ArCorePlane = Google.AR.Core.Plane;

namespace RescuAR.MAUI.Platforms.Android.Services;

public sealed partial class ArCoreService : IArCoreService
{
    private const string Tag =
        "RescuAR-ARCore";

    private readonly Context context;
    /*
     * Serializes the automatic frame loop with lifecycle, camera-control,
     * recovery, and display-geometry session calls.
     *
     * Display-geometry changes are also applied while this gate is held so
     * Session.SetDisplayGeometry() and Session.Update() do not race.
     */
    private readonly SemaphoreSlim updateGate =
        new(1, 1);

    private const int FrameUpdateGateTimeoutMilliseconds =
        500;

    private const long FrameDropLogIntervalMilliseconds =
        5_000;

    private long droppedSerializedFrameCount;
    private long lastFrameDropLogTimestamp =
        long.MinValue;

    /*
     * Serializes Camera-tab pause/resume transitions.
     *
     * MAUI page lifecycle callbacks can overlap during fast tab changes. Only
     * one ARCore lifecycle transition may run at a time.
     */
    private readonly SemaphoreSlim lifecycleGate =
        new(1, 1);

    /*
     * Protects display-geometry values supplied by the Android/Evergine
     * presentation layer.
     *
     * The UI thread may change these values while the ARCore frame loop is
     * running on its worker thread.
     */
    private readonly object displayGeometryLock =
        new();

    private volatile Session? session;
    private volatile VKGraphicsContext? graphicsContext;
    private IArCameraFrameImporter? importer;
    private Exception? lastSessionOperationException;
    private readonly object graphicsTeardownLock = new();
    private Task? graphicsTeardownTask;
    private long graphicsTeardownGeneration;
    private VKGraphicsContext? graphicsTeardownContext;
    private Func<Task>? retireGraphicsHost;
    private Action? releaseRetiringGraphicsHost;

    /*
     * Latest-frame handoff between the ARCore worker and Evergine's draw
     * thread. The ARCore worker never submits Vulkan work directly.
     *
     * Only one camera frame is retained. If ARCore produces a newer frame
     * before the draw thread consumes the previous one, the older pending
     * HardwareBuffer is closed immediately.
     */
    private readonly object pendingCameraFrameLock =
        new();

    private PendingCameraFrame? pendingCameraFrame;
    private long cameraFramePublicationCycle;
    // Accessed only on the owning draw thread; metadata belongs to the actual
    // submitted conversion, never to a newer frame waiting in the producer slot.
    private ARFrameMetadata? pendingCameraConversionMetadata;
    private long pendingCameraConversionCycle;
    private long cameraConversionStartedAt;
    private long completedCameraConversions;
    private long deferredCameraConversions;
    private long maximumCameraConversionMilliseconds;

    private CancellationTokenSource? frameLoopCancellation;
    private volatile Task? frameLoopTask;

    private bool hasInspectedHardwareBuffer;

    private volatile bool captureCpuDiagnosticRequested;

    /*
     * ARCore BLOCKING mode can return the most recent frame after its
     * built-in timeout when no new camera image arrived. Tracking the
     * timestamp lets us avoid importing/redrawing the same HardwareBuffer
     * unnecessarily.
     */
    private long lastProcessedTimestamp =
        long.MinValue;

    /*
     * Android/ARCore display geometry.
     *
     * Rotation values follow Android Surface rotation:
     *
     * 0 = ROTATION_0
     * 1 = ROTATION_90
     * 2 = ROTATION_180
     * 3 = ROTATION_270
     *
     * Width and height must describe the viewport displaying the AR camera,
     * not the 1920x1080 camera HardwareBuffer itself.
     */
    private int requestedDisplayRotation;
    private int requestedDisplayWidth;
    private int requestedDisplayHeight;

    /*
     * Geometry currently applied to the ARCore Session.
     */
    private int appliedDisplayRotation =
        int.MinValue;

    private int appliedDisplayWidth =
        -1;

    private int appliedDisplayHeight =
        -1;

    private bool displayGeometryAvailable;
    private bool displayGeometryDirty;
    private long requestedDisplayGeometryGeneration;
    private long appliedDisplayGeometryGeneration;

    /*
     * VIEW_NORMALIZED coordinates for the four corners used by our Vulkan
     * fullscreen camera pass.
     *
     * Order:
     *
     * TL ---- TR
     * |       |
     * |       |
     * BL ---- BR
     *
     * This order must match the UV-corner interpretation used by the
     * modified ARCoreVulkanImporter / camera fragment shader.
     */
    private static readonly float[] ViewNormalizedCameraUv =
    {
        // Top-left
        0.0f, 0.0f,

        // Top-right
        1.0f, 0.0f,

        // Bottom-left
        0.0f, 1.0f,

        // Bottom-right
        1.0f, 1.0f
    };

    private bool hasLoggedTransformedUv;

    private static bool textureIntrinsicsLogged;

    /*
     * V7 FLOOD DEPTH OCCLUSION
     * -------------------------
     * Smoothed ARCore depth is copied only while a local flood visualization
     * is active or nearby route geometry can benefit from obstacle occlusion.
     * Flood copies are capped at 10 Hz; route-only copies use 5 Hz. The camera
     * and ARCore tracking remain at their normal cadence.
     */
    private long lastDepthOcclusionPublishTimestamp =
        long.MinValue;

    private const long DepthOcclusionPublishIntervalNanoseconds =
        100_000_000L;

    private const long RouteDepthOcclusionPublishIntervalNanoseconds =
        200_000_000L;

    private bool depthOcclusionAvailabilityLogged;

    private long processedFrameCount;
    private long fpsWindowStartTimestamp =
        Environment.TickCount64;

    private const string SpatialPoseTag =
        "RescuAR-ARPose";

    /*
     * GROUND ACQUISITION V5
     * ---------------------
     * Prefer a real upward-facing ARCore Plane whenever one is available.
     * On Depth-capable devices, a lower-center DepthPoint acts as a fallback
     * for low-texture floors (for example glossy or repetitive tiles) where
     * plane-polygon growth can otherwise take many seconds.
     *
     * Depth fallback is intentionally conservative: the candidate must be
     * below the camera, approximately horizontal, and supported by a rolling
     * confidence window before an Anchor is created.
     *
     * When several sweeps contain no DepthPoint, intermediate sweeps retain
     * two lower-view probes so same-frame floor support remains possible.
     * A complete Plane/Depth sweep still runs every sixth interval.
     * This limits ARCore's repeated
     * depth-not-yet-available work without stopping floor verification.
     */
    private static readonly (float XOffset, float ZOffset)[]
        GroundPlaneWorldDownSearchPattern =
    {
        // Sample the same ARCore frame at the camera and four nearby points.
        (0.00f, 0.00f),
        (0.45f, 0.00f),
        (-0.45f, 0.00f),
        (0.00f, 0.45f),
        (0.00f, -0.45f)
    };

    private static readonly float[] GroundPlaneWorldDownDirection =
    {
        0.0f,
        -1.0f,
        0.0f
    };

    private static readonly (float X, float Y)[] GroundPlaneSearchPattern =
    {
        /*
         * Keep the primary confidence ray in the bottom-center camera region.
         * A normally held phone can therefore see enough floor for acquisition
         * without requiring the user to point the whole camera downward. Keep
         * every ray clear of ARCore's unreliable bottom-edge hit-test margin.
         */
        (0.50f, 0.84f),

        // Nearby Plane probes provide same-frame spatial verification.
        (0.34f, 0.82f),
        (0.66f, 0.82f),
        (0.50f, 0.76f)
    };

    private const int GroundDepthCandidateSampleCount = 3;
    private const int GroundDepthRequiredSpatialSamples = ARGroundProbePlan.MinimumSpatialSamples;

    private const long GroundPlaneSearchIntervalMilliseconds =
        250;

    private const long GroundPlaneSearchProgressLogIntervalMilliseconds =
        10_000;

    private const int GroundDepthConfidenceWindowSweeps =
        5;

    private const int GroundDepthValidSweepsRequired =
        3;

    private const int GroundDepthUnavailableSweepsBeforeReducedProbing =
        3;

    private const int GroundReducedProbeFullSweepCadence =
        6;

    private const float GroundDepthMinimumNormalY =
        0.70f;

    private const float GroundDepthMaximumYDeltaMeters =
        0.08f;

    private const float GroundDepthMaximumHorizontalDeltaMeters =
        0.35f;

    private const int GroundPlaneRequiredSpatialSamples =
        ARGroundProbePlan.MinimumSpatialSamples;

    private const float GroundPlaneMaximumYDeltaMeters =
        0.12f;

    private const float GroundPlaneMinimumSampleSeparationMeters =
        0.30f;

    /*
     * EMERGENCY STARTUP FLOOR ESTIMATE
     * --------------------------------
     * ARCore Plane growth can take 10-16 seconds on glossy or repetitive
     * indoor floors. After a short verified-tracking interval, publish a
     * fixed camera-relative floor estimate so provisional ground-referenced
     * guidance can begin
     * without waiting for Plane polygon growth. Real Plane/Depth acquisition
     * continues unchanged in the background and always replaces this estimate.
     *
     * The value approximates a hand-held phone height. It is deliberately a
     * presentation reference, never an ARCore Anchor and never evidence that
     * the physical floor has been verified.
     */
    private const long ProvisionalGroundDelayMilliseconds =
        1500;

    private const float ProvisionalCameraHeightMeters =
        1.35f;

    private long nextGroundPlaneSearchTimestamp =
        long.MinValue;

    private long groundPlaneSearchStartedTimestamp =
        long.MinValue;

    private long lastGroundPlaneSearchProgressLogTimestamp =
        long.MinValue;

    private int groundPlaneSearchSweepCount;

    private int groundPlaneSearchHitTestCount;

    private bool depthModeSupported;

    private bool depthModeEnabled;

    private bool forceDepthDisabledForExperiment;

    private string depthExperimentMode =
        "DEPTH_SESSION_STABLE";

    /*
     * Updated by the spatial-pose path on every tracked frame. Depth remains
     * available while the local ground anchor is missing or a validated
     * proactive replacement search is active.
     */
    private bool groundDepthRequested =
        true;

    private bool hasGroundDepthCandidate;

    private float groundDepthCandidateX;
    private float groundDepthCandidateY;
    private float groundDepthCandidateZ;

    private readonly bool[] groundDepthConfidenceWindow =
        new bool[GroundDepthConfidenceWindowSweeps];

    private int groundDepthConfidenceWindowCount;
    private int groundDepthConfidenceWindowIndex;
    private int groundDepthConfidenceValidSweepCount;
    private int groundDepthUnavailableSweepCount;

    private bool groundDepthConfidenceRecordedThisSweep;
    private int groundDepthSweepSupportCount;
    private float groundDepthSweepCandidateX;
    private float groundDepthSweepCandidateY;
    private float groundDepthSweepCandidateZ;

    private bool hasGroundPlaneSweepCandidate;
    private float groundPlaneSweepCandidateX;
    private float groundPlaneSweepCandidateY;
    private float groundPlaneSweepCandidateZ;
    private int groundPlaneSweepCandidateSupportCount;

    /*
     * Match the Camera3D clipping planes serialized in MyScene.wescene.
     * These values are supplied to ARCore when generating the projection.
     */
    private const float SpatialProjectionNearPlane =
        0.1f;

    private const float SpatialProjectionFarPlane =
        1000.0f;

    private Google.AR.Core.Anchor? spatialGroundAnchor;

    private bool hasProvisionalGroundReference;

    private float provisionalGroundX;
    private float provisionalGroundY;
    private float provisionalGroundZ;

    private int isGroundAnchorProvisional;

    public bool IsGroundAnchorProvisional =>
        Volatile.Read(
            ref isGroundAnchorProvisional) ==
                1;

    /*
     * Ground-anchor recovery is owned exclusively by
     * ArCoreService.AnchorRecovery.cs. Do not add a second resume-time
     * deadline here: overlapping recovery policies previously detached
     * anchors too aggressively after brief tracking interruptions.
     */

    private bool hasLoggedGroundPlaneSearch;

    private long lastSpatialPoseTelemetryLogTimestamp =
        long.MinValue;

    /*
     * Tracking diagnostics are transition-based so Logcat records the exact
     * moment ARCore enters/leaves TRACKING without flooding every frame.
     */
    private string? lastLoggedTrackingState;
    private string? lastLoggedTrackingFailureReason;

    private volatile bool sessionPaused;

    public bool IsSessionPaused =>
        sessionPaused;

    public bool IsInitialized =>
        session is not null;

    public bool IsFrameLoopRunning =>
        frameLoopTask is not null &&
        !frameLoopTask.IsCompleted;

    public ArCoreService()
    {
        context =
            global::Android.App.Application.Context;

        AndroidBuildManifestReporter.LogOnce(
            context);

        Log.Debug(
            Tag,
            "ArCoreService constructed.");
    }

    private ArCoreApk.Availability CheckAvailabilityCore()
    {
        Log.Debug(
            Tag,
            "Checking ARCore availability...");

        ArCoreApk.Availability availability =
            ArCoreApk.Instance
                .CheckAvailability(
                    context);

        Log.Debug(
            Tag,
            $"ARCore Availability: {availability}");

        Log.Debug(
            Tag,
            $"IsSupported: {availability.IsSupported}");

        Log.Debug(
            Tag,
            $"IsUnsupported: {availability.IsUnsupported}");

        Log.Debug(
            Tag,
            $"IsTransient: {availability.IsTransient}");

        Log.Debug(
            Tag,
            $"IsUnknown: {availability.IsUnknown}");

        return availability;
    }

    private bool InitializeSessionCore(
        ArCoreApk.Availability availability)
    {
        lastSessionOperationException =
            null;

        Log.Debug(
            Tag,
            "========================================");

        Log.Debug(
            Tag,
            "ARCore initialization started.");

        Log.Debug(
            Tag,
            "========================================");

        try
        {
            Log.Debug(
                Tag,
                "Creating ARCore Session on the serialized session worker.");

            session =
                new Session(
                    context);

            Log.Debug(
                Tag,
                "ARCore Session created successfully.");

            SelectProductionCameraConfiguration(
                session);

            /*
             * The high-resolution CPU camera configuration was only needed
             * for the completed one-frame JPEG diagnostic. Leave ARCore on
             * its normal camera configuration for the real-time passthrough.
             */

            Log.Debug(
                Tag,
                "STEP 4: Creating ARCore Config.");

            using Google.AR.Core.Config config =
                new(
                    session);

            Log.Debug(
                Tag,
                "ARCore Config created.");

            Log.Debug(
                Tag,
                "STEP 5: Configuring TextureUpdateMode.");

            config.SetTextureUpdateMode(
                Google.AR.Core.Config
                    .TextureUpdateMode
                    .ExposeHardwareBuffer);

            Log.Debug(
                Tag,
                "TextureUpdateMode = EXPOSE_HARDWARE_BUFFER.");

            Log.Debug(
                Tag,
                "STEP 6: Configuring UpdateMode.");

            config.SetUpdateMode(
                Google.AR.Core.Config
                    .UpdateMode
                    .Blocking);

            Log.Debug(
                Tag,
                "UpdateMode = BLOCKING.");

            Log.Debug(
                Tag,
                "STEP 7: Configuring PlaneFindingMode.");

            config.SetPlaneFindingMode(
                Google.AR.Core.Config
                    .PlaneFindingMode
                    .Horizontal);

            planeFindingEnabled = true;
            lastWorkloadDemand = null;

            Log.Debug(
                Tag,
                "PlaneFindingMode = HORIZONTAL.");

            Log.Debug(
                Tag,
                "STEP 8: Configuring DepthMode when supported.");

            var depthConfiguration = GetDepthConfigurationDecision();
            forceDepthDisabledForExperiment = depthConfiguration.DisableDepth;
            depthExperimentMode = depthConfiguration.Mode;

            depthModeSupported =
                TryConfigureAutomaticDepth(
                    session,
                    config);

            depthModeEnabled =
                depthModeSupported &&
                !forceDepthDisabledForExperiment;

            Log.Debug(
                Tag,
                "STEP 9: Applying ARCore configuration.");


            session.Configure(
                config);

            ARCameraSpatialController.SetRouteDepthOcclusionEnabled(depthModeEnabled);

            Log.Debug(
                Tag,
                "ARCore configuration applied successfully.");

            LogDeviceCompatibilityProfile(
                session,
                availability);

            Log.Debug(
                Tag,
                "STEP 10: Applying initial display geometry.");

            ApplyDisplayGeometryIfNeeded(
                session);

            Log.Debug(
                Tag,
                "STEP 11: Resuming ARCore Session.");

            session.Resume();

            sessionPaused =
                false;

            Log.Debug(
                Tag,
                "ARCore Session resumed successfully.");

            /*
             * CPU JPEG diagnostics are disabled during normal passthrough.
             * They can still be requested explicitly through
             * RequestCpuDiagnosticCapture() when needed.
             */
            captureCpuDiagnosticRequested =
                false;

            lastProcessedTimestamp =
                long.MinValue;

            hasLoggedTransformedUv =
                false;

            ReleaseSpatialGroundAnchor();

            hasLoggedGroundPlaneSearch =
                false;

            ResetGroundProbeSessionBudget();

            ResetDepthRetryPolicy();

            ResetGroundPlaneSearchState();

            lastSpatialPoseTelemetryLogTimestamp =
                long.MinValue;

            lastLoggedTrackingState =
                null;

            lastLoggedTrackingFailureReason =
                null;

            ARCameraPoseBridge.Clear();

            // A new ARCore Session creates a new arbitrary world frame. Never
            // carry a depth image/ground baseline from the previous Session
            // into the new camera feed.
            ARDepthOcclusionBridge.Clear();

            lastDepthOcclusionPublishTimestamp =
                long.MinValue;

            depthOcclusionAvailabilityLogged =
                false;

            Log.Debug(
                Tag,
                "========================================");

            Log.Debug(
                Tag,
                "ARCore initialization COMPLETE.");

            Log.Debug(
                Tag,
                "========================================");

            return true;
        }
        catch (Exception exception)
        {
            lastSessionOperationException =
                exception;

            Log.Error(
                Tag,
                $"ARCore initialization FAILED: {exception}");

            CloseSessionAfterFailure();

            return false;
        }
    }

    /// <summary>
    /// Supplies ARCore with the geometry of the viewport in which the camera
    /// image is being rendered.
    ///
    /// rotation:
    ///     0 = ROTATION_0
    ///     1 = ROTATION_90
    ///     2 = ROTATION_180
    ///     3 = ROTATION_270
    /// </summary>
    public void SetDisplayGeometry(
        int rotation,
        int width,
        int height)
    {
        if (rotation < 0 ||
            rotation > 3)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rotation),
                "Android display rotation must be between 0 and 3.");
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                "Display width must be greater than zero.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(height),
                "Display height must be greater than zero.");
        }

        bool changed;

        lock (displayGeometryLock)
        {
            changed =
                !displayGeometryAvailable ||
                requestedDisplayRotation != rotation ||
                requestedDisplayWidth != width ||
                requestedDisplayHeight != height;

            if (!changed)
            {
                return;
            }

            requestedDisplayRotation =
                rotation;

            requestedDisplayWidth =
                width;

            requestedDisplayHeight =
                height;

            displayGeometryAvailable =
                true;

            displayGeometryDirty =
                true;

            requestedDisplayGeometryGeneration++;
        }

        hasLoggedTransformedUv =
            false;

        Log.Debug(
            Tag,
            "ARCore display geometry requested: " +
            $"rotation={rotation}, " +
            $"width={width}, " +
            $"height={height}");
    }

    public long SetGraphicsContext(
        VKGraphicsContext graphicsContext,
        Func<Task> retireHost)
    {
        ArgumentNullException.ThrowIfNull(
            graphicsContext);
        ArgumentNullException.ThrowIfNull(retireHost);

        long registeredGraphicsGeneration;

        lock (graphicsTeardownLock)
        {
            VKGraphicsContext? existingContext =
                this.graphicsContext;

            if (ReferenceEquals(existingContext, graphicsContext))
            {
                return Interlocked.Read(ref graphicsGeneration);
            }

            if (runIntent.IsShutdown || existingContext is not null ||
                graphicsTeardownContext is not null ||
                graphicsTeardownTask is { IsCompletedSuccessfully: false } ||
                importer is not null)
            {
                throw new InvalidOperationException(
                    "The previous Vulkan graphics context has not completed " +
                    "its acknowledged draw-thread teardown.");
            }

            graphicsTeardownTask = null;
            retireGraphicsHost = retireHost;
            this.graphicsContext = graphicsContext;
            runIntent.SetSurfaceReady(false);

            registeredGraphicsGeneration =
                RegisterGraphicsContextGeneration();

            ResetCameraPipelineForGraphicsGeneration(
                registeredGraphicsGeneration);

            ARRenderGenerationBridge.RegisterGraphicsContext(
                registeredGraphicsGeneration);

            ARCameraTextureBridge.SetDrawThreadProcessor(
                registeredGraphicsGeneration,
                ProcessPendingCameraFrameOnDrawThread);
        }

        ActivateRenderGenerationIfReady();


        Log.Debug(
            Tag,
            "VKGraphicsContext received.");

        Log.Debug(
            Tag,
            $"VkInstance = 0x{graphicsContext.VkInstance.Handle:X}");

        Log.Debug(
            Tag,
            $"VkPhysicalDevice = 0x{graphicsContext.VkPhysicalDevice.Handle:X}");

        Log.Debug(
            Tag,
            $"VkDevice = 0x{graphicsContext.VkDevice.Handle:X}");

        // The caller announces readiness after the swap chain is initialized.
        return registeredGraphicsGeneration;
    }

    public bool CanInitializeGraphicsContext
    {
        get
        {
            lock (graphicsTeardownLock)
                return !runIntent.IsShutdown && graphicsContext is null && graphicsTeardownContext is null &&
                    (graphicsTeardownTask is null || graphicsTeardownTask.IsCompletedSuccessfully);
        }
    }

    /// <summary>
    /// Explicit owner transfer after the handler drains and excludes all
    /// render callbacks. Android starts a new worker for a recreated surface.
    /// Vulkan resources remain valid on the retained device.
    /// </summary>
    public void RebindGraphicsDrawThread()
    {
        if (!ARCameraTextureBridge.SuspendProcessing(TimeSpan.Zero))
            throw new InvalidOperationException("Camera conversion is still active.");
        importer?.RebindDrawThread();
    }

    /// <summary>
    /// The handler has drained and excluded its draw callbacks. Transfer this
    /// generation to a worker so the Android thread never waits for GPU idle.
    /// </summary>
    public Task RetireGraphicsContextAtSurfaceBoundaryAsync(
        VKGraphicsContext unavailableContext,
        long unavailableGraphicsGeneration,
        Action releaseHost)
    {
        ArgumentNullException.ThrowIfNull(unavailableContext);
        ArgumentNullException.ThrowIfNull(releaseHost);

        lock (graphicsTeardownLock)
        {
            if (graphicsTeardownGeneration == unavailableGraphicsGeneration && graphicsTeardownTask is not null)
                return graphicsTeardownTask;

            if (!ReferenceEquals(graphicsContext ?? graphicsTeardownContext, unavailableContext) ||
                Interlocked.Read(ref graphicsGeneration) !=
                    unavailableGraphicsGeneration)
            {
                return Task.FromException(new InvalidOperationException("The retiring surface does not own this Vulkan context."));
            }

            graphicsContext = null;
            runIntent.SetSurfaceReady(false);
            graphicsTeardownGeneration = unavailableGraphicsGeneration;
            graphicsTeardownContext = unavailableContext;
            releaseRetiringGraphicsHost = releaseHost;
            ARRenderGenerationBridge.Suspend(Interlocked.Read(ref currentSessionGeneration), unavailableGraphicsGeneration);
            ARCameraTextureBridge.SuspendProcessing(TimeSpan.Zero);
            return graphicsTeardownTask = Task.Run(() => RetireGraphicsContextAsync(
                unavailableContext, unavailableGraphicsGeneration));
        }
    }

    private async Task RetireGraphicsContextAsync(
        VKGraphicsContext unavailableContext,
        long unavailableGraphicsGeneration)
    {
        ReleasePendingCameraFrame();
        InvalidatePublishedFrameState();
        InvalidateCapabilitySnapshot("The Vulkan graphics surface reached its owner-thread boundary.");
        Log.Info(Tag, $"ARCORE_VULKAN_TEARDOWN_BEGIN graphicsGeneration={unavailableGraphicsGeneration}.");

        // A shutdown may already hold lifecycleGate while awaiting this same
        // teardown. Request producer pause without making GPU cleanup wait on it.
        if (!runIntent.IsShutdown) TrackTransition(PauseForLifecycleAsync(), "Retiring Android AR surface");

        await ARCameraTextureBridge.ExecuteDrawThreadTeardownAtSurfaceBoundaryAsync(unavailableGraphicsGeneration,
            () => TeardownGraphicsResourcesOnDrawThread(unavailableContext, unavailableGraphicsGeneration)).ConfigureAwait(false);

        // Keep the host resources reachable if teardown fails before release.
        // The bridge has drained the GPU and permanently suspended this owner.
        releaseRetiringGraphicsHost!.Invoke();
        lock (graphicsTeardownLock)
        {
            releaseRetiringGraphicsHost = null;
            retireGraphicsHost = null;
            graphicsTeardownContext = null;
        }
    }

    private void TeardownGraphicsResourcesOnDrawThread(
        VKGraphicsContext unavailableContext,
        long unavailableGraphicsGeneration)
    {
        // All callbacks for this draw owner have been excluded. No new
        // submission or presentation can race the device-idle barrier.
        bool deviceLost = EvergineArCameraFrameImporter.DrainDeviceForTeardown(
            unavailableContext);

        Log.Info(
            Tag,
            "ARCORE_VULKAN_GPU_IDLE " +
            $"graphicsGeneration={unavailableGraphicsGeneration}, deviceLost={deviceLost}.");

        ARCameraBackgroundBehavior.TeardownGraphicsGeneration(
            unavailableGraphicsGeneration);

        ARCameraSpatialController.TeardownGraphicsGeneration(
            unavailableGraphicsGeneration);

        ARCameraTextureBridge.Clear();
        ARCameraPoseBridge.Clear();
        ARDepthOcclusionBridge.Clear();
        ARGroundStateBridge.Clear(
            "Vulkan graphics generation teardown");
        long clearedFloodVersion =
            ARFloodDepthBridge.Clear(
                "Vulkan graphics generation teardown");

        ARFloodDepthBridge.AcknowledgeDrawThreadVersion(
            clearedFloodVersion);
        ARRouteBridge.Clear();

        IArCameraFrameImporter? currentImporter = importer;
        currentImporter?.RebindDrawThread();
        currentImporter?.DisposeAfterDeviceDrain();

        if (ReferenceEquals(importer, currentImporter))
        {
            importer = null;
            pendingCameraConversionMetadata = null;
        }

        lastProcessedTimestamp = long.MinValue;

        Log.Info(
            Tag,
            "ARCORE_VULKAN_DRAW_TEARDOWN_ACK " +
            $"graphicsGeneration={unavailableGraphicsGeneration}, " +
            $"rejectedStaleCallbacks=" +
            $"{ARRenderGenerationBridge.RejectedCallbackCount}.");
    }

    private void StartFrameLoop(
        long sessionGeneration)
    {
        if (session is null)
        {
            Log.Warn(
                Tag,
                "Cannot start ARCore frame loop because Session is null.");

            return;
        }

        if (sessionPaused || !runIntent.ShouldRun)
        {
            Log.Debug(
                Tag,
                "Automatic ARCore frame loop not started because Session is paused.");

            return;
        }

        if (sessionGeneration <= 0 ||
            sessionGeneration !=
                Interlocked.Read(
                    ref currentSessionGeneration))
        {
            Log.Debug(
                Tag,
                "Discarded stale frame-loop start request: " +
                $"requestedGeneration={sessionGeneration}, " +
                $"currentGeneration={Interlocked.Read(ref currentSessionGeneration)}.");

            return;
        }

        if (frameLoopTask is not null &&
            !frameLoopTask.IsCompleted)
        {
            Log.Debug(
                Tag,
                "Automatic ARCore frame loop is already running.");

            return;
        }

        frameLoopCancellation?.Dispose();

        frameLoopCancellation =
            new CancellationTokenSource();

        CancellationToken cancellationToken =
            frameLoopCancellation.Token;

        frameLoopTask =
            Task.Run(
                () => RunFrameLoop(
                    sessionGeneration,
                    cancellationToken),
                cancellationToken);

        Log.Debug(
            Tag,
            "Automatic ARCore frame loop started.");
    }

    private void RunFrameLoop(
        long sessionGeneration,
        CancellationToken cancellationToken)
    {
        Log.Debug(
            Tag,
            "ARCore frame loop worker entered.");

        long lastIteration = Environment.TickCount64;
        using var watchdogCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = MonitorCameraFrameLoopAsync(sessionGeneration, () => Interlocked.Read(ref lastIteration),
            watchdogCancellation.Token);

#if RESCUAR_DIAGNOSTICS
        long profileRun = ARPerformanceProfile.BeginRun(sessionGeneration, Interlocked.Read(ref graphicsGeneration));
#endif
        try
        {
            RefreshPowerThermalDecisionIfNeeded(
                force: true);

            while (!cancellationToken.IsCancellationRequested &&
                   sessionGeneration ==
                       Interlocked.Read(
                           ref currentSessionGeneration))
            {
                long iterationStartedTimestamp =
                    Environment.TickCount64;

                CameraFrameAttempt? attempt = UpdateFrameSerialized(
                    sessionGeneration,
                    cancellationToken);
                Interlocked.Exchange(ref lastIteration, Environment.TickCount64);
                if (attempt is { } observed && !HandleCameraFrameAttempt(observed, cancellationToken))
                    break;

                RefreshPowerThermalDecisionIfNeeded(
                    force: false);

                ApplyFrameWorkloadDelay(
                    iterationStartedTimestamp,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during normal shutdown.
        }
        catch (Exception exception)
        {
            Log.Error(
                Tag,
                $"Automatic ARCore frame loop terminated: {exception}");
            HandleUnexpectedCameraFrameLoopExit(sessionGeneration, exception, cancellationToken);
        }
        finally
        {
            watchdogCancellation.Cancel();
#if RESCUAR_DIAGNOSTICS
            ARPerformanceProfile.EndRun(profileRun);
#endif
            Log.Debug(
                Tag,
                "ARCore frame loop worker exited.");
        }
    }

    private CameraFrameAttempt? UpdateFrameSerialized(
        long sessionGeneration,
        CancellationToken cancellationToken)
    {
        // Keep the worker alive until the serialized pause drains it. A brief
        // surface loss followed by a superseding resume must not leave a
        // retiring worker mistaken for an active camera producer.
        if (!runIntent.ShouldRun) return null;

        if (sessionGeneration !=
            Interlocked.Read(
                ref currentSessionGeneration))
        {
            return null;
        }

        if (session is null)
        {
            return null;
        }

        if (sessionPaused)
        {
            return null;
        }

        bool gateEntered =
            false;

        try
        {
            bool entered =
                updateGate.Wait(
                    FrameUpdateGateTimeoutMilliseconds,
                    cancellationToken);

            if (!entered)
            {
                RecordSerializedFrameDrop(
                    sessionGeneration);

                var run = CurrentCameraFrameRun();
                if (run.Session != sessionGeneration || sessionPaused || !OwnsCameraFrameRun(run)) return null;
                return new CameraFrameAttempt(run,
                    Interlocked.Read(ref cameraFramePublicationCycle), ArCameraFrameAcquisitionEvent.MissingFrame);
            }

            gateEntered =
                true;

            /*
             * Re-check after entering the gate. A newer pause, shutdown, or
             * session generation may have superseded this queued frame.
             */
            if (!runIntent.ShouldRun || sessionPaused ||
                sessionGeneration !=
                    Interlocked.Read(
                        ref currentSessionGeneration))
            {
                return null;
            }

            return UpdateFrameInternal(
                sessionGeneration);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (gateEntered)
            {
                updateGate.Release();
            }
        }
    }

    private void RecordSerializedFrameDrop(
        long sessionGeneration)
    {
        droppedSerializedFrameCount++;

        long now =
            Environment.TickCount64;

        if (lastFrameDropLogTimestamp !=
                long.MinValue &&
            now -
                lastFrameDropLogTimestamp <
                    FrameDropLogIntervalMilliseconds)
        {
            return;
        }

        lastFrameDropLogTimestamp =
            now;

        Log.Warn(
            Tag,
            "Dropped stale/bounded ARCore frame work while waiting for the " +
            "serialized session gate: " +
            $"sessionGeneration={sessionGeneration}, " +
            $"droppedFrames={droppedSerializedFrameCount}, " +
            $"waitLimitMs={FrameUpdateGateTimeoutMilliseconds}.");
    }

    private CameraFrameAttempt? UpdateFrameInternal(
        long sessionGeneration)
    {
        Session? currentSession =
            session;

        if (currentSession is null)
        {
            return null;
        }

        ArCameraFrameRun run = CurrentCameraFrameRun();
        if (run.Session != sessionGeneration || !OwnsCameraFrameRun(run)) return null;
        long publicationCycle = Interlocked.Read(ref cameraFramePublicationCycle);
        var missingFrame = new CameraFrameAttempt(run, publicationCycle, ArCameraFrameAcquisitionEvent.MissingFrame);

        try
        {
            ApplyDisplayGeometryIfNeeded(
                currentSession);

            ARRenderGenerationToken renderGeneration =
                CaptureRenderGeneration(sessionGeneration);

            if (!ARRenderGenerationBridge.TryAcceptCallback(
                    renderGeneration,
                    "session-frame-update"))
            {
                return null;
            }

            Frame? frame;
#if RESCUAR_DIAGNOSTICS
            using (AndroidArTrace.Begin("RescuAR.AR.SessionUpdate"))
#endif
                frame = currentSession.Update();

            if (frame is null) return missingFrame;

            ArCoreJniOwnershipDiagnostics.Record(
                "Frame",
                "Session.Update",
                "BORROWED_WRAPPER");

            long timestamp =
                frame.Timestamp;

            if (timestamp <= 0 || timestamp <= lastProcessedTimestamp) return missingFrame;

            lastProcessedTimestamp =
                timestamp;

            ARFrameMetadata frameMetadata =
                CaptureFrameMetadata(
                    renderGeneration,
                    timestamp);

            if (!frameMetadata.IsValid)
            {
                RecordFrameCoherenceDrop(
                    "invalid display-geometry metadata",
                    renderGeneration,
                    timestamp);

                return missingFrame;
            }

            RecordCameraFrameStage(CameraFrameStage.Acquired, frameMetadata, publicationCycle, Environment.TickCount64);
            RecordProcessedFrame();

            ArCoreCamera camera =
                frame.Camera;

            /*
             * Capture user zoom exactly once for this ARCore frame. Camera
             * UVs, projection, depth mapping, and screen-space hit tests must
             * all use the same ratio to preserve AR registration.
             */
            float frameZoomRatio =
                cameraZoomRatio;
            frameMetadata = frameMetadata with { CameraZoomRatio = frameZoomRatio };

            PublishSpatialPose(
                frame,
                camera,
                frameZoomRatio,
                frameMetadata);

            LogTextureIntrinsicsOnce(
                camera);

            LogCurrentWorkloadDemand();

            TryPublishDepthOcclusionFrame(
                frame,
                camera,
                frameZoomRatio,
                frameMetadata);

            if (captureCpuDiagnosticRequested)
            {
                bool captureFinished =
                    TryCaptureCpuDiagnosticImage(
                        frame);

                if (captureFinished)
                {
                    captureCpuDiagnosticRequested =
                        false;
                }
            }

            HardwareBuffer? hardwareBuffer =
                frame.HardwareBuffer;

            if (hardwareBuffer is null) return missingFrame;

            ArCoreJniOwnershipDiagnostics.Record(
                "HardwareBuffer",
                "Frame.HardwareBuffer",
                "OWNED_UNTIL_CLOSE");

            bool ownershipTransferred =
                false;

            try
            {
                if (!hasInspectedHardwareBuffer)
                {
                    hasInspectedHardwareBuffer =
                        true;

                    InspectHardwareBuffer(
                        hardwareBuffer);
                }

                if (!CanPublishCameraFrame(renderGeneration, publicationCycle)) return null;

                float[] cameraUv =
                    TransformCameraUv(
                        frame,
                        frameZoomRatio);

                GetAppliedDisplaySize(
                    out uint outputWidth,
                    out uint outputHeight);

                ownershipTransferred = QueuePendingCameraFrame(frameMetadata, publicationCycle,
                    hardwareBuffer, cameraUv, outputWidth, outputHeight);

                // A healthy camera buffer also counts during a GPU import backoff.
                return missingFrame with { Event = ArCameraFrameAcquisitionEvent.FrameReady };
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    CloseHardwareBuffer(
                        hardwareBuffer);
                }
            }
        }
        catch (Exception exception)
        {
            return missingFrame with { Event = ArCameraFrameAcquisitionPolicy.Classify(exception), Error = exception };
        }
    }

    private bool QueuePendingCameraFrame(
        ARFrameMetadata metadata,
        long publicationCycle,
        HardwareBuffer hardwareBuffer,
        float[] cameraUv,
        uint outputWidth,
        uint outputHeight)
    {
        if (!CanAttemptCameraImport(metadata.Generation.GraphicsGeneration)) return false;

        PendingCameraFrame? replacedFrame;

        lock (pendingCameraFrameLock)
        {
            if (!CanPublishCameraFrame(metadata.Generation, publicationCycle)) return false;
            replacedFrame =
                pendingCameraFrame;

            pendingCameraFrame =
                new(metadata, publicationCycle, hardwareBuffer, cameraUv, outputWidth, outputHeight);
        }

        /*
         * Never allow a backlog of HardwareBuffers. If the draw thread is
         * slower than ARCore, only the newest frame is useful for passthrough.
         */
        replacedFrame?.Dispose();
        return true;
    }

    private bool ProcessPendingCameraFrameOnDrawThread()
    {
        if (pendingCameraConversionMetadata is { } submittedMetadata)
        {
            try
            {
                var completedTexture = importer?.TryCompletePendingImport();
                if (completedTexture is null) return true;
                pendingCameraConversionMetadata = null;
                RecordCameraConversionCompleted(submittedMetadata, pendingCameraConversionCycle);
                if (!CanPublishCameraFrame(submittedMetadata.Generation, pendingCameraConversionCycle)) return true;
                if (Environment.TickCount64 - cameraConversionStartedAt >
                    ARCameraTextureBridge.MaximumTextureAgeMilliseconds)
                {
                    ARCameraTextureBridge.Clear();
                    return true;
                }
                RecordCameraImportSuccess();
                return !ARCameraTextureBridge.Publish(submittedMetadata, completedTexture);
            }
            catch (Exception exception)
            {
                HandleCameraImportFailure(exception, submittedMetadata.Generation.GraphicsGeneration);
                return true;
            }
        }

        PendingCameraFrame? pendingFrame;

        lock (pendingCameraFrameLock)
        {
            pendingFrame =
                pendingCameraFrame;

            pendingCameraFrame =
                null;
        }

        if (pendingFrame is null)
        {
            return false;
        }

        if (!CanPublishCameraFrame(pendingFrame.Metadata.Generation, pendingFrame.PublicationCycle))
        {
            pendingFrame.Dispose();
            return false;
        }

        if (!CanAttemptCameraImport(
                pendingFrame.Metadata.Generation.GraphicsGeneration))
        {
            pendingFrame.Dispose();
            return false;
        }

        try
        {
            VKGraphicsContext? currentGraphicsContext =
                graphicsContext;

            if (currentGraphicsContext is null)
            {
                return false;
            }

            importer ??=
                CreateImporter(
                    currentGraphicsContext);

            try
            {
                cameraConversionStartedAt = Environment.TickCount64;
                RecordCameraFrameStage(CameraFrameStage.ConversionStarted, pendingFrame.Metadata, pendingFrame.PublicationCycle,
                    cameraConversionStartedAt);
                var texture =
                    importer.Import(
                        pendingFrame.HardwareBuffer,
                        pendingFrame.CameraUv,
                        pendingFrame.OutputWidth,
                        pendingFrame.OutputHeight);
                RecordCameraFrameStage(CameraFrameStage.Submitted, pendingFrame.Metadata, pendingFrame.PublicationCycle,
                    Environment.TickCount64);

                if (texture is null)
                {
                    Interlocked.Increment(ref deferredCameraConversions);
                    pendingCameraConversionMetadata = pendingFrame.Metadata;
                    pendingCameraConversionCycle = pendingFrame.PublicationCycle;
                    ARCameraTextureBridge.Clear();
                    // Do not sample the single RGBA target while its conversion
                    // is pending. Later draw callbacks poll without blocking.
                    return true;
                }

                RecordCameraConversionCompleted(pendingFrame.Metadata, pendingFrame.PublicationCycle);
                if (!CanPublishCameraFrame(pendingFrame.Metadata.Generation, pendingFrame.PublicationCycle)) return true;
                RecordCameraImportSuccess();

                return !ARCameraTextureBridge.Publish(
                    pendingFrame.Metadata,
                    texture);
            }
            catch (Exception exception)
            {
                HandleCameraImportFailure(
                    exception,
                    pendingFrame.Metadata.Generation.GraphicsGeneration);
                return true;
            }
        }
        finally
        {
            pendingFrame.Dispose();
        }
    }

    private void ReleasePendingCameraFrame()
    {
        PendingCameraFrame? pendingFrame;

        lock (pendingCameraFrameLock)
        {
            pendingFrame =
                pendingCameraFrame;

            pendingCameraFrame =
                null;
        }

        pendingFrame?.Dispose();
    }

    private void RecordCameraConversionCompleted(ARFrameMetadata metadata, long publicationCycle)
    {
        Interlocked.Increment(ref completedCameraConversions);
        long now = Environment.TickCount64;
        RecordCameraFrameStage(CameraFrameStage.Converted, metadata, publicationCycle, now);
        long elapsed = Math.Max(0, now - cameraConversionStartedAt);
        long previous = Interlocked.Read(ref maximumCameraConversionMilliseconds);
        while (elapsed > previous)
        {
            long observed = Interlocked.CompareExchange(ref maximumCameraConversionMilliseconds, elapsed, previous);
            if (observed == previous) break;
            previous = observed;
        }
    }

    private static void CloseHardwareBuffer(
        HardwareBuffer hardwareBuffer)
    {
        ArCoreJniOwnershipDiagnostics.Record(
            "HardwareBuffer",
            "CloseHardwareBuffer",
            "CLOSE_AND_DISPOSE");

        try
        {
            hardwareBuffer.Close();
        }
        catch (Exception exception)
        {
            Log.Warn(
                Tag,
                "HardwareBuffer.Close() failed: " +
                $"{exception.GetType().Name}: " +
                $"{exception.Message}");
        }

        try
        {
            hardwareBuffer.Dispose();
        }
        catch (Exception exception)
        {
            Log.Warn(Tag, $"HardwareBuffer.Dispose() failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private sealed class PendingCameraFrame : IDisposable
    {
        private HardwareBuffer? hardwareBuffer;

        public PendingCameraFrame(
            ARFrameMetadata metadata,
            long publicationCycle,
            HardwareBuffer hardwareBuffer,
            float[] cameraUv,
            uint outputWidth,
            uint outputHeight)
        {
            Metadata =
                metadata;
            PublicationCycle = publicationCycle;

            this.hardwareBuffer =
                hardwareBuffer
                ?? throw new ArgumentNullException(
                    nameof(hardwareBuffer));

            CameraUv =
                cameraUv
                ?? throw new ArgumentNullException(
                    nameof(cameraUv));

            OutputWidth =
                outputWidth;

            OutputHeight =
                outputHeight;
        }

        public HardwareBuffer HardwareBuffer =>
            hardwareBuffer
            ?? throw new ObjectDisposedException(
                nameof(PendingCameraFrame));

        public ARFrameMetadata Metadata { get; }

        public long PublicationCycle { get; }

        public float[] CameraUv { get; }

        public uint OutputWidth { get; }

        public uint OutputHeight { get; }

        public void Dispose()
        {
            HardwareBuffer? buffer =
                Interlocked.Exchange(
                    ref hardwareBuffer,
                    null);

            if (buffer is not null)
            {
                CloseHardwareBuffer(
                    buffer);
            }
        }
    }

    /// <summary>
    /// Publishes the newest valid ARCore display-oriented camera pose and,
    /// once ARCore has a usable horizontal upward-facing plane, places the
    /// diagnostic capsule on that detected ground surface.
    /// </summary>
    private void PublishSpatialPose(
        Frame frame,
        ArCoreCamera camera,
        float zoomRatio,
        ARFrameMetadata frameMetadata)
    {
        long captureWorldFrame = ARCameraSpatialController.WorldFrameGeneration;
        long timestamp =
            frameMetadata.FrameTimestamp;

        string trackingState =
            camera.TrackingState.ToString();

        string trackingFailureReason =
            camera.TrackingFailureReason.ToString();

        ARTrackingStateBridge.TrackingSnapshot trackingSnapshot =
            ARTrackingStateBridge.PublishObservation(
                frameMetadata.Generation.SessionGeneration,
                trackingState,
                trackingFailureReason,
                timestamp,
                depthModeEnabled);

        LogTrackingTransitionIfNeeded(
            trackingState,
            trackingFailureReason,
            timestamp,
            trackingSnapshot);

        if (!trackingState.Equals(
                "Tracking",
                StringComparison.OrdinalIgnoreCase))
        {
            /*
             * Cancel any stale-anchor release countdown as soon as camera
             * tracking itself becomes unavailable. A PAUSED camera cannot
             * provide evidence that the retained anchor is permanently stale.
             */
            InvalidatePendingRecoveryCountdown();

            ARFloodDepthBridge.Clear(
                "ARCore camera tracking unavailable");

            ARGroundStateBridge.Suspend(
                frameMetadata.Generation,
                "ARCore camera tracking unavailable");

            ARCameraPoseBridge.PublishTrackingUnavailable(
                trackingFailureReason,
                frameMetadata,
                captureWorldFrame,
                trackingSnapshot.TrackingEpoch);

            LogSpatialPoseTelemetryIfNeeded(
                trackingState,
                trackingFailureReason);

            return;
        }

        using Google.AR.Core.Pose? pose =
            camera.DisplayOrientedPose;

        if (pose is null)
        {
            Log.Warn(
                SpatialPoseTag,
                "DisplayOrientedPose returned null while ARCore reported TRACKING. " +
                "Holding the last valid Evergine camera pose.");

            InvalidatePendingRecoveryCountdown();

            ARFloodDepthBridge.Clear(
                "ARCore display-oriented pose unavailable");

            ARGroundStateBridge.Suspend(
                frameMetadata.Generation,
                "ARCore display-oriented pose unavailable");

            ARCameraPoseBridge.PublishTrackingUnavailable(
                trackingFailureReason,
                frameMetadata,
                captureWorldFrame,
                trackingSnapshot.TrackingEpoch);

            LogSpatialPoseTelemetryIfNeeded(
                trackingState,
                trackingFailureReason);

            return;
        }

        ArCoreJniOwnershipDiagnostics.Record(
            "Pose",
            "Camera.DisplayOrientedPose",
            "USING_DISPOSE");

        float[] translation =
            new float[3];

        float[] rotation =
            new float[4];

        pose.GetTranslation(
            translation,
            0);

        pose.GetRotationQuaternion(
            rotation,
            0);

        float[] projection =
            new float[16];

        camera.GetProjectionMatrix(
            projection,
            0,
            SpatialProjectionNearPlane,
            SpatialProjectionFarPlane);

        ApplyCameraZoomToProjection(
            projection,
            zoomRatio);

        /*
         * MOVING LOCAL AR FRAME
         * ---------------------
         * A ground anchor is a nearby spatial reference, not a permanent
         * city-scale origin. Retire it after the pedestrian has moved beyond
         * the configured local radius or its sustained height becomes
         * implausible. The existing frame loop then acquires a replacement
         * floor anchor close to the current camera.
         */
        TryRetireGroundAnchorBeyondLocalWindow(
            translation[0],
            translation[1],
            translation[2]);

        /*
         * Keep searching until a real upward-facing horizontal floor plane
         * is acquired. This also runs after a short non-tracking-anchor delay
         * so a validated replacement can be prepared before the old anchor is
         * detached. The fast path uses world-space downward rays around the
         * tracked camera; the visible-floor screen sweep remains as a fallback.
         */
        bool shouldSearchForGroundAnchor =
            spatialGroundAnchor is null ||
            ShouldSearchForProactiveGroundAnchorReplacement();

        groundDepthRequested =
            shouldSearchForGroundAnchor;

        if (shouldSearchForGroundAnchor)
        {
            ARGroundStateBridge.GroundStateSnapshot groundState =
                ARGroundStateBridge.Current;

            if (groundState.Trust == ARGroundTrust.None &&
                (groundState.RenderGeneration.SessionGeneration !=
                    frameMetadata.Generation.SessionGeneration ||
                 (groundState.State != ARGroundLifecycleState.Searching &&
                  groundState.State != ARGroundLifecycleState.Recovering)))
            {
                ARGroundStateBridge.BeginSearch(
                    frameMetadata.Generation,
                    spatialGroundAnchor is not null,
                    spatialGroundAnchor is null
                        ? "initial floor acquisition"
                        : "validated replacement floor acquisition");
            }

            TryCreateSpatialGroundAnchor(
                frame,
                translation,
                zoomRatio);
        }

        bool anchorAvailable =
            TryGetSpatialGroundAnchorPose(
                out float anchorX,
                out float anchorY,
                out float anchorZ,
                out System.Numerics.Quaternion? anchorRotation);

        if (anchorAvailable)
        {
            if (IsGroundAnchorProvisional)
            {
                ARGroundStateBridge.PublishProvisional(
                    frameMetadata.Generation,
                    "camera-relative provisional ground");
            }
            else if (ARGroundStateBridge.Current.Trust !=
                     ARGroundTrust.Verified)
            {
                ARGroundStateBridge.PublishVerified(
                    frameMetadata.Generation,
                    "tracked ARCore ground anchor resumed");
            }

            if (hasProvisionalGroundReference)
            {
                RegisterProvisionalGroundVerification();
            }

            ClearProvisionalGroundReference(
                "verified ARCore ground anchor is tracking");
        }
        else if (spatialGroundAnchor is null)
        {
            anchorAvailable =
                TryGetProvisionalGroundReference(
                    translation,
                    frameMetadata.Generation,
                    out anchorX,
                    out anchorY,
                    out anchorZ);
        }

        if (anchorAvailable &&
            ARGroundStateBridge.Current.RenderGeneration !=
                frameMetadata.Generation)
        {
            ARGroundStateBridge.RefreshRenderGeneration(
                frameMetadata.Generation,
                "ground reference carried into current display geometry");
        }

        if (!anchorAvailable)
        {
            ARFloodDepthBridge.Clear(
                "ARCore ground reference unavailable");
        }

        /*
         * Publish camera, projection, anchor, tracking, and timestamp as one
         * coherent snapshot.
         */
        ARGroundStateBridge.GroundStateSnapshot frameGroundState =
            ARGroundStateBridge.Current;

        if (!anchorAvailable)
        {
            frameGroundState =
                frameGroundState with
                {
                    Trust = ARGroundTrust.None
                };
        }

        ARCameraPoseBridge.PublishFrame(
            true,
            trackingFailureReason,
            translation[0],
            translation[1],
            translation[2],
            rotation[0],
            rotation[1],
            rotation[2],
            rotation[3],
            projection,
            SpatialProjectionNearPlane,
            SpatialProjectionFarPlane,
            frameGroundState,
            anchorX,
            anchorY,
            anchorZ,
            frameMetadata,
            anchorRotation,
            captureWorldFrame,
            trackingSnapshot.TrackingEpoch);


        /*
         * Start/clear retained-anchor recovery from the ARCore frame cadence
         * rather than waiting for CameraPage's one-second diagnostics tick.
         * The method is non-blocking here; any delayed release queues on the
         * update gate asynchronously.
         */
        if (spatialGroundAnchor is not null)
        {
            TryRecoverGroundAnchorIfNeeded();
        }

        LogSpatialPoseTelemetryIfNeeded(
            trackingState,
            trackingFailureReason);
    }

    private void TryCreateSpatialGroundAnchor(
        Frame frame,
        float[] cameraTranslation,
        float zoomRatio)
    {
        long now =
            Environment.TickCount64;

        if (nextGroundPlaneSearchTimestamp !=
                long.MinValue &&
            now <
                nextGroundPlaneSearchTimestamp)
        {
            return;
        }

        nextGroundPlaneSearchTimestamp =
            now + GetGroundProbeIntervalMilliseconds();

        if (groundPlaneSearchStartedTimestamp ==
            long.MinValue)
        {
            groundPlaneSearchStartedTimestamp =
                now;
        }

        int viewportWidth;
        int viewportHeight;

        lock (displayGeometryLock)
        {
            viewportWidth =
                requestedDisplayWidth;

            viewportHeight =
                requestedDisplayHeight;
        }

        if (viewportWidth <= 0 ||
            viewportHeight <= 0 ||
            cameraTranslation is null ||
            cameraTranslation.Length < 3)
        {
            return;
        }

        if (!TryBeginGroundProbeSweep(now))
        {
            return;
        }

        groundPlaneSearchSweepCount++;

        bool reducedProbeSweep =
            depthModeEnabled &&
            groundDepthUnavailableSweepCount >=
                GroundDepthUnavailableSweepsBeforeReducedProbing &&
            groundPlaneSearchSweepCount %
                GroundReducedProbeFullSweepCadence !=
                    0;

        ResetGroundPlaneSweepCandidate();

        bool usableEvidenceObserved = false;

        groundDepthConfidenceRecordedThisSweep = false;
        groundDepthSweepSupportCount = 0;
        groundDepthSweepCandidateX = 0.0f;
        groundDepthSweepCandidateY = 0.0f;
        groundDepthSweepCandidateZ = 0.0f;

        if (!hasLoggedGroundPlaneSearch)
        {
            hasLoggedGroundPlaneSearch =
                true;

            Log.Debug(
                SpatialPoseTag,
                "Searching for ARCore ground with V6 safe-margin adaptive acquisition: " +
                $"depthEnabled={depthModeEnabled}, " +
                $"{GroundPlaneWorldDownSearchPattern.Length} world-down Plane ray + " +
                $"{GroundPlaneSearchPattern.Length} lower-view screen rays, " +
                $"viewport={viewportWidth}x{viewportHeight}, " +
                $"sweepInterval={GroundPlaneSearchIntervalMilliseconds}ms. " +
                $"planeSpatialSupport={GroundPlaneRequiredSpatialSamples}, " +
                $"depthConfidence={GroundDepthValidSweepsRequired}/" +
                $"{GroundDepthConfidenceWindowSweeps}. " +
                $"reducedProbeAfter=" +
                $"{GroundDepthUnavailableSweepsBeforeReducedProbing} misses, " +
                $"fullSweepCadence={GroundReducedProbeFullSweepCadence}. " +
                "Preference=spatially supported upward Plane; " +
                "fallback=rolling-confidence upward DepthPoint.");
        }

        /*
         * Plane fast path. All probes run in the same ARCore frame. Two
         * separated, height-consistent hits can therefore acquire a valid
         * floor Plane in one sweep without trusting one raised surface hit.
         */
        float[] worldRayOrigin =
            new float[3];

        ARGroundProbePlan probePlan = ARGroundProbePlan.Create(
            powerThermalDecision.MaximumGroundProbesPerSweep,
            reducedProbeSweep);

        for (int sampleIndex = 0;
             sampleIndex <
                probePlan.WorldDownProbes;
             sampleIndex++)
        {
            if (!TryConsumeGroundProbeBudget(now))
            {
                break;
            }

            (float xOffset,
             float zOffset) =
                GroundPlaneWorldDownSearchPattern[
                    sampleIndex];

            worldRayOrigin[0] =
                cameraTranslation[0] +
                xOffset;

            worldRayOrigin[1] =
                cameraTranslation[1];

            worldRayOrigin[2] =
                cameraTranslation[2] +
                zOffset;

            var hitResults =
                frame.HitTest(
                    worldRayOrigin,
                    0,
                    GroundPlaneWorldDownDirection,
                    0);

            groundPlaneSearchHitTestCount++;

            if (TryCreatePlaneGroundAnchorFromHits(
                    hitResults,
                    now,
                    cameraTranslation[1],
                    "PLANE_WORLD_DOWN",
                    sampleIndex,
                    GroundPlaneWorldDownSearchPattern.Length,
                    $"origin=({worldRayOrigin[0]:F2},{worldRayOrigin[1]:F2},{worldRayOrigin[2]:F2}), " +
                    "direction=(0.00,-1.00,0.00)"))
            {
                return;
            }
        }

        /*
         * Lower-view samples. Every sample may acquire a real Plane. The
         * nearby lower-view samples support rolling Depth confidence for
         * approximately the same physical patch.
         */
        for (int sampleIndex = 0;
             sampleIndex <
                probePlan.ScreenProbes;
             sampleIndex++)
        {
            if (!TryConsumeGroundProbeBudget(now))
            {
                break;
            }

            (float normalizedX,
             float normalizedY) =
                GroundPlaneSearchPattern[
                    sampleIndex];

            if (normalizedX is < 0.08f or > 0.92f ||
                normalizedY is < 0.08f or > 0.92f)
            {
                RecordGroundProbeRejection(GroundProbeRejection.Edge);
                continue;
            }

            float arCoreNormalizedX =
                MapZoomedViewCoordinateToArCoreView(
                    normalizedX,
                    zoomRatio);

            float arCoreNormalizedY =
                MapZoomedViewCoordinateToArCoreView(
                    normalizedY,
                    zoomRatio);

            float hitX =
                viewportWidth *
                arCoreNormalizedX;

            float hitY =
                viewportHeight *
                arCoreNormalizedY;

            var hitResults =
                frame.HitTest(
                    hitX,
                    hitY);

            groundPlaneSearchHitTestCount++;

            string sampleDescription =
                $"displayNormalized=({normalizedX:F2},{normalizedY:F2}), " +
                $"arCoreNormalized=({arCoreNormalizedX:F2},{arCoreNormalizedY:F2}), " +
                $"zoom={zoomRatio:0.#}x, screen=({hitX:F1},{hitY:F1})";

            if (TryCreatePlaneGroundAnchorFromHits(
                    hitResults,
                    now,
                    cameraTranslation[1],
                    "PLANE_SCREEN",
                    sampleIndex,
                    GroundPlaneSearchPattern.Length,
                    sampleDescription))
            {
                return;
            }

            if (depthModeEnabled &&
                sampleIndex < GroundDepthCandidateSampleCount)
            {
                bool depthAnchorCreated =
                    TryCreateDepthGroundAnchorFromHits(
                        hitResults,
                        now,
                        cameraTranslation[1],
                        sampleIndex,
                        GroundPlaneSearchPattern.Length,
                        sampleDescription,
                        out bool acceptableDepthCandidateObserved);

                usableEvidenceObserved |=
                    acceptableDepthCandidateObserved;

                if (depthAnchorCreated)
                {
                    return;
                }
            }
        }

        if (depthModeEnabled &&
            !groundDepthConfidenceRecordedThisSweep)
        {
            RecordGroundDepthConfidenceSample(valid: false);
            groundDepthUnavailableSweepCount++;
        }
        else if (groundDepthConfidenceRecordedThisSweep)
        {
            groundDepthUnavailableSweepCount = 0;
        }

        usableEvidenceObserved |=
            groundPlaneSweepCandidateSupportCount > 0;

        CompleteGroundProbeSweep(
            now,
            usableEvidenceObserved);

        if (lastGroundPlaneSearchProgressLogTimestamp ==
                long.MinValue ||
            now -
                lastGroundPlaneSearchProgressLogTimestamp >=
                GroundPlaneSearchProgressLogIntervalMilliseconds)
        {
            lastGroundPlaneSearchProgressLogTimestamp =
                now;

            long elapsedMilliseconds =
                Math.Max(
                    0,
                    now -
                    groundPlaneSearchStartedTimestamp);

            Log.Debug(
                SpatialPoseTag,
                "Ground acquisition still active: " +
                $"depthEnabled={depthModeEnabled}, " +
                $"depthConfidence={groundDepthConfidenceValidSweepCount}/" +
                $"{GroundDepthConfidenceWindowSweeps}, " +
                $"depthSamples={groundDepthConfidenceWindowCount}, " +
                $"depthUnavailableSweeps={groundDepthUnavailableSweepCount}, " +
                $"reducedProbe={reducedProbeSweep}, " +
                $"sweeps={groundPlaneSearchSweepCount}, " +
                $"hitTests={groundPlaneSearchHitTestCount}, " +
                $"elapsed={elapsedMilliseconds}ms. " +
                (depthModeEnabled
                    ? "Keep the floor visible along the bottom of the camera view and move slowly."
                    : "Depth unavailable; keep textured floor visible while ARCore expands its Plane polygon."));
        }
    }

    private bool TryCreatePlaneGroundAnchorFromHits(
        IEnumerable<Google.AR.Core.HitResult> hitResults,
        long acquisitionTimestamp,
        float cameraY,
        string method,
        int sampleIndex,
        int sampleCount,
        string sampleDescription)
    {
        bool planeObserved = false;

        foreach (Google.AR.Core.HitResult hit in hitResults)
        {
            ArCoreJniOwnershipDiagnostics.Record(
                "HitResult",
                "TryCreatePlaneGroundAnchorFromHits",
                "ENUMERATED_BORROWED_WRAPPER");

            if (hit.Trackable is not ArCorePlane plane)
            {
                continue;
            }

            planeObserved = true;

            ArCoreJniOwnershipDiagnostics.Record(
                "Plane",
                "HitResult.Trackable",
                "BORROWED_WRAPPER");

            using Google.AR.Core.Pose? hitPose =
                hit.HitPose;

            if (hitPose is null)
            {
                continue;
            }

            ArCoreJniOwnershipDiagnostics.Record(
                "Pose",
                "HitResult.HitPose.Plane",
                "USING_DISPOSE");

            if (!plane.IsPoseInPolygon(
                    hitPose))
            {
                continue;
            }

            using Google.AR.Core.Pose? planeCenterPose =
                plane.CenterPose;

            if (planeCenterPose is null)
            {
                continue;
            }

            ArCoreJniOwnershipDiagnostics.Record(
                "Pose",
                "Plane.CenterPose",
                "USING_DISPOSE");

            float[]? planeNormal =
                planeCenterPose.GetTransformedAxis(
                    1,
                    1.0f);

            if (planeNormal is null ||
                planeNormal.Length < 3 ||
                planeNormal[1] < 0.75f)
            {
                RecordGroundProbeRejection(GroundProbeRejection.Normal);
                continue;
            }

            float[] hitTranslation =
                new float[3];

            hitPose.GetTranslation(
                hitTranslation,
                0);

            if (!LocalArNavigationPolicy
                    .IsPreferredGroundCandidateHeight(
                        cameraY,
                        hitTranslation[1],
                        out float cameraHeightAboveGroundMeters))
            {
                RecordGroundProbeRejection(GroundProbeRejection.Height);
                continue;
            }

            if (!TryAccumulateGroundPlaneSweepCandidate(
                    hitTranslation))
            {
                continue;
            }

            if (!TryAssignGroundAnchorFromHit(
                    hit,
                    "Plane"))
            {
                continue;
            }

            long elapsedMilliseconds =
                Math.Max(
                    0,
                    acquisitionTimestamp -
                    groundPlaneSearchStartedTimestamp);

            Log.Debug(
                SpatialPoseTag,
                "ARCore GROUND anchor created from detected floor Plane.");

            Log.Debug(
                SpatialPoseTag,
                "Ground acquisition = " +
                $"method={method}, " +
                $"depthEnabled={depthModeEnabled}, " +
                $"sample={sampleIndex + 1}/{sampleCount}, " +
                $"{sampleDescription}, " +
                $"sweeps={groundPlaneSearchSweepCount}, " +
                $"hitTests={groundPlaneSearchHitTestCount}, " +
                $"elapsed={elapsedMilliseconds}ms, " +
                $"spatialSupport={groundPlaneSweepCandidateSupportCount}/" +
                $"{GroundPlaneRequiredSpatialSamples}, " +
                $"hit=({hitTranslation[0]:F2},{hitTranslation[1]:F2},{hitTranslation[2]:F2}), " +
                $"cameraHeight={cameraHeightAboveGroundMeters:F2}m, " +
                $"normalY={planeNormal[1]:F2}.");

            ResetGroundPlaneSearchState();

            return true;
        }

        if (!planeObserved)
        {
            RecordGroundProbeRejection(GroundProbeRejection.NoTrackable);
        }

        return false;
    }

    private bool TryAccumulateGroundPlaneSweepCandidate(
        float[] hitTranslation)
    {
        if (!hasGroundPlaneSweepCandidate)
        {
            hasGroundPlaneSweepCandidate =
                true;

            groundPlaneSweepCandidateX =
                hitTranslation[0];

            groundPlaneSweepCandidateY =
                hitTranslation[1];

            groundPlaneSweepCandidateZ =
                hitTranslation[2];

            groundPlaneSweepCandidateSupportCount =
                1;

            return false;
        }

        float yDelta =
            MathF.Abs(
                hitTranslation[1] -
                groundPlaneSweepCandidateY);

        if (yDelta >
            GroundPlaneMaximumYDeltaMeters)
        {
            /*
             * Prefer the lower plausible surface. If the center ray lands on
             * a bench and a nearby ray reaches the floor, later floor samples
             * can still form the required spatial agreement in this sweep.
             */
            if (hitTranslation[1] <
                groundPlaneSweepCandidateY)
            {
                groundPlaneSweepCandidateX =
                    hitTranslation[0];

                groundPlaneSweepCandidateY =
                    hitTranslation[1];

                groundPlaneSweepCandidateZ =
                    hitTranslation[2];

                groundPlaneSweepCandidateSupportCount =
                    1;
            }

            return false;
        }

        float horizontalSeparation =
            LocalArNavigationPolicy.GetHorizontalDistanceMeters(
                hitTranslation[0] -
                    groundPlaneSweepCandidateX,
                hitTranslation[2] -
                    groundPlaneSweepCandidateZ);

        if (!float.IsFinite(
                horizontalSeparation) ||
            horizontalSeparation <
                GroundPlaneMinimumSampleSeparationMeters)
        {
            return false;
        }

        groundPlaneSweepCandidateSupportCount++;

        return groundPlaneSweepCandidateSupportCount >=
            GroundPlaneRequiredSpatialSamples;
    }

    private bool TryCreateDepthGroundAnchorFromHits(
        IEnumerable<Google.AR.Core.HitResult> hitResults,
        long acquisitionTimestamp,
        float cameraY,
        int sampleIndex,
        int sampleCount,
        string sampleDescription,
        out bool acceptableDepthCandidateObserved)
    {
        acceptableDepthCandidateObserved = false;
        bool depthPointObserved = false;

        foreach (Google.AR.Core.HitResult hit in hitResults)
        {
            ArCoreJniOwnershipDiagnostics.Record(
                "HitResult",
                "TryCreateDepthGroundAnchorFromHits",
                "ENUMERATED_BORROWED_WRAPPER");

            if (hit.Trackable is not Google.AR.Core.DepthPoint)
            {
                continue;
            }

            depthPointObserved = true;

            ArCoreJniOwnershipDiagnostics.Record(
                "DepthPoint",
                "HitResult.Trackable",
                "BORROWED_WRAPPER");

            using Google.AR.Core.Pose? hitPose = hit.HitPose;

            if (hitPose is null)
            {
                RecordGroundProbeRejection(GroundProbeRejection.NoTrackable);
                continue;
            }

            ArCoreJniOwnershipDiagnostics.Record(
                "Pose",
                "HitResult.HitPose.DepthPoint",
                "USING_DISPOSE");

            float[]? surfaceNormal = hitPose.GetTransformedAxis(1, 1.0f);

            if (surfaceNormal is null ||
                surfaceNormal.Length < 3 ||
                surfaceNormal[1] < GroundDepthMinimumNormalY)
            {
                RecordGroundProbeRejection(GroundProbeRejection.Normal);
                continue;
            }

            float[] hitTranslation = new float[3];
            hitPose.GetTranslation(hitTranslation, 0);

            if (!LocalArNavigationPolicy.IsPreferredGroundCandidateHeight(
                    cameraY,
                    hitTranslation[1],
                    out float cameraHeight))
            {
                RecordGroundProbeRejection(GroundProbeRejection.Height);
                continue;
            }

            if (hasGroundDepthCandidate &&
                !IsGroundDepthCandidateConsistent(
                    hitTranslation,
                    groundDepthCandidateX,
                    groundDepthCandidateY,
                    groundDepthCandidateZ))
            {
                RecordGroundProbeRejection(GroundProbeRejection.Consistency);
                continue;
            }

            if (groundDepthSweepSupportCount > 0 &&
                !IsGroundDepthCandidateConsistent(
                    hitTranslation,
                    groundDepthSweepCandidateX,
                    groundDepthSweepCandidateY,
                    groundDepthSweepCandidateZ))
            {
                RecordGroundProbeRejection(GroundProbeRejection.Consistency);
                continue;
            }

            if (groundDepthSweepSupportCount == 0)
            {
                groundDepthSweepCandidateX = hitTranslation[0];
                groundDepthSweepCandidateY = hitTranslation[1];
                groundDepthSweepCandidateZ = hitTranslation[2];
            }
            else
            {
                int nextSupport = groundDepthSweepSupportCount + 1;
                groundDepthSweepCandidateX +=
                    (hitTranslation[0] - groundDepthSweepCandidateX) / nextSupport;
                groundDepthSweepCandidateY +=
                    (hitTranslation[1] - groundDepthSweepCandidateY) / nextSupport;
                groundDepthSweepCandidateZ +=
                    (hitTranslation[2] - groundDepthSweepCandidateZ) / nextSupport;
            }

            groundDepthSweepSupportCount++;

            if (groundDepthSweepSupportCount <
                    GroundDepthRequiredSpatialSamples ||
                groundDepthConfidenceRecordedThisSweep)
            {
                return false;
            }

            hasGroundDepthCandidate = true;
            groundDepthCandidateX = groundDepthSweepCandidateX;
            groundDepthCandidateY = groundDepthSweepCandidateY;
            groundDepthCandidateZ = groundDepthSweepCandidateZ;
            groundDepthConfidenceRecordedThisSweep = true;
            acceptableDepthCandidateObserved = true;
            RecordGroundDepthConfidenceSample(valid: true);

            if (groundDepthConfidenceValidSweepCount <
                GroundDepthValidSweepsRequired)
            {
                return false;
            }

            if (!TryAssignGroundAnchorFromHit(hit, "DepthPoint"))
            {
                ResetGroundDepthCandidate();
                return false;
            }

            long elapsedMilliseconds = Math.Max(
                0,
                acquisitionTimestamp - groundPlaneSearchStartedTimestamp);

            Log.Debug(
                SpatialPoseTag,
                "Ground acquisition = method=DEPTH_MULTI_SAMPLE_ROLLING, " +
                $"sample={sampleIndex + 1}/{sampleCount}, {sampleDescription}, " +
                $"sameFrameSupport={groundDepthSweepSupportCount}/" +
                $"{GroundDepthRequiredSpatialSamples}, " +
                $"depthConfidence={groundDepthConfidenceValidSweepCount}/" +
                $"{GroundDepthConfidenceWindowSweeps}, " +
                $"sweeps={groundPlaneSearchSweepCount}, " +
                $"hitTests={groundPlaneSearchHitTestCount}, " +
                $"elapsed={elapsedMilliseconds}ms, " +
                $"normalY={surfaceNormal[1]:F2}, " +
                $"cameraToGroundVertical={cameraHeight:F2}m.");

            ResetGroundPlaneSearchState();
            return true;
        }

        if (!depthPointObserved)
        {
            RecordGroundProbeRejection(GroundProbeRejection.NoTrackable);
        }

        return false;
    }

    private static bool IsGroundDepthCandidateConsistent(
        float[] candidate,
        float referenceX,
        float referenceY,
        float referenceZ)
    {
        float deltaY = MathF.Abs(candidate[1] - referenceY);
        float deltaX = candidate[0] - referenceX;
        float deltaZ = candidate[2] - referenceZ;
        float horizontalDelta = MathF.Sqrt(
            deltaX * deltaX + deltaZ * deltaZ);

        return deltaY <= GroundDepthMaximumYDeltaMeters &&
            horizontalDelta <= GroundDepthMaximumHorizontalDeltaMeters;
    }

    private void RecordGroundDepthConfidenceSample(
        bool valid)
    {
        if (groundDepthConfidenceWindowCount ==
            GroundDepthConfidenceWindowSweeps)
        {
            if (groundDepthConfidenceWindow[
                    groundDepthConfidenceWindowIndex])
            {
                groundDepthConfidenceValidSweepCount--;
            }
        }
        else
        {
            groundDepthConfidenceWindowCount++;
        }

        groundDepthConfidenceWindow[
            groundDepthConfidenceWindowIndex] =
                valid;

        if (valid)
        {
            groundDepthConfidenceValidSweepCount++;
        }

        groundDepthConfidenceWindowIndex =
            (groundDepthConfidenceWindowIndex + 1) %
            GroundDepthConfidenceWindowSweeps;

        if (groundDepthConfidenceValidSweepCount ==
                0 &&
            !valid)
        {
            hasGroundDepthCandidate =
                false;

            groundDepthCandidateX =
                0.0f;

            groundDepthCandidateY =
                0.0f;

            groundDepthCandidateZ =
                0.0f;
        }
    }

    private bool TryAssignGroundAnchorFromHit(
        Google.AR.Core.HitResult hit,
        string source)
    {
        Google.AR.Core.Anchor? newAnchor;

        try
        {
            newAnchor =
                hit.CreateAnchor();
        }
        catch (Exception exception)
        {
            Log.Debug(
                SpatialPoseTag,
                $"Ground {source} hit could not create an anchor: " +
                $"{exception.GetType().Name}: {exception.Message}");

            return false;
        }

        if (newAnchor is null)
        {
            return false;
        }

        Google.AR.Core.Anchor? previousAnchor =
            Interlocked.Exchange(
                ref spatialGroundAnchor,
                newAnchor);

        ARGroundStateBridge.PublishVerified(
            ARRenderGenerationBridge.Current,
            $"ARCore {source} ground anchor acquired");

        RegisterGroundProbeSuccess(
            Environment.TickCount64);

        if (previousAnchor is not null &&
            !ReferenceEquals(
                previousAnchor,
                newAnchor))
        {
            RegisterProactiveGroundAnchorHandoff(
                previousAnchor,
                source);

            DisposeGroundAnchor(
                previousAnchor);
        }

        return true;
    }

    private void ResetGroundDepthCandidate()
    {
        hasGroundDepthCandidate =
            false;

        groundDepthCandidateX =
            0.0f;

        groundDepthCandidateY =
            0.0f;

        groundDepthCandidateZ =
            0.0f;

        Array.Clear(
            groundDepthConfidenceWindow,
            0,
            groundDepthConfidenceWindow.Length);

        groundDepthConfidenceWindowCount =
            0;

        groundDepthConfidenceWindowIndex =
            0;

        groundDepthConfidenceValidSweepCount =
            0;

        groundDepthConfidenceRecordedThisSweep = false;
        groundDepthSweepSupportCount = 0;
        groundDepthSweepCandidateX = 0.0f;
        groundDepthSweepCandidateY = 0.0f;
        groundDepthSweepCandidateZ = 0.0f;
    }

    private void ResetGroundPlaneSweepCandidate()
    {
        hasGroundPlaneSweepCandidate =
            false;

        groundPlaneSweepCandidateX =
            0.0f;

        groundPlaneSweepCandidateY =
            0.0f;

        groundPlaneSweepCandidateZ =
            0.0f;

        groundPlaneSweepCandidateSupportCount =
            0;
    }

    private void ResetGroundPlaneSearchState()
    {
        nextGroundPlaneSearchTimestamp =
            long.MinValue;

        groundPlaneSearchStartedTimestamp =
            long.MinValue;

        lastGroundPlaneSearchProgressLogTimestamp =
            long.MinValue;

        groundPlaneSearchSweepCount =
            0;

        groundPlaneSearchHitTestCount =
            0;

        groundDepthUnavailableSweepCount =
            0;

        ResetGroundPlaneSweepCandidate();

        ResetGroundDepthCandidate();
    }

    private bool TryGetSpatialGroundAnchorPose(
        out float anchorX,
        out float anchorY,
        out float anchorZ,
        out System.Numerics.Quaternion? anchorRotation)
    {
        anchorX = 0;
        anchorY = 0;
        anchorZ = 0;
        anchorRotation = null;

        Google.AR.Core.Anchor? anchor =
            spatialGroundAnchor;

        if (anchor is null)
        {
            return false;
        }

        if (!anchor.TrackingState
                .ToString()
                .Equals(
                    "Tracking",
                    StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        using Google.AR.Core.Pose? anchorPose =
            anchor.Pose;

        if (anchorPose is null)
        {
            return false;
        }

        float[] anchorTranslation =
            new float[3];

        anchorPose.GetTranslation(
            anchorTranslation,
            0);
        float[] rotation = new float[4];
        anchorPose.GetRotationQuaternion(rotation, 0);
        anchorRotation = new System.Numerics.Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]);

        anchorX =
            anchorTranslation[0];

        // Publish the actual ARCore ground-anchor Y. Visual/debug offsets
        // belong to the Evergine renderer, not to spatial truth.
        anchorY =
            anchorTranslation[1];

        anchorZ =
            anchorTranslation[2];

        return true;
    }

    private bool TryGetProvisionalGroundReference(
        float[] cameraTranslation,
        ARRenderGenerationToken renderGeneration,
        out float anchorX,
        out float anchorY,
        out float anchorZ)
    {
        anchorX = 0.0f;
        anchorY = 0.0f;
        anchorZ = 0.0f;

        if (cameraTranslation is null ||
            cameraTranslation.Length <
                3 ||
            groundPlaneSearchStartedTimestamp ==
                long.MinValue)
        {
            return false;
        }

        long elapsedMilliseconds =
            Math.Max(
                0,
                Environment.TickCount64 -
                    groundPlaneSearchStartedTimestamp);

        if (!hasProvisionalGroundReference)
        {
            if (elapsedMilliseconds <
                ProvisionalGroundDelayMilliseconds)
            {
                return false;
            }

            provisionalGroundX =
                cameraTranslation[0];

            provisionalGroundY =
                cameraTranslation[1] -
                    ProvisionalCameraHeightMeters;

            provisionalGroundZ =
                cameraTranslation[2];

            hasProvisionalGroundReference =
                true;

            Volatile.Write(
                ref isGroundAnchorProvisional,
                1);

            Log.Warn(
                SpatialPoseTag,
                "PROVISIONAL ground reference published for emergency-start " +
                "guidance: " +
                $"delay={elapsedMilliseconds}ms, " +
                $"estimatedCameraHeight={ProvisionalCameraHeightMeters:F2}m, " +
                $"reference=({provisionalGroundX:F2}," +
                $"{provisionalGroundY:F2},{provisionalGroundZ:F2}). " +
                "Plane/Depth verification remains active; do not treat this " +
                "estimate as a verified physical floor.");
        }

        if (LocalArNavigationPolicy.TryRenewProvisionalReference(
                cameraTranslation[0], cameraTranslation[1], cameraTranslation[2],
                provisionalGroundX, provisionalGroundY, provisionalGroundZ, out var renewed))
        {
            float distance = LocalArNavigationPolicy.GetHorizontalDistanceMeters(
                cameraTranslation[0] - provisionalGroundX, cameraTranslation[2] - provisionalGroundZ);
            ARGroundStateBridge.InvalidateAndSearch(renderGeneration, true,
                "estimated ground reference exceeded the local window");
            provisionalGroundX = renewed.X;
            provisionalGroundZ = renewed.Z;
            // Keep floor Y, probe budgets and search timers. This is a local
            // reference handoff, not a new floor search or an AR world change.
            long replacement;
            lock (groundAnchorRecoveryLock) replacement = ++groundAnchorReplacementGeneration;
            ARCameraSpatialController.SetRouteRecoveryRebasePending(true,
                "estimated ground reference renewed; current route requires rebase");
            Log.Info(AnchorRecoveryLogTag,
                $"PROVISIONAL LOCAL FRAME RENEWED: distance={distance:F2}m; " +
                $"floorY={provisionalGroundY:F2}m; replacementGeneration={replacement}; " +
                "ground search budget retained.");
        }

        // Tracking loss suspends trust without discarding this fixed estimate.
        // Restore its provisional state on every tracked return, including
        // recovery before a real Plane/Depth anchor has been acquired.
        ARGroundStateBridge.PublishProvisional(
            renderGeneration,
            "camera-relative provisional ground");

        anchorX =
            provisionalGroundX;

        anchorY =
            provisionalGroundY;

        anchorZ =
            provisionalGroundZ;

        return true;
    }

    private void ClearProvisionalGroundReference(
        string reason)
    {
        if (!hasProvisionalGroundReference &&
            Volatile.Read(
                ref isGroundAnchorProvisional) ==
                    0)
        {
            return;
        }

        hasProvisionalGroundReference =
            false;

        provisionalGroundX =
            0.0f;

        provisionalGroundY =
            0.0f;

        provisionalGroundZ =
            0.0f;

        Volatile.Write(
            ref isGroundAnchorProvisional,
            0);

        Log.Debug(
            SpatialPoseTag,
            "Provisional ground reference cleared: " +
            reason +
            ". Verified-anchor placement/rebase is now authoritative.");
    }

    private void RegisterProvisionalGroundVerification()
    {
        long replacementGeneration;

        lock (groundAnchorRecoveryLock)
        {
            groundAnchorReplacementGeneration++;

            replacementGeneration =
                groundAnchorReplacementGeneration;

            groundAnchorReacquisitionArmed =
                false;

            replacementAnchorSearchStartedTimestamp =
                long.MinValue;

            replacementAnchorSearchNoticeLogged =
                false;
        }

        ARCameraSpatialController.SetRouteRecoveryRebasePending(
            true,
            "verified floor replaced provisional ground reference");

        Log.Debug(
            SpatialPoseTag,
            "PROVISIONAL GROUND VERIFIED: ARCore Plane/Depth is now " +
            "authoritative. Requesting one current-window route rebase: " +
            $"replacementGeneration={replacementGeneration}.");
    }

    private void ReleaseSpatialGroundAnchor()
    {
        groundDepthRequested =
            true;

        ARGroundStateBridge.InvalidateAndSearch(
            ARRenderGenerationBridge.Current,
            recovering: true,
            "ground reference released; replacement required");

        ClearProvisionalGroundReference(
            "ground-anchor state was released");

        Google.AR.Core.Anchor? anchor =
            Interlocked.Exchange(
                ref spatialGroundAnchor,
                null);

        ResetGroundPlaneSearchState();

        if (anchor is null)
        {
            return;
        }

        DisposeGroundAnchor(
            anchor);
    }

    private static void DisposeGroundAnchor(
        Google.AR.Core.Anchor anchor)
    {
        try
        {
            anchor.Detach();
        }
        catch
        {
            // Best-effort diagnostic anchor cleanup.
        }

        anchor.Dispose();
    }

    private void LogTrackingTransitionIfNeeded(
        string trackingState,
        string trackingFailureReason,
        long timestamp,
        ARTrackingStateBridge.TrackingSnapshot snapshot)
    {
        bool stateChanged =
            !string.Equals(
                lastLoggedTrackingState,
                trackingState,
                StringComparison.Ordinal);

        bool failureReasonChanged =
            !string.Equals(
                lastLoggedTrackingFailureReason,
                trackingFailureReason,
                StringComparison.Ordinal);

        if (!stateChanged &&
            !failureReasonChanged)
        {
            return;
        }

        string previousState =
            lastLoggedTrackingState ??
            "<none>";

        string previousFailureReason =
            lastLoggedTrackingFailureReason ??
            "<none>";

        Log.Debug(
            SpatialPoseTag,
            "ARCORE_TRACKING_TRANSITION " +
            $"{previousState} -> {trackingState}; " +
            $"failure {previousFailureReason} -> {trackingFailureReason}; " +
            $"frameTimestamp={timestamp}; " +
            $"sessionGeneration={snapshot.SessionGeneration}; " +
            $"depthEnabled={snapshot.DepthEnabled}; " +
            $"activePauses={snapshot.ActivePauseTransitionCount}; " +
            $"lifecyclePauses={snapshot.LifecyclePauseTransitionCount}; " +
            $"recoveries={snapshot.RecoveryTransitionCount}; " +
            $"lossStart={snapshot.LossStartedAtUtc?.ToString("O") ?? "<none>"}; " +
            $"lastLossDurationMs={snapshot.LastLossDurationMilliseconds}; " +
            $"recoveryTransition='{snapshot.RecoveryTransition}'");

        if (trackingState.Equals(
                "Tracking",
                StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(
                SpatialPoseTag,
                "ARCore tracking acquired/reacquired. " +
                "Evergine camera pose updates will resume.");
        }
        else
        {
            Log.Warn(
                SpatialPoseTag,
                "ARCore tracking unavailable. " +
                "Evergine will hold the last valid camera pose until tracking returns.");
        }

        lastLoggedTrackingState =
            trackingState;

        lastLoggedTrackingFailureReason =
            trackingFailureReason;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void LogSpatialPoseTelemetryIfNeeded(
        string trackingState,
        string trackingFailureReason)
    {
        long now =
            Environment.TickCount64;

        if (lastSpatialPoseTelemetryLogTimestamp !=
                long.MinValue &&
            now - lastSpatialPoseTelemetryLogTimestamp <
                powerThermalDecision
                    .DiagnosticLogIntervalMilliseconds)
        {
            return;
        }

        lastSpatialPoseTelemetryLogTimestamp =
            now;

        ARCameraPoseBridge.PoseSnapshot pose =
            ARCameraPoseBridge.Current;

        ARCameraPoseBridge.EngineTelemetry telemetry =
            ARCameraPoseBridge.CurrentEngineTelemetry;

        Log.Debug(
            SpatialPoseTag,
            "========== AR Pose / Evergine Diagnostic ==========");

        ARCameraPoseBridge.SpatialSnapshot spatialFrame =
            ARCameraPoseBridge.CurrentFrame;

        Log.Debug(
            SpatialPoseTag,
            $"Spatial Snapshot Version = {spatialFrame.Version}, " +
            $"FrameTimestamp={spatialFrame.FrameTimestamp}");

        Log.Debug(
            SpatialPoseTag,
            $"ARCore Tracking = {pose.IsTracking}");

        Log.Debug(
            SpatialPoseTag,
            $"ARCore Tracking State = {trackingState}");

        Log.Debug(
            SpatialPoseTag,
            $"ARCore Tracking Failure Reason = {trackingFailureReason}");

        if (pose.IsTracking)
        {
            Log.Debug(
                SpatialPoseTag,
                "ARCore Camera Position (m) = " +
                $"X={pose.PositionX:F4}, " +
                $"Y={pose.PositionY:F4}, " +
                $"Z={pose.PositionZ:F4}");

            Log.Debug(
                SpatialPoseTag,
                "ARCore Quaternion = " +
                $"X={pose.RotationX:F5}, " +
                $"Y={pose.RotationY:F5}, " +
                $"Z={pose.RotationZ:F5}, " +
                $"W={pose.RotationW:F5}");
        }

        ARCameraPoseBridge.ProjectionSnapshot projection =
            ARCameraPoseBridge.CurrentProjection;

        if (projection.IsAvailable)
        {
            Log.Debug(
                SpatialPoseTag,
                "ARCore Projection = " +
                $"M11={projection.M11:F5}, " +
                $"M22={projection.M22:F5}, " +
                $"M13={projection.M13:F5}, " +
                $"M23={projection.M23:F5}, " +
                $"M33={projection.M33:F5}, " +
                $"M34={projection.M34:F5}, " +
                $"M43={projection.M43:F5}");

            ARCameraPoseBridge.ProjectionTelemetry projectionTelemetry =
                ARCameraPoseBridge.CurrentProjectionTelemetry;

            if (projectionTelemetry.IsAvailable)
            {
                Log.Debug(
                    SpatialPoseTag,
                    "Evergine Projection Applied = " +
                    $"True, ClipDepthZeroToOne=" +
                    $"{projectionTelemetry.IsClipDepthZeroToOne}, " +
                    $"FlipYProjection=" +
                    $"{projectionTelemetry.FlipYProjection}");
            }
        }

        ARCameraPoseBridge.AnchorSnapshot anchor =
            ARCameraPoseBridge.CurrentAnchor;

        if (anchor.IsAvailable)
        {
            Log.Debug(
                SpatialPoseTag,
                "Current ARCore Ground Anchor Pose (m) = " +
                $"X={anchor.PositionX:F4}, " +
                $"Y={anchor.PositionY:F4}, " +
                $"Z={anchor.PositionZ:F4}");
        }

        if (telemetry.IsAvailable)
        {
            Log.Debug(
                SpatialPoseTag,
                $"Evergine Applied Snapshot Version = " +
                $"{telemetry.AppliedSpatialVersion}, " +
                $"FrameTimestamp={telemetry.AppliedFrameTimestamp}");

            Log.Debug(
                SpatialPoseTag,
                "Evergine Camera Position (m) = " +
                $"X={telemetry.CameraX:F4}, " +
                $"Y={telemetry.CameraY:F4}, " +
                $"Z={telemetry.CameraZ:F4}");

            Log.Debug(
                SpatialPoseTag,
                "Evergine Camera Quaternion = " +
                $"X={telemetry.RotationX:F5}, " +
                $"Y={telemetry.RotationY:F5}, " +
                $"Z={telemetry.RotationZ:F5}, " +
                $"W={telemetry.RotationW:F5}");

            Log.Debug(
                SpatialPoseTag,
                "Evergine Capsule Position (m) = " +
                $"X={telemetry.TargetX:F4}, " +
                $"Y={telemetry.TargetY:F4}, " +
                $"Z={telemetry.TargetZ:F4}");

            Log.Debug(
                SpatialPoseTag,
                $"Camera-to-Capsule Distance = " +
                $"{telemetry.CameraToTargetDistance:F4} m");
        }
        else
        {
            Log.Debug(
                SpatialPoseTag,
                "Evergine telemetry not available yet.");
        }

        Log.Debug(
            SpatialPoseTag,
            "====================================================");
    }

    /// <summary>
    /// Copies ARCore's smoothed 16-bit depth map together with every value
    /// needed to reconstruct depth pixels in the ARCore world frame.
    ///
    /// Depth can return an older image even when read from the current frame.
    /// Only a matching timestamp has the optical state used below. The native
    /// image is closed immediately after copying. Google documents it as one
    /// little-endian 16-bit plane whose values are millimeters along the
    /// camera principal axis.
    /// </summary>
    private void TryPublishDepthOcclusionFrame(
        Frame frame,
        ArCoreCamera camera,
        float zoomRatio,
        ARFrameMetadata frameMetadata)
    {
        if (!depthModeEnabled)
        {
            if (ARDepthOcclusionBridge.HasCurrentDepth)
                ARDepthOcclusionBridge.Clear();
            return;
        }

        long timestamp =
            frameMetadata.FrameTimestamp;

        long now = Environment.TickCount64;

        ARFloodDepthBridge.FloodDepthSnapshot flood =
            ARFloodDepthBridge.Current;

        ARRouteBridge.RouteSnapshot route =
            ARRouteBridge.Current;

        bool nearbyRouteAvailable =
            ARRouteRenderer.DepthOcclusionRequested &&
            powerThermalDecision.RouteDepthAllowed &&
            route.IsAvailable;

        if (!flood.IsAvailable &&
            !nearbyRouteAvailable)
        {
            if (ARDepthOcclusionBridge.HasCurrentDepth)
            {
                ARDepthOcclusionBridge.Clear();
            }

            lastDepthOcclusionPublishTimestamp =
                long.MinValue;

            return;
        }

        if (!CanAttemptDepthAcquisition(now))
        {
            return;
        }

        if (!camera.TrackingState.ToString().Equals(
                "Tracking",
                StringComparison.OrdinalIgnoreCase))
        {
            RegisterDepthAcquisitionFailure(
                now,
                DepthFailureKind.TimestampUnavailable,
                "camera tracking is unavailable");
            return;
        }

        long publishIntervalNanoseconds =
            flood.IsAvailable
                ? DepthOcclusionPublishIntervalNanoseconds
                : RouteDepthOcclusionPublishIntervalNanoseconds;

        publishIntervalNanoseconds =
            ARPowerThermalPolicy.AdjustDepthIntervalNanoseconds(
                publishIntervalNanoseconds,
                powerThermalDecision);

        if (lastDepthOcclusionPublishTimestamp != long.MinValue &&
            timestamp > lastDepthOcclusionPublishTimestamp &&
            timestamp - lastDepthOcclusionPublishTimestamp <
                publishIntervalNanoseconds)
        {
            return;
        }

        ushort[]? depthMillimeters = null;
        byte[]? rawDepthBytes = null;
        bool depthBufferOwnershipTransferred = false;
        global::Android.Media.Image? depthImage = null;

        try
        {
            depthImage = frame.AcquireDepthImage16Bits();
            if (depthImage is null)
            {
                RegisterDepthAcquisitionFailure(now, DepthFailureKind.TimestampUnavailable, "no Depth image returned");
                return;
            }

            ArCoreJniOwnershipDiagnostics.Record(
                "DepthImage",
                "Frame.AcquireDepthImage16Bits",
                "CLOSE_THEN_DISPOSE");

            long imageTimestamp = depthImage.Timestamp;
            if (imageTimestamp <= 0 || imageTimestamp != timestamp ||
                !ARCameraPoseBridge.TryGetFrameForMetadata(frameMetadata, 0, out var spatial, out _))
            {
                RegisterDepthAcquisitionFailure(now, DepthFailureKind.TimestampUnavailable,
                    $"Depth and camera pose could not be paired (image={imageTimestamp}; camera={timestamp})");
                return;
            }

            int width =
                depthImage.Width;

            int height =
                depthImage.Height;

            if (width <= 0 ||
                height <= 0)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    $"invalid depth dimensions {width}x{height}");
                return;
            }

            global::Android.Media.Image.Plane[]? planes =
                depthImage.GetPlanes();

            ArCoreJniOwnershipDiagnostics.Record(
                "ImagePlaneArray",
                "DepthImage.GetPlanes",
                "BORROWED_WRAPPERS");

            if (planes is null ||
                planes.Length < 1)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    "depth image contains no planes");
                return;
            }

            global::Android.Media.Image.Plane plane =
                planes[0];

            Java.Nio.ByteBuffer? buffer =
                plane.Buffer;

            if (buffer is null)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    "depth plane buffer is null");
                return;
            }

            int rowStride =
                plane.RowStride;

            int pixelStride =
                plane.PixelStride;

            if (rowStride <= 0 ||
                pixelStride <= 0)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    $"invalid depth strides row={rowStride}, pixel={pixelStride}");
                return;
            }

            int requiredBytes = ARDepthImageDecoder.GetRequiredByteCount(
                width, height, rowStride, pixelStride);
            if (buffer.Limit() < requiredBytes)
                throw new InvalidOperationException("Depth plane buffer is truncated.");

            rawDepthBytes = System.Buffers.ArrayPool<byte>.Shared.Rent(requiredBytes);
            // Preserve the producer's position/limit. One bulk Java call replaces
            // two Java calls per pixel, including on a direct ByteBuffer.
            using (Java.Nio.ByteBuffer copy = buffer.Duplicate()!)
            {
                copy.Position(0);
                copy.Get(rawDepthBytes, 0, requiredBytes);
            }
            CloseAcquiredImage(ref depthImage);

            int pixelCount = checked(width * height);
            depthMillimeters = System.Buffers.ArrayPool<ushort>.Shared.Rent(pixelCount);
            int validDepthPixelCount = ARDepthImageDecoder.Decode(
                rawDepthBytes.AsSpan(0, requiredBytes), width, height, rowStride,
                pixelStride, depthMillimeters.AsSpan(0, pixelCount));

            int minimumValidDepthPixels = Math.Max(64, pixelCount / 100);

            if (validDepthPixelCount < minimumValidDepthPixels)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    $"valid depth coverage {validDepthPixelCount}/{pixelCount} below " +
                    $"minimum {minimumValidDepthPixels}");
                return;
            }

            using CameraIntrinsics? intrinsics =
                camera.TextureIntrinsics;

            if (intrinsics is null)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    "camera texture intrinsics unavailable");
                return;
            }

            float[]? focalLength =
                intrinsics.GetFocalLength();

            float[]? principalPoint =
                intrinsics.GetPrincipalPoint();

            int[]? dimensions =
                intrinsics.GetImageDimensions();

            if (focalLength is null ||
                focalLength.Length < 2 ||
                principalPoint is null ||
                principalPoint.Length < 2 ||
                dimensions is null ||
                dimensions.Length < 2)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    "camera texture intrinsics are incomplete");
                return;
            }

            using Google.AR.Core.Pose? physicalPose =
                camera.Pose;

            if (physicalPose is null)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.InvalidFrame,
                    "physical camera pose unavailable");
                return;
            }

            float[] translation =
                new float[3];

            float[] rotation =
                new float[4];

            physicalPose.GetTranslation(
                translation,
                0);

            physicalPose.GetRotationQuaternion(
                rotation,
                0);

            float[] viewToTextureUv =
                TransformCameraUv(
                    frame,
                    zoomRatio);

            bool published = ARDepthOcclusionBridge.Publish(
                imageTimestamp,
                spatial,
                width,
                height,
                depthMillimeters,
                viewToTextureUv,
                translation[0],
                translation[1],
                translation[2],
                rotation[0],
                rotation[1],
                rotation[2],
                rotation[3],
                focalLength[0],
                focalLength[1],
                principalPoint[0],
                principalPoint[1],
                dimensions[0],
                dimensions[1]);

            if (!published)
            {
                RegisterDepthAcquisitionFailure(
                    now,
                    DepthFailureKind.PublishRejected,
                    "depth bridge rejected frame metadata or dimensions");
                return;
            }

            depthBufferOwnershipTransferred = true;
            RegisterDepthAcquisitionSuccess(now);

            lastDepthOcclusionPublishTimestamp =
                timestamp;

            if (!depthOcclusionAvailabilityLogged)
            {
                depthOcclusionAvailabilityLogged =
                    true;

                double refreshCapHz =
                    1_000_000_000.0 /
                    publishIntervalNanoseconds;

                Log.Info(
                    "RescuAR-FloodDepth",
                    "ARCore depth occlusion ACTIVE: " +
                    $"consumer={(flood.IsAvailable ? "flood" : "route")}, " +
                    $"refreshCap={refreshCapHz:0.#}Hz, " +
                    $"powerMode={powerThermalDecision.Mode}, " +
                    $"depthImage={width}x{height}, " +
                    $"textureIntrinsics={dimensions[0]}x{dimensions[1]}, " +
                    $"pixelStride={pixelStride}, rowStride={rowStride}.");
            }
        }
        catch (Exception exception)
        {
            bool timestampUnavailable =
                exception.GetType().Name.Contains(
                    "NotYetAvailable",
                    StringComparison.OrdinalIgnoreCase);

            RegisterDepthAcquisitionFailure(
                now,
                timestampUnavailable
                    ? DepthFailureKind.TimestampUnavailable
                    : DepthFailureKind.InvalidFrame,
                $"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            CloseAcquiredImage(ref depthImage);
            if (rawDepthBytes is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(rawDepthBytes);
            if (depthMillimeters is not null &&
                !depthBufferOwnershipTransferred)
            {
                System.Buffers.ArrayPool<ushort>.Shared.Return(
                    depthMillimeters,
                    clearArray: false);
            }
        }
    }

    /// <summary>
    /// Uses ARCore to transform viewport corners from normalized view
    /// coordinates into normalized camera-texture coordinates.
    /// </summary>
    private float[] TransformCameraUv(
        Frame frame,
        float zoomRatio)
    {
        float safeZoomRatio =
            Math.Clamp(
                zoomRatio,
                MinimumCameraZoomRatio,
                MaximumCameraZoomRatio);

        float[] inputViewUv;

        if (Math.Abs(
                safeZoomRatio - 1.0f) < 0.001f)
        {
            inputViewUv =
                ViewNormalizedCameraUv;
        }
        else
        {
            float halfSpan =
                0.5f /
                safeZoomRatio;

            float minimum =
                0.5f -
                halfSpan;

            float maximum =
                0.5f +
                halfSpan;

            inputViewUv =
            [
                // Top-left
                minimum, minimum,

                // Top-right
                maximum, minimum,

                // Bottom-left
                minimum, maximum,

                // Bottom-right
                maximum, maximum
            ];
        }

        float[] transformedUv =
            new float[8];

        frame.TransformCoordinates2d(
            Coordinates2d.ViewNormalized,
            inputViewUv,
            Coordinates2d.TextureNormalized,
            transformedUv);

        if (!hasLoggedTransformedUv)
        {
            hasLoggedTransformedUv =
                true;

            Log.Debug(
                Tag,
                $"========== ARCore Camera UV ({safeZoomRatio:0.#}x) ==========");

            Log.Debug(
                Tag,
                $"TL = ({transformedUv[0]:F6}, {transformedUv[1]:F6})");

            Log.Debug(
                Tag,
                $"TR = ({transformedUv[2]:F6}, {transformedUv[3]:F6})");

            Log.Debug(
                Tag,
                $"BL = ({transformedUv[4]:F6}, {transformedUv[5]:F6})");

            Log.Debug(
                Tag,
                $"BR = ({transformedUv[6]:F6}, {transformedUv[7]:F6})");

            Log.Debug(
                Tag,
                "======================================");
        }

        return transformedUv;
    }

    private void GetAppliedDisplaySize(
        out uint width,
        out uint height)
    {
        int currentWidth;
        int currentHeight;

        lock (displayGeometryLock)
        {
            currentWidth =
                appliedDisplayWidth;

            currentHeight =
                appliedDisplayHeight;
        }

        if (currentWidth <= 0 ||
            currentHeight <= 0)
        {
            throw new InvalidOperationException(
                "ARCore display geometry has not been applied yet. " +
                "A valid Evergine viewport size is required before " +
                "converting the camera frame.");
        }

        width =
            checked((uint)currentWidth);

        height =
            checked((uint)currentHeight);
    }

    private void ApplyDisplayGeometryIfNeeded(
        Session currentSession)
    {
        int rotation;
        int width;
        int height;
        long geometryGeneration;
        bool shouldApply;

        lock (displayGeometryLock)
        {
            shouldApply =
                displayGeometryAvailable &&
                (displayGeometryDirty ||
                 appliedDisplayRotation != requestedDisplayRotation ||
                 appliedDisplayWidth != requestedDisplayWidth ||
                 appliedDisplayHeight != requestedDisplayHeight);

            if (!shouldApply)
            {
                return;
            }

            rotation =
                requestedDisplayRotation;

            width =
                requestedDisplayWidth;

            height =
                requestedDisplayHeight;

            geometryGeneration =
                requestedDisplayGeometryGeneration;
        }

        currentSession.SetDisplayGeometry(
            rotation,
            width,
            height);

        lock (displayGeometryLock)
        {
            appliedDisplayRotation =
                rotation;

            appliedDisplayWidth =
                width;

            appliedDisplayHeight =
                height;

            appliedDisplayGeometryGeneration =
                geometryGeneration;

            displayGeometryDirty =
                requestedDisplayRotation != rotation ||
                requestedDisplayWidth != width ||
                requestedDisplayHeight != height;
        }

        hasLoggedTransformedUv =
            false;

        ActivateRenderGenerationIfReady();

        Log.Debug(
            Tag,
            "ARCore display geometry applied: " +
            $"rotation={rotation}, " +
            $"width={width}, " +
            $"height={height}");
    }

    private ARRenderGenerationToken CaptureRenderGeneration(
        long sessionGeneration)
    {
        long geometryGeneration;

        lock (displayGeometryLock)
        {
            geometryGeneration =
                appliedDisplayGeometryGeneration;
        }

        return new ARRenderGenerationToken(
            sessionGeneration,
            Interlocked.Read(ref graphicsGeneration),
            geometryGeneration);
    }

    private void ActivateRenderGenerationIfReady()
    {
        lock (lifecycleStateLock)
        {
            var run = CurrentCameraFrameRun();
            var token = CaptureRenderGeneration(run.Session);
            if (!token.IsValid || graphicsContext is null || !runIntent.ShouldRun ||
                session is null || sessionPaused ||
                scheduledFrameRecovery == (run, Interlocked.Read(ref cameraFramePublicationCycle)))
                return;

            ARRenderGenerationBridge.Activate(token);
            ARCameraTextureBridge.ResumeProcessing(token.GraphicsGeneration);
        }
    }

    private static IArCameraFrameImporter CreateImporter(
        VKGraphicsContext graphicsContext)
    {
        Log.Debug(
            Tag,
            "Creating ARCore Vulkan importer...");

        return new EvergineArCameraFrameImporter(
            graphicsContext);
    }

    private static void InspectHardwareBuffer(
        HardwareBuffer hardwareBuffer)
    {
        Log.Debug(
            Tag,
            "========== HardwareBuffer Inspection ==========");

        Log.Debug(
            Tag,
            $"HardwareBuffer: {hardwareBuffer}");

        Log.Debug(
            Tag,
            $"Width: {hardwareBuffer.Width}");

        Log.Debug(
            Tag,
            $"Height: {hardwareBuffer.Height}");

        Log.Debug(
            Tag,
            $"Format: {hardwareBuffer.Format}");

        Log.Debug(
            Tag,
            $"Usage: {hardwareBuffer.Usage}");

        Log.Debug(
            Tag,
            $"IsClosed: {hardwareBuffer.IsClosed}");

        Log.Debug(
            Tag,
            "===============================================");
    }

    private void CloseSessionAfterFailure()
    {
        ReleaseSpatialGroundAnchor();

        InvalidatePublishedSessionState();

        try
        {
            Session? failedSession =
                session;

            try
            {
                failedSession?.Close();
            }
            finally
            {
                failedSession?.Dispose();
            }
        }
        catch (Exception exception)
        {
            Log.Error(
                Tag,
                $"Error closing ARCore Session: {exception}");
        }

        session =
            null;

        sessionPaused =
            false;

        lastProcessedTimestamp =
            long.MinValue;
    }

    private void RecordProcessedFrame()
    {
        processedFrameCount++;

        long now =
            Environment.TickCount64;

        long elapsedMilliseconds =
            now - fpsWindowStartTimestamp;

        if (elapsedMilliseconds <
            powerThermalDecision.DiagnosticLogIntervalMilliseconds)
        {
            return;
        }

        double fps =
            processedFrameCount *
            1000.0 /
            elapsedMilliseconds;
        long converted = Interlocked.Exchange(ref completedCameraConversions, 0);
        long deferred = Interlocked.Exchange(ref deferredCameraConversions, 0);
        long maximumConversionMs = Interlocked.Exchange(ref maximumCameraConversionMilliseconds, 0);

        string temperatureText =
            float.IsFinite(
                powerThermalDecision.BatteryTemperatureCelsius)
                ? $"{powerThermalDecision.BatteryTemperatureCelsius:F1}C"
                : "unavailable";

        Log.Debug(
            Tag,
            "Camera pipeline telemetry: " +
            $"fps={fps:F1}, " +
            $"convertedFps={converted * 1000.0 / elapsedMilliseconds:F1}, " +
            $"deferredConversions={deferred}, maxConversionMs={maximumConversionMs}, " +
            $"targetMaxFps={powerThermalDecision.TargetMaximumFramesPerSecond}, " +
            $"powerMode={powerThermalDecision.Mode}, " +
            $"batteryTemperature={temperatureText}, " +
            $"powerSaver={powerThermalDecision.PowerSaveMode}.");

        processedFrameCount =
            0;

        fpsWindowStartTimestamp =
            now;
    }

    private bool TryConfigureAutomaticDepth(
        Session currentSession,
        Google.AR.Core.Config config)
    {
        try
        {
            Google.AR.Core.Config.DepthMode automaticDepthMode =
                Google.AR.Core.Config.DepthMode.Automatic!;

            bool isSupported =
                currentSession.IsDepthModeSupported(
                    automaticDepthMode);

            config.SetDepthMode(
                isSupported &&
                !forceDepthDisabledForExperiment
                    ? automaticDepthMode
                    : Google.AR.Core.Config.DepthMode.Disabled);

            Log.Debug(
                Tag,
                "ARCore Depth API configuration: " +
                $"supported={isSupported}, " +
                $"experimentMode={depthExperimentMode}, " +
                $"requested={(isSupported && !forceDepthDisabledForExperiment ? "AUTOMATIC" : "DISABLED")}. " +
                "Ground acquisition uses spatially supported Plane hits first and rolling-confidence DepthPoint fallback when enabled.");

            return isSupported;
        }
        catch (Exception exception)
        {
            /*
             * Depth is an optimization, not a hard dependency. Keep the
             * validated Plane path available on devices/configurations where
             * ARCore refuses depth or a vendor implementation behaves
             * unexpectedly.
             */
            try
            {
                config.SetDepthMode(
                    Google.AR.Core.Config.DepthMode.Disabled);
            }
            catch
            {
                // Best effort: the default ARCore depth mode is disabled.
            }

            Log.Warn(
                Tag,
                "ARCore Depth API could not be enabled; continuing with " +
                "Plane-only ground acquisition. " +
                $"{exception.GetType().Name}: {exception.Message}");

            return false;
        }
    }

    private static void InspectSupportedCameraConfigurations(
        Session currentSession)
    {
        Log.Debug(
            Tag,
            "========================================");

        Log.Debug(
            Tag,
            "ARCore supported camera configurations");

        Log.Debug(
            Tag,
            "========================================");

        try
        {
            using CameraConfigFilter cameraConfigFilter =
                new(
                    currentSession);

            var cameraConfigs =
                currentSession.GetSupportedCameraConfigs(
                    cameraConfigFilter);

            if (cameraConfigs is null ||
                cameraConfigs.Count == 0)
            {
                Log.Warn(
                    Tag,
                    "ARCore returned no camera configurations.");

                Log.Debug(
                    Tag,
                    "The default ARCore camera configuration will be used.");

                return;
            }

            Log.Debug(
                Tag,
                $"Supported camera configuration count = {cameraConfigs.Count}");

            for (int index = 0;
                 index < cameraConfigs.Count;
                 index++)
            {
                CameraConfig? cameraConfig =
                    cameraConfigs[index];

                if (cameraConfig is null)
                {
                    Log.Warn(
                        Tag,
                        $"CameraConfig[{index}] is null.");

                    continue;
                }

                Log.Debug(
                    Tag,
                    $"----- CameraConfig[{index}] -----");

                try
                {
                    Log.Debug(
                        Tag,
                        $"CameraId = {cameraConfig.CameraId ?? "<null>"}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"CameraId = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    CameraConfig.FacingDirection facingDirection =
                        cameraConfig.GetFacingDirection();

                    Log.Debug(
                        Tag,
                        $"FacingDirection = {facingDirection}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"FacingDirection = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    global::Android.Util.Range fpsRange =
                        cameraConfig.FpsRange;

                    Log.Debug(
                        Tag,
                        $"FPS = {fpsRange}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"FPS = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    global::Android.Util.Size textureSize =
                        cameraConfig.TextureSize;

                    Log.Debug(
                        Tag,
                        $"GPU Texture Size = {textureSize.Width}x{textureSize.Height}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"GPU Texture Size = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    global::Android.Util.Size imageSize =
                        cameraConfig.ImageSize;

                    Log.Debug(
                        Tag,
                        $"CPU Image Size = {imageSize.Width}x{imageSize.Height}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"CPU Image Size = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    CameraConfig.DepthSensorUsage depthSensorUsage =
                        cameraConfig.GetDepthSensorUsage();

                    Log.Debug(
                        Tag,
                        $"DepthSensorUsage = {depthSensorUsage}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"DepthSensorUsage = <unavailable: {exception.GetType().Name}>");
                }

                try
                {
                    CameraConfig.StereoCameraUsage stereoCameraUsage =
                        cameraConfig.GetStereoCameraUsage();

                    Log.Debug(
                        Tag,
                        $"StereoCameraUsage = {stereoCameraUsage}");
                }
                catch (Exception exception)
                {
                    Log.Debug(
                        Tag,
                        $"StereoCameraUsage = <unavailable: {exception.GetType().Name}>");
                }
            }

            Log.Debug(
                Tag,
                "========================================");
        }
        catch (Exception exception)
        {
            Log.Warn(
                Tag,
                "Unable to inspect ARCore camera configurations. " +
                "The default camera configuration will be preserved. " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void LogTextureIntrinsicsOnce(
        ArCoreCamera camera)
    {
        if (textureIntrinsicsLogged)
        {
            return;
        }

        try
        {
            CameraIntrinsics? intrinsics =
                camera.TextureIntrinsics;

            if (intrinsics is null)
            {
                Log.Warn(
                    Tag,
                    "ARCore TextureIntrinsics returned null.");

                return;
            }

            using (intrinsics)
            {
                float[]? focalLength =
                    intrinsics.GetFocalLength();

                float[]? principalPoint =
                    intrinsics.GetPrincipalPoint();

                int[]? dimensions =
                    intrinsics.GetImageDimensions();

                if (focalLength is null ||
                    focalLength.Length < 2 ||
                    principalPoint is null ||
                    principalPoint.Length < 2 ||
                    dimensions is null ||
                    dimensions.Length < 2)
                {
                    Log.Warn(
                        Tag,
                        "ARCore texture intrinsics returned incomplete data.");

                    return;
                }

                Log.Debug(
                    Tag,
                    "========== ARCore GPU Texture Intrinsics ==========");

                Log.Debug(
                    Tag,
                    $"Dimensions = {dimensions[0]}x{dimensions[1]}");

                Log.Debug(
                    Tag,
                    $"FocalLength = fx={focalLength[0]:F3}, fy={focalLength[1]:F3}");

                Log.Debug(
                    Tag,
                    $"PrincipalPoint = cx={principalPoint[0]:F3}, cy={principalPoint[1]:F3}");

                Log.Debug(
                    Tag,
                    "==================================================");
            }

            textureIntrinsicsLogged =
                true;
        }
        catch (Exception exception)
        {
            Log.Warn(
                Tag,
                "Unable to read ARCore texture intrinsics. " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void SelectDiagnosticCpuCameraConfig(
        Session currentSession)
    {
        try
        {
            using CameraConfigFilter cameraConfigFilter =
                new(currentSession);

            IList<CameraConfig> cameraConfigs =
                currentSession.GetSupportedCameraConfigs(
                    cameraConfigFilter);

            if (cameraConfigs.Count == 0)
            {
                Log.Warn(
                    Tag,
                    "No ARCore camera configs available for CPU diagnostic.");

                return;
            }

            CameraConfig? selectedConfig =
                null;

            long bestCpuArea =
                0;

            for (int index = 0;
                 index < cameraConfigs.Count;
                 index++)
            {
                CameraConfig candidate =
                    cameraConfigs[index];

                CameraConfig.FacingDirection facingDirection =
                    candidate.GetFacingDirection();

                if (facingDirection.ToString() != "BACK")
                {
                    continue;
                }

                global::Android.Util.Size gpuSize =
                    candidate.TextureSize;

                global::Android.Util.Size cpuSize =
                    candidate.ImageSize;

                if (gpuSize.Width != 1920 ||
                    gpuSize.Height != 1080)
                {
                    continue;
                }

                long cpuArea =
                    (long)cpuSize.Width *
                    cpuSize.Height;

                if (cpuArea <= bestCpuArea)
                {
                    continue;
                }

                bestCpuArea =
                    cpuArea;

                selectedConfig =
                    candidate;
            }

            if (selectedConfig is null)
            {
                Log.Warn(
                    Tag,
                    "No suitable diagnostic CPU camera config found.");

                return;
            }

            currentSession.CameraConfig =
                selectedConfig;

            Log.Debug(
                Tag,
                "========================================");

            Log.Debug(
                Tag,
                "Diagnostic CPU camera config SELECTED:");

            Log.Debug(
                Tag,
                $"GPU Texture Size = " +
                $"{selectedConfig.TextureSize.Width}x" +
                $"{selectedConfig.TextureSize.Height}");

            Log.Debug(
                Tag,
                $"CPU Image Size = " +
                $"{selectedConfig.ImageSize.Width}x" +
                $"{selectedConfig.ImageSize.Height}");

            Log.Debug(
                Tag,
                $"FPS = {selectedConfig.FpsRange}");

            Log.Debug(
                Tag,
                "========================================");
        }
        catch (Exception exception)
        {
            Log.Warn(
                Tag,
                "Unable to select diagnostic CPU camera config. " +
                $"{exception.GetType().Name}: " +
                $"{exception.Message}");
        }
    }

    public void RequestCpuDiagnosticCapture()
    {
        captureCpuDiagnosticRequested =
            true;

        Log.Debug(
            Tag,
            "ARCore CPU diagnostic capture requested.");
    }

    private static bool TryCaptureCpuDiagnosticImage(
        Frame frame)
    {
        global::Android.Media.Image? image = null;
        try
        {
            image = frame.AcquireCameraImage();
            if (image is null) return false;

            Log.Debug(
                Tag,
                "========== ARCore CPU Image ==========");

            Log.Debug(
                Tag,
                $"Size = {image.Width}x{image.Height}");

            Log.Debug(
                Tag,
                $"Format = {image.Format}");

            global::Android.Media.Image.Plane[]? planes =
                image.GetPlanes();

            if (planes is null ||
                planes.Length < 3)
            {
                Log.Warn(
                    Tag,
                    "ARCore CPU image does not contain three YUV planes.");

                return true;
            }

            Log.Debug(
                Tag,
                $"Plane count = {planes.Length}");

            for (int index = 0;
                 index < planes.Length;
                 index++)
            {
                global::Android.Media.Image.Plane plane =
                    planes[index];

                Log.Debug(
                    Tag,
                    $"Plane[{index}] " +
                    $"RowStride={plane.RowStride}, " +
                    $"PixelStride={plane.PixelStride}, " +
                    $"Remaining={plane.Buffer?.Remaining() ?? 0}");
            }

            string? savedPath =
                SaveYuv420888AsJpeg(
                    image,
                    planes);

            if (savedPath is not null)
            {
                Log.Debug(
                    Tag,
                    "ARCore CPU diagnostic JPEG saved:");

                Log.Debug(
                    Tag,
                    savedPath);
            }
            else
            {
                Log.Warn(
                    Tag,
                    "ARCore CPU diagnostic JPEG was not saved.");
            }

            Log.Debug(
                Tag,
                "======================================");

            return true;
        }
        catch (
            Google.AR.Core.Exceptions.NotYetAvailableException)
        {
            return false;
        }
        catch (Exception exception)
        {
            Log.Warn(
                Tag,
                "ARCore CPU image diagnostic failed. " +
                $"{exception.GetType().Name}: " +
                $"{exception.Message}");

            return true;
        }
        finally
        {
            CloseAcquiredImage(ref image);
        }
    }

    private static void CloseAcquiredImage(ref global::Android.Media.Image? image)
    {
        var acquired = image;
        image = null;
        if (acquired is null) return;

        try
        {
            // Dispose releases the managed Java reference. Close returns the
            // native image to ARCore and must run before that reference is lost.
            using (acquired) acquired.Close();
        }
        catch (Exception exception)
        {
            Log.Warn(Tag, $"ARCore image release failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static string? SaveYuv420888AsJpeg(
        global::Android.Media.Image image,
        global::Android.Media.Image.Plane[] planes)
    {
        int width =
            image.Width;

        int height =
            image.Height;

        global::Android.Media.Image.Plane yPlane =
            planes[0];

        global::Android.Media.Image.Plane uPlane =
            planes[1];

        global::Android.Media.Image.Plane vPlane =
            planes[2];

        Java.Nio.ByteBuffer? yBuffer =
            yPlane.Buffer;

        Java.Nio.ByteBuffer? uBuffer =
            uPlane.Buffer;

        Java.Nio.ByteBuffer? vBuffer =
            vPlane.Buffer;

        if (yBuffer is null ||
            uBuffer is null ||
            vBuffer is null)
        {
            Log.Warn(
                Tag,
                "One or more YUV plane buffers are null.");

            return null;
        }

        byte[] nv21 =
            new byte[
                width *
                height *
                3 /
                2];

        int destinationIndex =
            0;

        int yRowStride =
            yPlane.RowStride;

        int yPixelStride =
            yPlane.PixelStride;

        int yBufferPosition =
            yBuffer.Position();

        for (int row = 0;
             row < height;
             row++)
        {
            int rowOffset =
                yBufferPosition +
                row *
                yRowStride;

            for (int column = 0;
                 column < width;
                 column++)
            {
                int sourceIndex =
                    rowOffset +
                    column *
                    yPixelStride;

                nv21[destinationIndex++] =
                    unchecked(
                        (byte)yBuffer.Get(
                            sourceIndex));
            }
        }

        int chromaWidth =
            width / 2;

        int chromaHeight =
            height / 2;

        int uRowStride =
            uPlane.RowStride;

        int uPixelStride =
            uPlane.PixelStride;

        int vRowStride =
            vPlane.RowStride;

        int vPixelStride =
            vPlane.PixelStride;

        int uBufferPosition =
            uBuffer.Position();

        int vBufferPosition =
            vBuffer.Position();

        for (int row = 0;
             row < chromaHeight;
             row++)
        {
            int uRowOffset =
                uBufferPosition +
                row *
                uRowStride;

            int vRowOffset =
                vBufferPosition +
                row *
                vRowStride;

            for (int column = 0;
                 column < chromaWidth;
                 column++)
            {
                int uIndex =
                    uRowOffset +
                    column *
                    uPixelStride;

                int vIndex =
                    vRowOffset +
                    column *
                    vPixelStride;

                byte v =
                    unchecked(
                        (byte)vBuffer.Get(
                            vIndex));

                byte u =
                    unchecked(
                        (byte)uBuffer.Get(
                            uIndex));

                nv21[destinationIndex++] =
                    v;

                nv21[destinationIndex++] =
                    u;
            }
        }

        using global::Android.Graphics.YuvImage yuvImage =
            new(
                nv21,
                global::Android.Graphics.ImageFormatType.Nv21,
                width,
                height,
                null);

        string fileName =
            $"arcore_cpu_{DateTime.Now:yyyyMMdd_HHmmss}.jpg";

        Java.IO.File directory =
            global::Android.App.Application.Context
                .GetExternalFilesDir(
                    global::Android.OS.Environment.DirectoryPictures)
            ??
            global::Android.App.Application.Context.FilesDir!;

        if (!directory.Exists())
        {
            directory.Mkdirs();
        }

        string filePath =
            System.IO.Path.Combine(
                directory.AbsolutePath,
                fileName);

        using System.IO.FileStream outputStream =
            new(
                filePath,
                System.IO.FileMode.Create,
                System.IO.FileAccess.Write,
                System.IO.FileShare.None);

        global::Android.Graphics.Rect cropRect =
            new(
                0,
                0,
                width,
                height);

        bool compressed =
            yuvImage.CompressToJpeg(
                cropRect,
                100,
                outputStream);

        outputStream.Flush();

        if (!compressed)
        {
            Log.Warn(
                Tag,
                "YuvImage.CompressToJpeg() returned false.");

            return null;
        }

        return filePath;
    }

}
