using System;
using Evergine.Common.Graphics;
using Evergine.Components.Graphics3D;
using Evergine.Components.Primitives;
using Evergine.Framework;
using Evergine.Framework.Graphics;
using Evergine.Framework.Graphics.Materials;
using Evergine.Mathematics;

namespace RescuAR.AR;

/// <summary>A filled chevron with a continuous apex and an optional teal outline.</summary>
internal sealed class ARChevronVisual
{
    public const float HalfWidth = 0.32f;
    public const float HalfLength = 0.26f;
    public const float SurfaceHeight = 0.018f;
    private const float BandDepth = 0.20f;
    private const float OutlineWidth = 0.014f;

    public ARChevronVisual(Entity parent, string name, Style style)
    {
        Root = new Entity { Name = name, IsEnabled = false };
        Transform = new Transform3D();
        Root.AddComponent(Transform);
        parent.AddChild(Root);
        Edges = CreateMeshPart("GlowEdge", style.Edge, new Transform3D(), new ChevronMesh(outline: true));
        Root.AddChild(Edges);
        Root.AddChild(CreateMeshPart("Core", style.Core.Material, new Transform3D(), new ChevronMesh(outline: false)));
    }

    public Entity Root { get; }
    public Transform3D Transform { get; }
    public Entity Edges { get; }

    internal static (Vector3[] Vertices, int[] Indices) CreateFace(bool outline)
    {
        var inner = CreateContour(OutlineWidth);
        // One connected face. The middle two triangles share the apex-to-notch edge.
        if (!outline) return (inner, [0, 2, 1, 0, 3, 2, 0, 4, 3, 0, 5, 4]);

        var outer = CreateContour(0);
        var indices = new int[outer.Length * 6];
        for (int i = 0; i < outer.Length; i++)
        {
            int next = (i + 1) % outer.Length;
            int innerCurrent = i + outer.Length;
            int innerNext = next + outer.Length;
            int start = i * 6;
            indices[start] = i;
            indices[start + 1] = innerNext;
            indices[start + 2] = next;
            indices[start + 3] = i;
            indices[start + 4] = innerCurrent;
            indices[start + 5] = innerNext;
        }
        // The outline and the core share a perimeter with no coplanar overlap.
        return ([.. outer, .. inner], indices);
    }

    private static Vector3[] CreateContour(float inset)
    {
        const float slope = (2 * HalfLength - BandDepth) / HalfWidth;
        float halfWidth = HalfWidth - inset;
        float diagonalInset = inset * MathF.Sqrt(1 + slope * slope);
        float tip = HalfLength - diagonalInset;
        float notch = HalfLength - BandDepth + diagonalInset;
        float shoulder = tip - slope * halfWidth;
        float tail = notch - slope * halfWidth;
        return
        [
            new(0, SurfaceHeight, tip),
            new(halfWidth, SurfaceHeight, shoulder),
            new(halfWidth, SurfaceHeight, tail),
            new(0, SurfaceHeight, notch),
            new(-halfWidth, SurfaceHeight, tail),
            new(-halfWidth, SurfaceHeight, shoulder)
        ];
    }

    private sealed class ChevronMesh(bool outline) : PrimitiveBaseMesh
    {
        private static readonly (Vector3[] Vertices, int[] Indices) Core = CreateFace(outline: false);
        private static readonly (Vector3[] Vertices, int[] Indices) Outline = CreateFace(outline: true);

        protected override int GetPrimitiveHashCode() => (typeof(ChevronMesh).GetHashCode() << 2) | (outline ? 2 : 1);

        protected override void Build(PrimitiveModelBuilder builder)
        {
            var (vertices, indices) = outline ? Outline : Core;
            builder.SetCapacity(indices.Length * 2, vertices.Length * 2);
            foreach (var vertex in vertices) AddVertex(vertex, Vector3.UnitY);
            foreach (var vertex in vertices) AddVertex(vertex, -Vector3.UnitY);
            for (int i = 0; i < indices.Length; i += 3)
            {
                builder.AddIndex(indices[i]);
                builder.AddIndex(indices[i + 1]);
                builder.AddIndex(indices[i + 2]);
                builder.AddIndex(vertices.Length + indices[i]);
                builder.AddIndex(vertices.Length + indices[i + 2]);
                builder.AddIndex(vertices.Length + indices[i + 1]);
            }

            void AddVertex(Vector3 vertex, Vector3 normal) => builder.AddVertex(vertex, normal,
                new Vector2((vertex.X + HalfWidth) / (2 * HalfWidth), (vertex.Z + HalfLength) / (2 * HalfLength)));
        }
    }

    public static Entity CreatePart(string name, Material material, Vector3 position, Vector3 scale,
        Vector3 rotation = default, bool round = false)
        => CreateMeshPart(name, material,
            new Transform3D { LocalPosition = position, LocalScale = scale, LocalRotation = rotation },
            round ? new SphereMesh { Diameter = 1, Tessellation = 5 } : new CubeMesh { Size = 1 });

    private static Entity CreateMeshPart(string name, Material material, Transform3D transform, MeshComponent mesh)
    {
        var part = new Entity { Name = name };
        part.AddComponent(transform);
        part.AddComponent(new MaterialComponent { Material = material, UseCopy = false, AsignedTo = "Default" });
        part.AddComponent(mesh);
        part.AddComponent(new MeshRenderer { IsCullingEnabled = false, IsEnabled = true });
        return part;
    }

    public static StandardMaterial Unlit(Material source, float red, float green, float blue) =>
        new(source.Clone())
        {
            BaseColorLinear = Color(red, green, blue),
            LightingEnabled = false,
            IBLEnabled = false,
            Metallic = 0,
            Roughness = 1
        };

    private static LinearColor Color(float red, float green, float blue) =>
        new() { A = 1, AsVector3 = new Vector3(red, green, blue) };

    internal sealed class Style(Material source)
    {
        public Material Edge { get; } = Unlit(source, 0, 0.36f, 0.43f).Material;
        public StandardMaterial Core { get; } = Unlit(source, 0.04f, 0.86f, 0.95f);
        public bool EdgesEnabled { get; private set; } = true;
        private long lastUpdate = long.MinValue;

        public bool Update()
        {
            long now = Environment.TickCount64;
            if (lastUpdate != long.MinValue && now - lastUpdate < 100) return false;
            lastUpdate = now;
            bool animate = ARPowerThermalPolicy.CurrentDecision.Mode == ARPowerThermalPolicy.WorkloadMode.Normal;
            bool edgeVisibilityChanged = animate != EdgesEnabled;
            EdgesEnabled = animate;

            if (!animate)
            {
                if (edgeVisibilityChanged) Core.BaseColorLinear = Color(0.04f, 0.86f, 0.95f);
                return edgeVisibilityChanged;
            }

            float pulse = 0.5f + 0.5f * MathF.Sin(now % 1600 * (2 * MathF.PI / 1600));
            Core.BaseColorLinear = Color(0.04f + pulse * 0.18f, 0.72f + pulse * 0.23f, 0.86f + pulse * 0.14f);
            return edgeVisibilityChanged;
        }
    }
}
