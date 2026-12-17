using System;
using System.Collections.Generic;
using System.Threading;
using Evergine.Framework;
using Evergine.Framework.Graphics;
using Evergine.Mathematics;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Projection;
using NumericsVector3 = System.Numerics.Vector3;

namespace RescuAR.AR;

/// <summary>Renders one trusted route window with a pooled set of floor chevrons.</summary>
public static partial class ARRouteRenderer
{
    private const string LogTag = "RescuAR-ARRoute";
    public const string RouteRootEntityName = "ARRouteRoot";

    // Keep route-geometry validation and diagnostic display capacities independent of the chevron pool.
    public static int MaximumRouteSegments => 64;
    public static int MaximumDiagnosticSegments => 512;

    private static readonly object sync = new();
    private static Entity? activeRouteRoot;
    private static long boundGraphicsGeneration;
    private static long appliedRouteVersion = -1;
    private static int activeSegmentCount;
    private static ARRoutePlacement appliedPlacement;
    private static RouteVisibilitySnapshot visibility;
    private static int depthOcclusionRequested;

    private static ChevronDrawSlot[] chevrons = [];
    private static ARChevronVisual.Style? chevronStyle;
    private static Entity? character;
    private static Transform3D? characterTransform;
    private static DiagnosticLine[] diagnosticSlots = [];
    private static Material? diagnosticMaterial;
    private static NearbyRoadLineProjector.RoadLineSegment[] diagnosticLines = [];
    private static RoadDiagnosticPlacement diagnosticPlacement;
    private static long diagnosticVersion;
    private static long appliedDiagnosticVersion = -1;

    public readonly record struct RoadDiagnosticPlacement(
        bool Active, float X, float Z, long AnchorGeneration, long SessionGeneration);

    public readonly record struct RouteVisibilitySnapshot(
        long RouteVersion, long Session, long GroundReference, long MeasuredAt, bool RootEnabled,
        int PreparedMarks, int EnabledMarks, int InFrontMarks, int ViewportMidpoints,
        ARRoutePlacement Placement = default, float RootX = 0, float RootZ = 0,
        float CameraX = 0, float CameraZ = 0, ViewportBounds MarkBounds = default,
        float RootY = 0, float CameraY = 0, bool GuideEnabled = false);

    public readonly record struct ViewportBounds(int Segments, float Left, float Top, float Right, float Bottom)
    {
        public ViewportBounds Include(System.Numerics.Vector2 a, System.Numerics.Vector2 b) =>
            new(Segments + 1,
                Segments == 0 ? MathF.Min(a.X, b.X) : MathF.Min(Left, MathF.Min(a.X, b.X)),
                Segments == 0 ? MathF.Min(a.Y, b.Y) : MathF.Min(Top, MathF.Min(a.Y, b.Y)),
                Segments == 0 ? MathF.Max(a.X, b.X) : MathF.Max(Right, MathF.Max(a.X, b.X)),
                Segments == 0 ? MathF.Max(a.Y, b.Y) : MathF.Max(Bottom, MathF.Max(a.Y, b.Y)));
    }

    public static RoadDiagnosticPlacement CurrentRoadDiagnosticPlacement
    {
        get { lock (sync) return diagnosticPlacement; }
    }

    public static RouteVisibilitySnapshot Visibility
    {
        get { lock (sync) return visibility; }
    }

    public static ARRoutePlacement AppliedPlacement
    {
        get { lock (sync) return appliedPlacement; }
    }

    public static int ActiveSegmentCount
    {
        get { lock (sync) return activeSegmentCount; }
    }

    public static long AppliedRouteVersion
    {
        get { lock (sync) return appliedRouteVersion; }
    }

    public static bool DepthOcclusionRequested => Volatile.Read(ref depthOcclusionRequested) != 0;

    public static void SetDepthOcclusionRequested(bool requested) =>
        Volatile.Write(ref depthOcclusionRequested, requested ? 1 : 0);

