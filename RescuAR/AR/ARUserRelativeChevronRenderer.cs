using System;
using System.Threading;
using Evergine.Framework;
using Evergine.Framework.Graphics;
using Evergine.Mathematics;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Projection;
using Direction2 = System.Numerics.Vector2;
using Position3 = System.Numerics.Vector3;
using Rotation = System.Numerics.Quaternion;

namespace RescuAR.AR;

/// <summary>Pooled hovering direction marks and a guide owned by the current camera.</summary>
internal static class ARUserRelativeChevronRenderer
{
    private const int ChevronCount = 3;
    private const float SpacingMeters = 0.64f;
    private const float CueSize = 0.62f;
    private const float GuideScale = 0.62f;
    private const float GuideSideOffsetMeters = 0.50f;
    private const float GuideRiseMeters = 0.10f;
    private static SceneCue? current;

    internal enum DrawBlocker { None, SpatialPolicy, Pavement, Obstruction, CueUnavailable, InvalidPose, GraphicsTeardown }

    internal static Entity Create(Material source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var cue = new SceneCue(source, ARRenderGenerationBridge.Current.GraphicsGeneration);
        Volatile.Write(ref current, cue);
        return cue.Root;
    }

    internal static ARUserRelativeChevronBridge.CueSnapshot ProcessDrawThreadWork(long graphicsGeneration, long trip,
        in ARCameraPoseBridge.SpatialSnapshot frame, DrawBlocker blocker)
    {
        var visual = Volatile.Read(ref current);
        if (visual is null || visual.GraphicsGeneration != graphicsGeneration) return default;
        if (blocker != DrawBlocker.None)
        {
            visual.SetDrawState(0, trip, blocker);
            return default;
        }
        if (!ARUserRelativeChevronBridge.TryGetForDraw(trip, frame, Environment.TickCount64, out var cue))
        {
            visual.SetDrawState(0, trip, DrawBlocker.CueUnavailable);
            return default;
        }

        if (visual.Frame != frame.Version || visual.Direction != cue.Direction)
        {
            if (!TryGetCuePose(frame, out var center, out var orientation))
            {
                visual.SetDrawState(0, trip, DrawBlocker.InvalidPose);
                return default;
            }
            visual.Transform.LocalPosition = new(center.X, center.Y, center.Z);
            if (visual.Direction != cue.Direction)
                visual.Transform.LocalRotation = new(0, MathF.Atan2(cue.Direction.X, cue.Direction.Y), 0);
            float viewScale = GetViewScale(frame.Metadata.CameraZoomRatio);
            var guide = GetGuideLocalOffset(orientation, cue.Direction, viewScale);
            visual.GuideTransform.LocalPosition = new(guide.X, guide.Y, guide.Z);
            if (visual.GuideViewScale != viewScale)
            {
                visual.GuideTransform.LocalScale = new Vector3(GuideScale * viewScale);
                visual.GuideViewScale = viewScale;
            }
            visual.Frame = frame.Version;
            visual.Direction = cue.Direction;
        }

        // Short spans near bends only need one or two direction marks. The
        // marks are centered in view and convey a bearing, so no turn geometry
        // is inferred from the user's position.
        int count = 1 + (cue.AvailableMeters >= SpacingMeters ? 1 : 0) +
            (cue.AvailableMeters >= 2 * SpacingMeters ? 1 : 0);
        if (visual.Style.Update())
            foreach (var mark in visual.Marks) mark.Edges.IsEnabled = visual.Style.EdgesEnabled;
        visual.SetDrawState(count, trip, DrawBlocker.None);
        return cue;
    }

    internal static bool TryGetCueCenter(in ARCameraPoseBridge.SpatialSnapshot frame, out Position3 center) =>
        TryGetCuePose(frame, out center, out _);

    private static bool TryGetCuePose(in ARCameraPoseBridge.SpatialSnapshot frame, out Position3 center,
        out Rotation orientation)
    {
        var pose = frame.Pose;
        var camera = new Position3(pose.PositionX, pose.PositionY, pose.PositionZ);
        orientation = new Rotation(pose.RotationX, pose.RotationY, pose.RotationZ, pose.RotationW);
        float length = orientation.LengthSquared();
        center = default;
        if (!IsFinite(camera) || !float.IsFinite(length) || length < 0.0001f) return false;
        orientation = Rotation.Normalize(orientation);

        // Keep the cue visible while the phone points across the route. Its
        // yaw remains in world coordinates and comes from the route, so
        // panning the phone does not rotate the direction indicated.
        center = camera + Position3.Transform(new Position3(0, -0.32f, -2.35f), orientation);
        var anchor = frame.Anchor;
        if (anchor.IsAvailable && anchor.IsVerified &&
            LocalArNavigationPolicy.IsGroundReferenceLocal(camera.X, camera.Z, anchor.PositionX, anchor.PositionZ) &&
            float.IsFinite(anchor.PositionY) && camera.Y - anchor.PositionY is >= 0.5f and <= 2.2f)
        {
            var hovered = new Position3(center.X, anchor.PositionY + 0.42f, center.Z);
            var local = Position3.Transform(hovered - camera, Rotation.Conjugate(orientation));
            if (local.Z <= -1.0f && MathF.Abs(local.Y) <= -0.48f * local.Z * GetViewScale(frame.Metadata.CameraZoomRatio))
                center = hovered;
        }
        return IsFinite(center);
    }

