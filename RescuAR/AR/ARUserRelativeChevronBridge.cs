using System;
using System.Numerics;

namespace RescuAR.AR;

/// <summary>Publishes a short-lived direction cue for the current navigation trip.</summary>
public static class ARUserRelativeChevronBridge
{
    private static readonly object sync = new();
    private static CueSnapshot current;
    private static long nextRevision;

    public readonly record struct CueSnapshot(long DestinationVersion, ARRenderGenerationToken Generation,
        long TrackingEpoch, long WorldFrame, Vector2 Direction, double AvailableMeters, long ValidUntilMilliseconds,
        ARFrameMetadata SourceFrame, long Revision = 0)
    {
        public bool IsFor(long destinationVersion, in ARCameraPoseBridge.SpatialSnapshot frame, long now) =>
            DestinationVersion > 0 && DestinationVersion == destinationVersion && Generation.IsValid &&
            frame.Metadata.IsValid && frame.IsTracking && frame.Pose.IsTracking && Generation == frame.Generation &&
            SourceFrame.Generation == Generation && ARCameraPresentationPolicy.IsAfterRecovery(SourceFrame) &&
            ARCameraPresentationPolicy.IsAfterRecovery(frame.Metadata) &&
            TrackingEpoch == frame.TrackingEpoch && WorldFrame == frame.WorldFrame &&
            frame.PublishedAtMonotonicMilliseconds != long.MinValue && now >= frame.PublishedAtMonotonicMilliseconds &&
            now - frame.PublishedAtMonotonicMilliseconds <= ARCameraPoseBridge.MaximumPoseAgeMilliseconds &&
            now <= ValidUntilMilliseconds;
    }

    public static void Publish(long destinationVersion, ARCameraPoseBridge.SpatialSnapshot frame,
        Vector2 worldDirection, long validUntilMonotonicMilliseconds, double availableMeters = 3.0)
    {
        long now = Environment.TickCount64;
        float directionLengthSquared = worldDirection.LengthSquared();
        // An old pose must not revive a cue or clear a newer publication.
        if (frame.Metadata.IsValid && (!ARRenderGenerationBridge.IsCurrent(frame.Generation) ||
            !ARCameraPresentationPolicy.IsAfterRecovery(frame.Metadata))) return;
        if (destinationVersion <= 0 || !frame.Metadata.IsValid || !frame.IsFresh || !frame.IsTracking || !frame.Pose.IsTracking ||
            !float.IsFinite(directionLengthSquared) || directionLengthSquared < 0.0001f ||
            !double.IsFinite(availableMeters) || availableMeters <= 0 ||
            validUntilMonotonicMilliseconds <= now)
        {
            Clear();
            return;
        }

        lock (sync)
        {
            long revision = current.DestinationVersion == destinationVersion && current.Generation == frame.Generation &&
                current.TrackingEpoch == frame.TrackingEpoch && current.WorldFrame == frame.WorldFrame &&
                ARCameraPresentationPolicy.IsAfterRecovery(current.SourceFrame) && current.ValidUntilMilliseconds >= now
                ? current.Revision : ++nextRevision;
            current = new(destinationVersion, frame.Generation, frame.TrackingEpoch, frame.WorldFrame,
                Vector2.Normalize(worldDirection), availableMeters, validUntilMonotonicMilliseconds, frame.Metadata, revision);
        }
    }

    public static bool IsAvailable(long destinationVersion)
    {
        var frame = ARCameraPoseBridge.CurrentFrame;
        return TryGetForDraw(destinationVersion, frame, Environment.TickCount64, out _);
    }

    internal static bool TryGetForDraw(long destinationVersion, in ARCameraPoseBridge.SpatialSnapshot frame,
        long now, out CueSnapshot snapshot)
    {
        lock (sync) snapshot = current;
        return snapshot.IsFor(destinationVersion, frame, now);
    }

    public static void Clear()
    {
        lock (sync) current = default;
    }
}