    public static Entity Create(Material sourceMaterial)
    {
        ArgumentNullException.ThrowIfNull(sourceMaterial);
        var root = new Entity { Name = RouteRootEntityName, IsEnabled = false };
        root.AddComponent(new Transform3D());
        var style = new ARChevronVisual.Style(sourceMaterial);
        var slots = new ChevronDrawSlot[ARRouteChevronLayout.Capacity];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = new(new ARChevronVisual(root, $"ARRouteChevron_{i}", style));
        var model = CreateCharacter(root, "ARRoutePointingGuide", sourceMaterial, out var modelTransform);

        lock (sync)
        {
            activeRouteRoot = root;
            boundGraphicsGeneration = ARRenderGenerationBridge.Current.GraphicsGeneration;
            chevrons = slots;
            chevronStyle = style;
            character = model;
            characterTransform = modelTransform;
            diagnosticSlots = [];
            diagnosticMaterial = style.Core.Material;
            appliedDiagnosticVersion = -1;
            appliedRouteVersion = -1;
            appliedPlacement = default;
            activeSegmentCount = 0;
            visibility = default;
            appliedGuidancePoints = [];
            presentedGuidance = default;
            lastCompletedGuidanceFrame = default;
            lastGuidanceNotification = long.MinValue;
            Volatile.Write(ref depthOcclusionRequested, 0);
        }
        return root;
    }

