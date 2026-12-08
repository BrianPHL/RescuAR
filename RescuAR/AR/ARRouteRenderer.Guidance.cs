using Evergine.Mathematics;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.State;
using System;
using System.Collections.Generic;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;

namespace RescuAR.AR;

public static partial class ARRouteRenderer
{
    private const int GuidanceNotificationIntervalMilliseconds = 250;
    private const double LocatorBehindAngleDegrees = 135;

    private static IReadOnlyList<ArHorizontalRoutePoint> appliedGuidancePoints = [];
    private static PresentedGuidanceSnapshot presentedGuidance;
    private static ARFrameMetadata lastCompletedGuidanceFrame;
    private static long lastGuidanceNotification = long.MinValue;

    // Raised outside the renderer lock. Consumers marshal updates to their UI thread.
    public static event Action? PresentedGuidanceChanged;

    public enum RouteLocatorDirection
    {
        None,
        Left,
        Right,
        Behind
    }

    /// <summary>The qualified route window from a completed camera draw.</summary>
    public readonly record struct PresentedGuidanceSnapshot(
        long RouteVersion, ARFrameMetadata CameraFrame, long TrackingEpoch, long WorldFrame,
        long GroundReference, long PresentedAt, bool HasNavigableGeometry, bool RouteVisible,
        RouteLocatorDirection LocatorDirection, double? CameraToEntryHeadingDegrees,
        IReadOnlyList<ArHorizontalRoutePoint> Points, int EnabledPointCount, long PermissionVersion = 0)
    {
        public ARRenderGenerationToken Generation => CameraFrame.Generation;
        public long FrameTimestamp => CameraFrame.FrameTimestamp;
    }

    public static bool TryGetPresentedGuidance(ARRouteBridge.RouteSnapshot route,
        ARCameraPoseBridge.SpatialSnapshot frame, out PresentedGuidanceSnapshot guidance)
    {
        lock (sync) guidance = presentedGuidance;

        long now = Environment.TickCount64;
        if (guidance.HasNavigableGeometry && guidance.RouteVersion == route.Version &&
            ARCameraSpatialController.CanPresentRouteGuidance(guidance.PermissionVersion) &&
            IsOwnedRouteWindow(route, frame) &&
            guidance.Generation == frame.Generation && guidance.TrackingEpoch == frame.TrackingEpoch &&
            guidance.WorldFrame == frame.WorldFrame && guidance.GroundReference == frame.Anchor.ReferenceGeneration &&
            guidance.CameraFrame.DisplayGeometry == frame.DisplayGeometry &&
            guidance.CameraFrame.CameraZoomRatio == frame.Metadata.CameraZoomRatio &&
            guidance.PresentedAt <= now &&
            guidance.CameraFrame.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, now) &&
            ARCameraPoseBridge.IsCurrentTrackingFrame(frame) && ARRouteBridge.Current.Version == route.Version &&
            (!MldGuidanceBridge.AppliesTo(route) || MldGuidanceBridge.CanRenderPath(route, frame, route.DestinationVersion)))
            return true;