    private static float GetViewScale(float zoomRatio) =>
        float.IsFinite(zoomRatio) && zoomRatio >= 1 ? 1 / zoomRatio : 1;

    internal static Position3 GetGuideLocalOffset(Rotation cameraOrientation, Direction2 routeDirection, float viewScale)
    {
        // Project camera-right onto the horizontal plane, then express it in
        // the cue's route-aligned axes. The guide inherits the chevrons' yaw.
        var lateral = Position3.Transform(Position3.UnitX, cameraOrientation) * GuideSideOffsetMeters;
        return new Position3(lateral.X * routeDirection.Y - lateral.Z * routeDirection.X, GuideRiseMeters,
            lateral.X * routeDirection.X + lateral.Z * routeDirection.Y) * viewScale;
    }

    private static bool IsFinite(Position3 point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    internal static void ReportCompletedDraw(long graphicsGeneration)
    {
        var visual = Volatile.Read(ref current);
        if (visual is not null && visual.GraphicsGeneration == graphicsGeneration)
            visual.ReportDrawState(drawCompleted: true);
    }

    internal static void TeardownGraphicsGeneration(long graphicsGeneration)
    {
        var visual = Volatile.Read(ref current);
        if (visual is not null && visual.GraphicsGeneration == graphicsGeneration &&
            ReferenceEquals(Interlocked.CompareExchange(ref current, null, visual), visual))
        {
            visual.SetDrawState(0, 0, DrawBlocker.GraphicsTeardown);
            visual.ReportDrawState(drawCompleted: false);
        }
    }

    private sealed class SceneCue
    {
        public SceneCue(Material source, long graphicsGeneration)
        {
            GraphicsGeneration = graphicsGeneration;
            Root = new Entity { Name = "ARUserRelativeChevrons", IsEnabled = false };
            Transform = new Transform3D();
            Root.AddComponent(Transform);
            Style = new ARChevronVisual.Style(source);
            var guide = ARRouteRenderer.CreateCharacter(Root, "ARUserRelativePointingGuide", source,
                out var guideTransform, compact: true);
            GuideTransform = guideTransform;
            GuideTransform.LocalScale = new Vector3(GuideScale);
            guide.IsEnabled = true;
            for (int index = 0; index < Marks.Length; index++)
            {
                var mark = new ARChevronVisual(Root, $"ARUserRelativeChevron_{index}", Style);
                mark.Transform.LocalScale = new Vector3(CueSize);
                Marks[index] = mark;
            }
        }

        public long GraphicsGeneration { get; }
        public Entity Root { get; }
        public Transform3D Transform { get; }
        public Transform3D GuideTransform { get; }
        public ARChevronVisual.Style Style { get; }
        public ARChevronVisual[] Marks { get; } = new ARChevronVisual[ChevronCount];
        public long Frame { get; set; } = long.MinValue;
        public Direction2 Direction { get; set; }
        public float GuideViewScale { get; set; } = 1;
        private int visibleCount;
        private long trip;
        private DrawBlocker blocker;
        private int reportedCount;
        private long reportedTrip;

        public void SetDrawState(int count, long destinationVersion, DrawBlocker drawBlocker)
        {
            trip = destinationVersion;
            blocker = drawBlocker;
            if (visibleCount == count) return;
            if (count != 0)
            {
                for (int index = 0; index < Marks.Length; index++)
                {
                    var mark = Marks[index];
                    mark.Root.IsEnabled = index < count;
                    if (index < count)
                        mark.Transform.LocalPosition = new(0, 0, (index - (count - 1) * 0.5f) * SpacingMeters);
                }
            }
            Root.IsEnabled = count != 0;
            visibleCount = count;
        }

        public void ReportDrawState(bool drawCompleted)
        {
            if (visibleCount == reportedCount && (visibleCount == 0 || trip == reportedTrip)) return;
            reportedCount = visibleCount;
            reportedTrip = trip;
            AndroidLog.Info("RescuAR-ARRoute", $"NAV_RELATIVE_CHEVRONS trip={trip}; count={visibleCount}; " +
                $"mode=Relative; guideEnabled={visibleCount != 0}; drawCompleted={drawCompleted}; blocker={blocker}.");
        }
    }
}
