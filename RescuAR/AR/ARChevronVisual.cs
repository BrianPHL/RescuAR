using System;
using Evergine.Common.Graphics;
using Evergine.Components.Graphics3D;
using Evergine.Framework;
using Evergine.Framework.Graphics;
using Evergine.Framework.Graphics.Materials;
using Evergine.Mathematics;

namespace RescuAR.AR;

/// <summary>A small unlit V with an animated core and a fixed teal edge.</summary>
internal sealed class ARChevronVisual
{
    public const float HalfWidth = 0.32f;
    public const float HalfLength = 0.26f;

    public ARChevronVisual(Entity parent, string name, Style style)
    {
        Root = new Entity { Name = name, IsEnabled = false };
        Transform = new Transform3D();
        Root.AddComponent(Transform);
        parent.AddChild(Root);
        Edges = new Entity { Name = "GlowEdge" };
        Edges.AddComponent(new Transform3D());
        Root.AddChild(Edges);

        var left = new Vector3(-HalfWidth, 0, -HalfLength);
        var right = new Vector3(HalfWidth, 0, -HalfLength);
        var tip = new Vector3(0, 0, HalfLength);
        AddWing(Edges, "LeftEdge", left, tip, style.Edge, 0.16f, 0.006f);
        AddWing(Edges, "RightEdge", right, tip, style.Edge, 0.16f, 0.006f);
        AddWing(Root, "LeftCore", left, tip, style.Core.Material, 0.105f, 0.018f);
        AddWing(Root, "RightCore", right, tip, style.Core.Material, 0.105f, 0.018f);
    }

    public Entity Root { get; }
    public Transform3D Transform { get; }
    public Entity Edges { get; }

    private static void AddWing(Entity parent, string name, Vector3 start, Vector3 tip, Material material, float width, float y)
    {
        Vector3 span = tip - start;
        Vector3 center = (start + tip) * 0.5f;
        center.Y = y;
        parent.AddChild(CreatePart(name, material, center,
            new Vector3(width, 0.012f, span.Length()),
            new Vector3(0, MathF.Atan2(span.X, span.Z), 0)));
    }

    public static Entity CreatePart(string name, Material material, Vector3 position, Vector3 scale,
        Vector3 rotation = default, bool round = false)
    {
        var part = new Entity { Name = name };
        part.AddComponent(new Transform3D { LocalPosition = position, LocalScale = scale, LocalRotation = rotation });
        part.AddComponent(new MaterialComponent { Material = material, UseCopy = false, AsignedTo = "Default" });
        if (round)
            part.AddComponent(new SphereMesh { Diameter = 1, Tessellation = 5 });
        else
            part.AddComponent(new CubeMesh { Size = 1 });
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
