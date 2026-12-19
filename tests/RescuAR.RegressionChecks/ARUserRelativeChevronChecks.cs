using System.Numerics;
using RescuAR.AR;
using MeshPoint = Evergine.Mathematics.Vector3;

internal static class ARUserRelativeChevronChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSharedMesh(check);
        var camera = new Vector3(10, 1.5f, -7);
        var generation = new ARRenderGenerationToken(1, 2, 3);
        var frame = Frame(generation, camera, Quaternion.Identity);
        var cue = new ARUserRelativeChevronBridge.CueSnapshot(10, generation, 4, 5, Vector2.UnitX, 2, 1500, frame.Metadata);
        check(cue.IsFor(10, frame, 1499) &&
            !cue.IsFor(11, frame, 1499) && !cue.IsFor(10, frame, 1501),
            "user-relative chevrons are scoped to a live trip and expire");
        check(!(cue with { ValidUntilMilliseconds = 2500 }).IsFor(10, frame, 1751),
            "recent route evidence cannot keep a cue on an old camera pose");
        check(!cue.IsFor(10, Frame(generation with { SessionGeneration = 2 }, camera, Quaternion.Identity), 1499) &&
            !cue.IsFor(10, Frame(generation, camera, Quaternion.Identity, epoch: 6), 1499) &&
            !cue.IsFor(10, Frame(generation, camera, Quaternion.Identity, world: 6), 1499) &&
            !cue.IsFor(10, Frame(generation, camera, Quaternion.Identity, isTracking: false), 1499),
            "session, world, and tracking changes invalidate the preceding relative direction");

        var step = new Vector3(1.5f, 0, -0.4f);
        var moved = Frame(generation, camera + step, Quaternion.Identity);
        check(ARUserRelativeChevronRenderer.TryGetCueCenter(frame, out var first) &&
            ARUserRelativeChevronRenderer.TryGetCueCenter(moved, out var second) &&
            Vector3.Distance(second - first, step) < 0.001f &&
            MathF.Abs(first.Y - (camera.Y - 0.32f)) < 0.001f,
            "relative direction cues follow camera translation and can hover without a ground anchor");
        var turned = Frame(generation, camera, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        check(ARUserRelativeChevronRenderer.TryGetCueCenter(turned, out var visible) &&
            MathF.Abs(visible.X - (camera.X - 2.35f)) < 0.001f &&
            cue.IsFor(10, turned, 1499) && cue.Direction == Vector2.UnitX,
            "panning moves the hovering cue into view while preserving the route bearing");

        var routeYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var firstGuide = ARUserRelativeChevronRenderer.GetGuideLocalOffset(Quaternion.Identity, cue.Direction, 1);
        var turnedGuide = ARUserRelativeChevronRenderer.GetGuideLocalOffset(routeYaw, cue.Direction, 1);
        check(Vector3.Distance(Vector3.Transform(firstGuide, routeYaw), new(0.50f, 0.10f, 0)) < 0.001f &&
            Vector3.Distance(Vector3.Transform(turnedGuide, routeYaw), new(0, 0.10f, -0.50f)) < 0.001f,
            "the relative guide stays raised at camera-right while inheriting the chevrons' route yaw");
        check(Vector3.Distance(ARUserRelativeChevronRenderer.GetGuideLocalOffset(routeYaw, cue.Direction, 1f / 3),
            turnedGuide / 3) < 0.001f, "zooming keeps the relative character beside the cue inside the tighter crop");

        ARCameraPoseBridge.SpatialSnapshot bad = Frame(generation, new Vector3(float.NaN, 1, 0), Quaternion.Identity);
        check(!ARUserRelativeChevronRenderer.TryGetCueCenter(bad, out _),
            "an invalid pose cannot place a relative chevron");
    }

    private static void CheckSharedMesh(Action<bool, string> check)
    {
        var (core, coreIndices) = ARChevronVisual.CreateFace(outline: false);
        var (outline, outlineIndices) = ARChevronVisual.CreateFace(outline: true);
        check(core.Length == 6 && outline.Length == 12 && core[0].X == 0 && core[3].X == 0 &&
            core[0].Z > core[3].Z && core[3].Z > core[2].Z &&
            core[1].X == -core[5].X && core[2].X == -core[4].X &&
            core[1].Z == core[5].Z && core[2].Z == core[4].Z,
            "shared chevron has a centered forward apex, open notch and symmetric capped arms");
        check(core.SequenceEqual(outline.Skip(core.Length)) && outline.All(vertex =>
                MathF.Abs(vertex.X) <= ARChevronVisual.HalfWidth && MathF.Abs(vertex.Z) <= ARChevronVisual.HalfLength &&
                vertex.Y == ARChevronVisual.SurfaceHeight),
            "shared chevron has a flush outline seam inside the existing projection bounds");

        var coreAreas = TriangleAreas(core, coreIndices);
        var outlineAreas = TriangleAreas(outline, outlineIndices);
        float exteriorArea = 0;
        for (int i = 0; i < core.Length; i++)
        {
            var a = outline[i];
            var b = outline[(i + 1) % core.Length];
            exteriorArea += a.Z * b.X - a.X * b.Z;
        }
        check(coreAreas.Length == 4 && outlineAreas.Length == 12 && coreAreas.All(area => area > 0) &&
            outlineAreas.All(area => area > 0) && MathF.Abs(coreAreas.Sum() + outlineAreas.Sum() - exteriorArea) < 0.00001f,
            "core and outline tessellate the chevron face with consistent winding and area");
    }

    private static float[] TriangleAreas(MeshPoint[] vertices, int[] indices)
    {
        var areas = new float[indices.Length / 3];
        for (int i = 0; i < areas.Length; i++)
        {
            var a = vertices[indices[i * 3]];
            var b = vertices[indices[i * 3 + 1]] - a;
            var c = vertices[indices[i * 3 + 2]] - a;
            areas[i] = b.X * c.Z - b.Z * c.X;
        }
        return areas;
    }

    private static ARCameraPoseBridge.SpatialSnapshot Frame(ARRenderGenerationToken generation, Vector3 position,
        Quaternion rotation, long epoch = 4, long world = 5, bool isTracking = true) =>
        new(1, new ARFrameMetadata(generation, 1, new ARDisplayGeometrySnapshot(generation.GeometryGeneration, 0, 1080, 1920)),
            1000, isTracking, string.Empty,
            new ARCameraPoseBridge.PoseSnapshot(isTracking, position.X, position.Y, position.Z,
                rotation.X, rotation.Y, rotation.Z, rotation.W, 1),
            ARCameraPoseBridge.ProjectionSnapshot.Unavailable, ARCameraPoseBridge.AnchorSnapshot.Unavailable,
            epoch, world);
}
