using System;

namespace RescuAR.AR;

/// <summary>Never present scene geometry without its live camera background.
/// In-flight conversion still owns the single RGBA target; do not reuse it.</summary>
public static class ARCameraPresentationPolicy
{
    private static readonly object sync = new();
    private static PresentedFrame lastPresentation;
    private static ARRenderGenerationToken recoveryGeneration;
    private static long recoveryStartedAt = long.MinValue;

    private readonly record struct PresentedFrame(ARFrameMetadata Metadata, long CompletedAt,
        ARUserRelativeChevronBridge.CueSnapshot RelativeCue);

    public static event Action? RelativeCuePresentationChanged;

    public static bool CanPresent(long graphicsGeneration, ARFrameMetadata metadata,
        bool hasTexture, long monotonicNow) => graphicsGeneration <= 0 ||
        (hasTexture && metadata.Generation.GraphicsGeneration == graphicsGeneration &&
         metadata.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, monotonicNow) &&
         ARRenderGenerationBridge.IsCurrent(metadata.Generation) && IsAfterRecovery(metadata));

    /// <summary>Retire camera and pose work already in flight before native recovery starts.</summary>
    public static void BeginRecovery(ARRenderGenerationToken generation, long monotonicNow)
    {
        lock (sync)
        {
            if (!generation.IsValid || !ARRenderGenerationBridge.IsCurrent(generation)) return;
            recoveryStartedAt = recoveryGeneration == generation
                ? Math.Max(recoveryStartedAt, monotonicNow) : monotonicNow;
            recoveryGeneration = generation;
        }
    }

    internal static bool IsAfterRecovery(ARFrameMetadata metadata)
    {
        lock (sync) return IsAfterRecoveryLocked(metadata);
    }

    private static bool IsAfterRecoveryLocked(ARFrameMetadata metadata) =>
        metadata.IsValid && (metadata.Generation != recoveryGeneration ||
            metadata.AcquiredAtMonotonicMilliseconds > recoveryStartedAt);

    public static bool RecordPresented(ARFrameMetadata metadata, long monotonicNow,
        ARUserRelativeChevronBridge.CueSnapshot relativeCue = default)
    {
        bool relativeChanged;
        lock (sync)
        {
            if (!IsAfterRecoveryLocked(metadata) || !ARRenderGenerationBridge.IsCurrent(metadata.Generation) ||
                !metadata.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, monotonicNow) ||
                lastPresentation.Metadata.Generation == metadata.Generation &&
                    lastPresentation.Metadata.FrameTimestamp >= metadata.FrameTimestamp)
                return false;

            if (relativeCue.Generation != metadata.Generation) relativeCue = default;
            relativeChanged = lastPresentation.RelativeCue.Revision != relativeCue.Revision;
            lastPresentation = new(metadata, monotonicNow, relativeCue);
        }
        if (relativeChanged) RelativeCuePresentationChanged?.Invoke();
        return true;
    }

    // UI polling can coincide with an in-flight conversion even while frames
    // are being presented between polls. Repeating an old texture never extends
    // the lifetime of its original camera acquisition.
    public static bool HasRecentPresentation(ARRenderGenerationToken generation, long monotonicNow) =>
        TryGetRecentPresentation(generation, monotonicNow, out _);

    private static bool TryGetRecentPresentation(ARRenderGenerationToken generation, long monotonicNow,
        out PresentedFrame presented)
    {
        lock (sync)
        {
            presented = lastPresentation;
            return presented.Metadata.Generation == generation && monotonicNow >= presented.CompletedAt &&
                presented.Metadata.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, monotonicNow) &&
                IsAfterRecoveryLocked(presented.Metadata) && ARRenderGenerationBridge.IsCurrent(generation);
        }
    }

    /// <summary>The last completed distinct image, including an expired receipt for diagnostics.</summary>
    public static bool TryGetLastPresentation(ARRenderGenerationToken generation, out ARFrameMetadata metadata,
        out long presentedAt)
    {
        lock (sync)
        {
            metadata = lastPresentation.Metadata;
            presentedAt = lastPresentation.CompletedAt;
            return metadata.IsValid && metadata.Generation == generation;
        }
    }

    public static bool HasPresentedRelativeCue(long destinationVersion)
    {
        long now = Environment.TickCount64;
        var frame = ARCameraPoseBridge.CurrentFrame;
        return TryGetRecentPresentation(frame.Generation, now, out var presented) &&
            presented.RelativeCue.IsFor(destinationVersion, frame, now) &&
            ARCameraPoseBridge.IsCurrentTrackingFrame(frame) &&
            ARUserRelativeChevronBridge.TryGetForDraw(destinationVersion, frame, now, out var current) &&
            current.Revision == presented.RelativeCue.Revision &&
            !ARCameraSpatialController.GetRouteObstruction(destinationVersion).BlocksGuidance;
    }
}
