using System;
using System.Numerics;

namespace RescuAR.AR;

/// <summary>Publishes a short-lived direction cue for the current navigation trip.</summary>
public static class ARUserRelativeChevronBridge
{
    private static readonly object sync = new();
    private static CueSnapshot current;

    public readonly record struct CueSnapshot(long DestinationVersion, ARRenderGenerationToken Generation,
        long TrackingEpoch, long WorldFrame, Vector2 Direction, double AvailableMeters, long ValidUntilMilliseconds)
    {
        public bool IsFor(long destinationVersion, in ARCameraPoseBridge.SpatialSnapshot frame, long now) =>
            DestinationVersion > 0 && DestinationVersion == destinationVersion && Generation.IsValid &&
            frame.Metadata.IsValid && frame.IsTracking && frame.Pose.IsTracking && Generation == frame.Generation &&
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
        if (destinationVersion <= 0 || !frame.Metadata.IsValid || !frame.IsFresh || !frame.IsTracking || !frame.Pose.IsTracking ||
            !ARRenderGenerationBridge.IsCurrentSession(frame.Generation) ||
            !float.IsFinite(directionLengthSquared) || directionLengthSquared < 0.0001f ||
            !double.IsFinite(availableMeters) || availableMeters <= 0 ||
            validUntilMonotonicMilliseconds <= now)
        {
            Clear();
            return;
        }

        lock (sync)
            current = new(destinationVersion, frame.Generation, frame.TrackingEpoch, frame.WorldFrame,
                Vector2.Normalize(worldDirection), availableMeters, validUntilMonotonicMilliseconds);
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