    public static void ShowRoadDiagnostics(IReadOnlyList<NearbyRoadLineProjector.RoadLineSegment> lines,
        float worldX, float worldZ, long anchorGeneration, long sessionGeneration)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0 || lines.Count > MaximumDiagnosticSegments || anchorGeneration <= 0 || sessionGeneration <= 0)
            throw new ArgumentOutOfRangeException(nameof(lines));
        var copy = new NearbyRoadLineProjector.RoadLineSegment[lines.Count];
        for (int i = 0; i < copy.Length; i++) copy[i] = lines[i];
        lock (sync)
        {
            diagnosticLines = copy;
            diagnosticPlacement = new(true, worldX, worldZ, anchorGeneration, sessionGeneration);
            diagnosticVersion++;
        }
    }

    public static void HideRoadDiagnostics()
    {
        lock (sync)
        {
            diagnosticPlacement = default;
            diagnosticLines = [];
            diagnosticVersion++;
        }
    }

    /// <summary>Updates route entities only when a new qualified navigation window is published.</summary>
    public static bool ProcessDrawThreadWork(Entity routeRoot)
    {
        ArgumentNullException.ThrowIfNull(routeRoot);
        RoadDiagnosticPlacement roads;
        NearbyRoadLineProjector.RoadLineSegment[] lines;
        long roadsVersion;
        lock (sync)
        {
            if (!ReferenceEquals(activeRouteRoot, routeRoot) ||
                !ARRenderGenerationBridge.IsCurrentGraphics(boundGraphicsGeneration))
                return false;
            roads = diagnosticPlacement;
            lines = diagnosticLines;
            roadsVersion = diagnosticVersion;
        }
        if (roads.Active)
            return ApplyRoadDiagnostics(routeRoot, lines, roadsVersion);

        if (appliedDiagnosticVersion != -1)
        {
            foreach (var line in diagnosticSlots) line.Entity.IsEnabled = false;
            appliedDiagnosticVersion = -1;
            lock (sync) appliedRouteVersion = -1;
        }

        var route = ARRouteBridge.Current;
        if (!ARRenderGenerationBridge.IsCurrentSession(route.Generation))
        {
            if (activeSegmentCount > 0) ClearRouteMarks();
            return false;
        }
        if (route.Version == appliedRouteVersion) return activeSegmentCount > 0;

        lock (sync)
        {
            appliedRouteVersion = route.Version;
            appliedPlacement = route.Placement;
        }
        if (!route.IsAvailable || route.Points.Count < 2)
        {
            ClearRouteMarks();
            return false;
        }

        var prepared = ARRouteGeometrySanitizer.Prepare(route.Points, MaximumRouteSegments + 1);
        var points = prepared.Points;
        Span<ARRouteChevronLayout.Mark> marks = stackalloc ARRouteChevronLayout.Mark[ARRouteChevronLayout.Capacity];
        int count = points.Count >= 2 && points.Count <= MaximumRouteSegments + 1 &&
            prepared.FirstPointPreserved && prepared.FinalPointPreserved
            ? ARRouteChevronLayout.Fill(points, route.NavigationState.VisualKind,
                route.NavigationState.WindowStartProgressMeters, marks)
            : 0;

        // Bridge quality remains the count of accepted centerline spans. Actual visible marks are measured separately.
        ARRouteBridge.PublishGeometryQuality(route, prepared, count == 0 ? 0 : points.Count - 1, MaximumRouteSegments);
        if (count == 0)
        {
            ClearRouteMarks();
            return false;
        }

        for (int i = 0; i < count; i++) chevrons[i].Apply(marks[i]);
        for (int i = count; i < chevrons.Length; i++) chevrons[i].Visual.Root.IsEnabled = false;
        appliedGuidancePoints = CopyGuidancePrefix(points, marks[count - 1].EndProgress);
        lock (sync) activeSegmentCount = count;

        if (character is not null && characterTransform is not null)
        {
            if (route.NavigationState.VisualKind == RouteVisualKind.RouteWindow &&
                ARRouteChevronLayout.TryGetGuidePose(points, marks[..count], out var pose))
            {
                character.IsEnabled = true;
                characterTransform.LocalPosition = new(pose.Center.X, 0, pose.Center.Z);
                characterTransform.LocalRotation = new(0, MathF.Atan2(pose.Direction.X, pose.Direction.Y), 0);
            }
            else character.IsEnabled = false;
        }

        AndroidLog.Debug(LogTag, $"Route renderer applied window {route.Version} with {count} chevrons.");
        return true;
    }

    private static IReadOnlyList<ArHorizontalRoutePoint> CopyGuidancePrefix(IReadOnlyList<ArHorizontalRoutePoint> points,
        double endProgress)
    {
        var prefix = new List<ArHorizontalRoutePoint> { points[0] };
        for (int i = 1; i < points.Count; i++)
        {
            var end = points[i];
            if (end.DistanceFromWindowStartMeters <= endProgress)
            {
                prefix.Add(end);
                continue;
            }
            var start = points[i - 1];
            double span = end.DistanceFromWindowStartMeters - start.DistanceFromWindowStartMeters;
            double portion = (endProgress - start.DistanceFromWindowStartMeters) / span;
            if (portion > 0)
                prefix.Add(new((float)(start.X + (end.X - start.X) * portion),
                    (float)(start.Z + (end.Z - start.Z) * portion), endProgress));
            break;
        }
        return prefix;
    }

    private static void ClearRouteMarks()
    {
        foreach (var mark in chevrons) mark.Visual.Root.IsEnabled = false;
        if (character is not null) character.IsEnabled = false;
        appliedGuidancePoints = [];
        lock (sync) activeSegmentCount = 0;
    }

    private static bool ApplyRoadDiagnostics(Entity root, NearbyRoadLineProjector.RoadLineSegment[] lines, long version)
    {
        if (appliedDiagnosticVersion == version) return activeSegmentCount > 0;
        ClearRouteMarks();
        lock (sync) appliedPlacement = default;
        if (diagnosticMaterial is null) return false;

        if (diagnosticSlots.Length < lines.Length)
        {
            int previousCount = diagnosticSlots.Length;
            Array.Resize(ref diagnosticSlots, lines.Length);
            for (int i = previousCount; i < diagnosticSlots.Length; i++)
            {
                var entity = ARChevronVisual.CreatePart($"ARRoadDiagnostic_{i}", diagnosticMaterial,
                    Vector3.Zero, Vector3.One);
                entity.IsEnabled = false;
                root.AddChild(entity);
                diagnosticSlots[i] = new(entity, entity.FindComponent<Transform3D>()!);
            }
        }
        int count = 0;
        for (int i = 0; i < diagnosticSlots.Length; i++)
        {
            var line = diagnosticSlots[i];
            line.Entity.IsEnabled = i < lines.Length && line.Apply(lines[i]);
            if (line.Entity.IsEnabled) count++;
        }
        appliedDiagnosticVersion = version;
        lock (sync) activeSegmentCount = count;
        AndroidLog.Debug(LogTag, $"GEOJSON DIAGNOSTIC LINES: {count}/{lines.Length} rendered.");
        return count > 0;
    }

    public static void TeardownGraphicsGeneration(long graphicsGeneration)
    {
        lock (sync)
        {
            if (boundGraphicsGeneration != graphicsGeneration) return;
            if (activeRouteRoot is not null) activeRouteRoot.IsEnabled = false;
            activeRouteRoot = null;
            chevrons = [];
            chevronStyle = null;
            character = null;
            characterTransform = null;
            diagnosticSlots = [];
            diagnosticMaterial = null;
            diagnosticPlacement = default;
            diagnosticLines = [];
            appliedDiagnosticVersion = -1;
            appliedRouteVersion = -1;
            activeSegmentCount = 0;
            appliedPlacement = default;
            boundGraphicsGeneration = 0;
            visibility = default;
            appliedGuidancePoints = [];
            presentedGuidance = default;
            lastCompletedGuidanceFrame = default;
            lastGuidanceNotification = long.MinValue;
            Volatile.Write(ref depthOcclusionRequested, 0);
        }
    }

    public static void ApplyCameraVisualPolicy(Vector3 routeRootWorldPosition, ARCameraPoseBridge.SpatialSnapshot frame)
    {
        if (!frame.IsTracking || !frame.Pose.IsTracking || appliedDiagnosticVersion != -1 || activeSegmentCount == 0 ||
            chevronStyle is not { } style || !style.Update()) return;
        foreach (var mark in chevrons) mark.Visual.Edges.IsEnabled = style.EdgesEnabled;
    }

    public static void PublishVisibility(bool rootEnabled, Vector3 rootPosition, ARCameraPoseBridge.SpatialSnapshot frame)
    {
        long measuredAt = Environment.TickCount64;
        var previous = Visibility;
        if (previous.RouteVersion == appliedRouteVersion && previous.RootEnabled == rootEnabled &&
            previous.Session == frame.Generation.SessionGeneration &&
            previous.GroundReference == frame.Anchor.ReferenceGeneration &&
            measuredAt >= previous.MeasuredAt && measuredAt - previous.MeasuredAt < 250) return;

        int prepared = appliedDiagnosticVersion == -1 ? activeSegmentCount : 0;
        int enabled = rootEnabled ? prepared : 0;
        int inFront = 0, viewport = 0;
        ViewportBounds bounds = default;
        var root = ToNumerics(rootPosition);
        var orientation = new System.Numerics.Quaternion(frame.Pose.RotationX, frame.Pose.RotationY,
            frame.Pose.RotationZ, frame.Pose.RotationW);
        if (enabled > 0 && FloodSimulationProjection.TryCreateProjector(
                new(frame.Pose.PositionX, frame.Pose.PositionY, frame.Pose.PositionZ),
                orientation, frame.Projection, out var projector))
        {
            for (int i = 0; i < enabled; i++)
            {
                var mark = chevrons[i];
                var center = projector.ToCameraSpace(root + ToNumerics(mark.Center));
                if (center.Z < -0.01f)
                {
                    inFront++;
                    var clip = projector.ToClipSpace(center);
                    if (clip.W > 0 && MathF.Abs(clip.X) <= clip.W && MathF.Abs(clip.Y) <= clip.W)
                        viewport++;
                }
#if RESCUAR_DIAGNOSTICS
                var tip = root + ToNumerics(mark.Tip);
                if (projector.TryProjectSegment(root + ToNumerics(mark.LeftWing), tip, out var a, out var b))
                    bounds = bounds.Include(a, b);
                if (projector.TryProjectSegment(root + ToNumerics(mark.RightWing), tip, out a, out b))
                    bounds = bounds.Include(a, b);
#endif
            }
        }

        lock (sync) visibility = new(appliedRouteVersion, frame.Generation.SessionGeneration,
            frame.Anchor.ReferenceGeneration, measuredAt, rootEnabled, prepared, enabled, inFront, viewport,
            appliedPlacement, rootPosition.X, rootPosition.Z, frame.Pose.PositionX, frame.Pose.PositionZ,
            bounds, rootPosition.Y, frame.Pose.PositionY, enabled > 0 && character?.IsEnabled == true);
    }

    internal static Entity CreateCharacter(Entity root, string name, Material source, out Transform3D transform,
        bool compact = false)
    {
        transform = new();
        var model = new Entity { Name = name, IsEnabled = false };
        model.AddComponent(transform);
        root.AddChild(model);

        Material vest = ARChevronVisual.Unlit(source, 0.02f, 0.58f, 0.65f).Material;
        Material uniform = ARChevronVisual.Unlit(source, 0.025f, 0.10f, 0.14f).Material;
        Material accent = ARChevronVisual.Unlit(source, 0.90f, 0.98f, 0.95f).Material;
        model.AddChild(ARChevronVisual.CreatePart("Helmet", accent, new(0, 0.73f, 0), new(0.19f, 0.13f, 0.19f), round: true));
        model.AddChild(ARChevronVisual.CreatePart("Head", uniform, new(0, 0.65f, 0.01f), new(0.14f, 0.15f, 0.14f), round: true));
        model.AddChild(ARChevronVisual.CreatePart("Vest", vest, new(0, 0.46f, 0), new(0.24f, 0.27f, 0.13f), round: true));
        model.AddChild(ARChevronVisual.CreatePart("LeftLeg", uniform, new(-0.065f, 0.17f, 0), new(0.083f, 0.34f, 0.10f)));
        model.AddChild(ARChevronVisual.CreatePart("RightLeg", uniform, new(0.065f, 0.17f, 0), new(0.083f, 0.34f, 0.10f)));
        model.AddChild(ARChevronVisual.CreatePart("PointingArm", compact ? accent : vest,
            new(-0.14f, 0.555f, 0.15f), new(0.075f, 0.075f, 0.28f)));
        if (!compact)
        {
            model.AddChild(ARChevronVisual.CreatePart("ReflectiveStripe", accent, new(0, 0.47f, 0), new(0.235f, 0.032f, 0.131f)));
            model.AddChild(ARChevronVisual.CreatePart("RestingArm", vest, new(0.14f, 0.45f, 0), new(0.07f, 0.21f, 0.07f),
                new(0, 0, 0.16f)));
            model.AddChild(ARChevronVisual.CreatePart("PointingHand", accent, new(-0.14f, 0.555f, 0.304f), new(0.064f, 0.055f, 0.073f), round: true));
        }
        return model;
    }

    private sealed class ChevronDrawSlot(ARChevronVisual visual)
    {
        public ARChevronVisual Visual { get; } = visual;
        public Vector3 Center { get; private set; }
        public Vector3 Forward { get; private set; }
        public Vector3 Tip { get; private set; }
        public Vector3 LeftWing { get; private set; }
        public Vector3 RightWing { get; private set; }

        public void Apply(ARRouteChevronLayout.Mark mark)
        {
            const float coreHeight = 0.018f;
            Forward = new(mark.Direction.X, 0, mark.Direction.Y);
            var right = new Vector3(Forward.Z, 0, -Forward.X);
            Center = new(mark.Center.X, 0, mark.Center.Z);
            var core = Center + new Vector3(0, coreHeight * mark.Scale, 0);
            var along = Forward * (ARChevronVisual.HalfLength * mark.Scale);
            var across = right * (ARChevronVisual.HalfWidth * mark.Scale);
            Tip = core + along;
            LeftWing = core - along - across;
            RightWing = core - along + across;
            Visual.Transform.LocalPosition = Center;
            Visual.Transform.LocalRotation = new(0, MathF.Atan2(Forward.X, Forward.Z), 0);
            Visual.Transform.LocalScale = new(mark.Scale, mark.Scale, mark.Scale);
            Visual.Root.IsEnabled = true;
        }
    }

    private sealed class DiagnosticLine(Entity entity, Transform3D transform)
    {
        public Entity Entity { get; } = entity;

        public bool Apply(NearbyRoadLineProjector.RoadLineSegment line)
        {
            var delta = new Vector3(line.End.X - line.Start.X, 0, line.End.Z - line.Start.Z);
            float length = delta.Length();
            if (!float.IsFinite(length) || length < 0.009f) return false;
            transform.LocalPosition = new(line.Start.X + delta.X * 0.5f, 0, line.Start.Z + delta.Z * 0.5f);
            transform.LocalRotation = new(0, MathF.Atan2(delta.X, delta.Z), 0);
            transform.LocalScale = new(0.25f, 0.04f, length);
            return true;
        }
    }
}