        guidance = default;
        return false;
    }

    private static bool IsOwnedRouteWindow(ARRouteBridge.RouteSnapshot route, ARCameraPoseBridge.SpatialSnapshot frame)
        => route.IsAvailable && route.NavigationState.IsAvailable &&
            route.NavigationState.VisualKind == RouteVisualKind.RouteWindow &&
            route.DestinationVersion > 0 && route.DestinationVersion == NavigationDestinationBridge.Current.Version &&
            !string.IsNullOrEmpty(route.RouteGeometryFingerprint) &&
            frame.Anchor.IsAvailable && route.Placement.IsAvailable && route.Placement.IsFor(frame);

    // Draw-thread only. Project the same enabled ribbon and arrow slots as the scene.
    // Centerlines are clipped against the camera frustum; UI overlays can cover pixels.
    internal static PresentedGuidanceSnapshot CaptureGuidanceDraw(bool rootEnabled, Vector3 rootPosition,
        ARRouteBridge.RouteSnapshot route, ARCameraPoseBridge.SpatialSnapshot frame, ARFrameMetadata cameraFrame,
        long permissionVersion)
    {
        if (!rootEnabled || route.Version != appliedRouteVersion || appliedGuidancePoints.Count < 2 ||
            !IsOwnedRouteWindow(route, frame) ||
            cameraFrame.Generation != frame.Generation || cameraFrame.DisplayGeometry != frame.DisplayGeometry ||
            cameraFrame.CameraZoomRatio != frame.Metadata.CameraZoomRatio) return default;

        var camera = new NumericsVector3(frame.Pose.PositionX, frame.Pose.PositionY, frame.Pose.PositionZ);
        var orientation = new NumericsQuaternion(frame.Pose.RotationX, frame.Pose.RotationY,
            frame.Pose.RotationZ, frame.Pose.RotationW);
        if (!FloodSimulationProjection.TryCreateProjector(camera, orientation, frame.Projection, out var projector))
            return default;

        var root = new NumericsVector3(rootPosition.X, rootPosition.Y, rootPosition.Z);
        NumericsVector3 entryStart = default, entryDelta = default, locatorTarget = default;
        bool entryComplete = false, hasLocatorTarget = false, routeVisible = false;
        int enabledSegments = 0;
        for (int i = 0; i < activeSegmentCount; i++)
        {
            var segment = segmentSlots[i];
            // Depth hides the suffix at the first obstructed segment. Never
            // evaluate a maneuver past that boundary.
            if (!segment.GeometryAvailable || !segment.Entity.IsEnabled) break;

            var start = root + ToNumerics(segment.LocalStart);
            var end = root + ToNumerics(segment.LocalEnd);
            if (enabledSegments++ == 0) entryStart = start;
            if (!entryComplete)
            {
                entryDelta = end - entryStart;
                entryComplete = entryDelta.LengthSquared() >= 4;
            }

            if (!hasLocatorTarget)
            {
                var target = projector.ToCameraSpace((start + end) * 0.5f);
                if (target.X * target.X + target.Z * target.Z >= 0.16f)
                {
                    locatorTarget = target;
                    hasLocatorTarget = true;
                }
            }

            if (!routeVisible) routeVisible = projector.TryProjectSegment(start, end, out _, out _);
        }

        if (enabledSegments == 0) return default;
        foreach (var arrow in arrowSlots)
        {
            if (routeVisible) break;
            if (arrow.GeometryAvailable && arrow.Entity.IsEnabled)
                routeVisible = projector.TryProjectSegment(root + ToNumerics(arrow.LocalStart),
                    root + ToNumerics(arrow.LocalEnd), out _, out _);
        }

        return new(route.Version, cameraFrame, frame.TrackingEpoch, frame.WorldFrame,
            frame.Anchor.ReferenceGeneration, 0, true, routeVisible,
            !routeVisible && hasLocatorTarget ? GetLocatorDirection(projector, locatorTarget) : RouteLocatorDirection.None,
            GetEntryHeading(projector.Inverse, entryDelta), appliedGuidancePoints, enabledSegments + 1,
            permissionVersion);
    }

    private static NumericsVector3 ToNumerics(Vector3 point) => new(point.X, point.Y, point.Z);

    private static RouteLocatorDirection GetLocatorDirection(FloodSimulationProjection.Projector projector,
        NumericsVector3 target)
    {
        double angle = Math.Atan2(target.X, -target.Z) * 180 / Math.PI;
        if (Math.Abs(angle) >= LocatorBehindAngleDegrees) return RouteLocatorDirection.Behind;
        var clip = projector.ToClipSpace(target);
        if (!float.IsFinite(clip.X) || !float.IsFinite(clip.W)) return RouteLocatorDirection.None;
        if (target.Z < 0 && clip.W > 0)
        {
            if (clip.X < -clip.W) return RouteLocatorDirection.Left;
            if (clip.X > clip.W) return RouteLocatorDirection.Right;
            // A horizontal turn cannot recover a route that is only above or below the camera.
            return RouteLocatorDirection.None;
        }
        return angle < 0 ? RouteLocatorDirection.Left : RouteLocatorDirection.Right;
    }

    private static double? GetEntryHeading(NumericsQuaternion inverseCameraRotation, NumericsVector3 entryDelta)
    {
        var forward = NumericsVector3.Transform(-NumericsVector3.UnitZ,
            NumericsQuaternion.Conjugate(inverseCameraRotation));
        if (forward.X * forward.X + forward.Z * forward.Z < 0.01f ||
            entryDelta.X * entryDelta.X + entryDelta.Z * entryDelta.Z < 0.04f) return null;
        double cross = forward.X * entryDelta.Z - forward.Z * entryDelta.X;
        double dot = forward.X * entryDelta.X + forward.Z * entryDelta.Z;
        return Math.Atan2(cross, dot) * 180 / Math.PI;
    }

    internal static void CompleteGuidanceDraw(PresentedGuidanceSnapshot drawn, ARFrameMetadata cameraFrame, long now)
    {
        if (drawn.HasNavigableGeometry &&
            (drawn.CameraFrame != cameraFrame ||
             !cameraFrame.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, now) ||
             ARRouteBridge.Current.Version != drawn.RouteVersion))
            drawn = default;

        bool notify;
        lock (sync)
        {
            var previous = presentedGuidance;
            if (!ARRenderGenerationBridge.IsCurrent(cameraFrame.Generation) ||
                (lastCompletedGuidanceFrame.Generation == cameraFrame.Generation &&
                    lastCompletedGuidanceFrame.FrameTimestamp > cameraFrame.FrameTimestamp))
                return;

            lastCompletedGuidanceFrame = cameraFrame;
            if (drawn.HasNavigableGeometry && !ARCameraSpatialController.CanPresentRouteGuidance(drawn.PermissionVersion))
                drawn = default;
            presentedGuidance = drawn.HasNavigableGeometry ? drawn with { PresentedAt = now } : default;
            notify = previous.HasNavigableGeometry != drawn.HasNavigableGeometry ||
                previous.RouteVersion != drawn.RouteVersion || previous.Generation != drawn.Generation ||
                previous.TrackingEpoch != drawn.TrackingEpoch || previous.WorldFrame != drawn.WorldFrame ||
                previous.GroundReference != drawn.GroundReference || previous.RouteVisible != drawn.RouteVisible ||
                previous.LocatorDirection != drawn.LocatorDirection || previous.EnabledPointCount != drawn.EnabledPointCount ||
                drawn.HasNavigableGeometry && previous.FrameTimestamp != drawn.FrameTimestamp &&
                now - lastGuidanceNotification >= GuidanceNotificationIntervalMilliseconds;
            if (notify) lastGuidanceNotification = now;
        }
        if (notify) PresentedGuidanceChanged?.Invoke();
    }

    internal static void SuppressPresentedGuidance()
    {
        lock (sync)
        {
            if (!presentedGuidance.HasNavigableGeometry) return;
            presentedGuidance = default;
        }
        PresentedGuidanceChanged?.Invoke();
    }

    internal static void ExpireGuidanceDraw(long graphicsGeneration, long now)
    {
        PresentedGuidanceSnapshot held;
        lock (sync) held = presentedGuidance;
        if (!held.HasNavigableGeometry || held.Generation.GraphicsGeneration != graphicsGeneration) return;
        if (held.CameraFrame.IsFresh(ARCameraTextureBridge.MaximumTextureAgeMilliseconds, now) &&
            ARRenderGenerationBridge.IsCurrent(held.Generation) &&
            ARRouteBridge.Current.Version == held.RouteVersion) return;

        lock (sync)
        {
            if (presentedGuidance != held) return;
            presentedGuidance = default;
            lastGuidanceNotification = now;
        }
        PresentedGuidanceChanged?.Invoke();
    }
}
