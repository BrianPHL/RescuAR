using RescuAR.Navigation.Projection;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace RescuAR.AR;

public enum ARRouteObstructionStatus
{
    Inactive,
    Unavailable,
    ThermalPause,
    Unknown,
    Observed,
    DepthBlocked,
    ManualBlocked
}

public readonly record struct ARRouteObstructionSnapshot(
    ARRouteObstructionStatus Status, bool ManualHold)
{
    public bool BlocksGuidance => Status is ARRouteObstructionStatus.DepthBlocked or
        ARRouteObstructionStatus.ManualBlocked or ARRouteObstructionStatus.ThermalPause;
}

public enum ARRouteDepthObservation
{
    Unknown,
    ObservedWithoutObstruction,
    Occupied
}

/// <summary>Draw-thread confirmation over distinct native Depth images.</summary>
public sealed class ARRouteObstructionConfirmation
{
    private const long MaximumEvidenceGapNanoseconds = 1_200_000_000;
    private const float MaximumOccupancyDisagreementSquared = 0.85f * 0.85f;
    private long destinationVersion;
    private long lastTimestamp;
    private int occupiedStreak;
    private int observedStreak;
    private Vector2 lastOccupancy;

    public bool IsBlocked { get; private set; }
    public long LastDepthTimestamp => lastTimestamp;

    public void SetDestination(long version)
    {
        if (destinationVersion == version) return;
        destinationVersion = version;
        IsBlocked = false;
        ResetEvidence();
    }

    public void ResetEvidence()
    {
        lastTimestamp = 0;
        occupiedStreak = 0;
        observedStreak = 0;
    }

    public void Observe(long timestamp, ARRouteDepthObservation observation, Vector2 occupancy = default)
    {
        if (timestamp <= lastTimestamp) return;
        if (timestamp - lastTimestamp > MaximumEvidenceGapNanoseconds)
            ResetEvidence();
        lastTimestamp = timestamp;

        if (observation == ARRouteDepthObservation.Occupied &&
            float.IsFinite(occupancy.X) && float.IsFinite(occupancy.Y))
        {
            if (Vector2.DistanceSquared(occupancy, lastOccupancy) > MaximumOccupancyDisagreementSquared)
                occupiedStreak = 0;
            lastOccupancy = occupancy;
            if (++occupiedStreak >= 2) IsBlocked = true;
        }
        else
        {
            occupiedStreak = 0;
        }

        if (observation == ARRouteDepthObservation.ObservedWithoutObstruction)
        {
            if (++observedStreak >= 3) IsBlocked = false;
        }
        else
        {
            observedStreak = 0;
        }
    }
}

/// <summary>
/// Looks for measured surfaces raised above the qualified nearby ground and
/// inside the registered route corridor. A nearer pixel outside that volume
/// can obscure the route, but cannot establish that the path is blocked.
/// </summary>
internal static class ARRouteObstructionPolicy
{
    private const float ProbeSpacing = 0.30f;
    private const float LookAheadMeters = 4.8f;
    private const float MinimumCameraRangeMeters = 0.6f;
    private const float HalfCorridorWidth = 0.43f;
    private const float MinimumObstacleHeight = 0.24f;
    private const float MaximumObstacleHeight = 1.6f;
    private const float DepthThroughProbeMargin = 0.12f;
    private const float GroundSupportTolerance = 0.13f;
    private const int MaximumStations = 16;
    private const int MinimumObservedStations = 3;

    internal static ARRouteDepthObservation Evaluate(
        ARDepthOcclusionBridge.DepthSnapshot depth, IReadOnlyList<ArHorizontalRoutePoint> points,
        float rootX, float rootZ, out Vector2 occupancy)
    {
        occupancy = default;
        Quaternion cameraRotation = Quaternion.Normalize(
            new(depth.RotationX, depth.RotationY, depth.RotationZ, depth.RotationW));
        if (!float.IsFinite(cameraRotation.W) || !(depth.GroundNormal.Y >= 0.85f) || points.Count < 2)
            return ARRouteDepthObservation.Unknown;
        var geometry = new DepthGeometry(depth, cameraRotation);
        var horizontalCamera = new Vector2(depth.CameraX, depth.CameraZ);
        double firstDistance = points[0].DistanceFromWindowStartMeters;
        double endDistance = Math.Min(points[^1].DistanceFromWindowStartMeters, firstDistance + LookAheadMeters);
        int leg = 1;
        int observed = 0;
        bool completeObservation = true;

        for (int station = 0; station < MaximumStations; station++)
        {
            double distance = firstDistance + (station + 1) * ProbeSpacing;
            if (distance > endDistance) break;
            while (leg < points.Count && points[leg].DistanceFromWindowStartMeters < distance) leg++;
            if (leg == points.Count) break;
            var first = points[leg - 1];
            var second = points[leg];
            double length = second.DistanceFromWindowStartMeters - first.DistanceFromWindowStartMeters;
            Vector2 a = new(first.X + rootX, first.Z + rootZ);
            Vector2 b = new(second.X + rootX, second.Z + rootZ);
            Vector2 delta = b - a;
            if (length <= 0 || delta.LengthSquared() < 0.0001f)
            {
                completeObservation = false;
                continue;
            }
            var center = Vector2.Lerp(a, b, (float)((distance - first.DistanceFromWindowStartMeters) / length));
            if (Vector2.DistanceSquared(center, horizontalCamera) < MinimumCameraRangeMeters * MinimumCameraRangeMeters)
                continue;
            var forward = Vector2.Normalize(delta);
            Vector2 lateral = new(-forward.Y, forward.X);
            var result = ObserveStation(geometry, center, forward, lateral, out occupancy);
            if (result == ARRouteDepthObservation.Occupied) return result;
            if (result == ARRouteDepthObservation.ObservedWithoutObstruction) observed++;
            else completeObservation = false;
        }

        return completeObservation && observed >= MinimumObservedStations
            ? ARRouteDepthObservation.ObservedWithoutObstruction : ARRouteDepthObservation.Unknown;
    }

    private static ARRouteDepthObservation ObserveStation(
        in DepthGeometry geometry, Vector2 center, Vector2 forward, Vector2 lateral, out Vector2 occupancy)
    {
        occupancy = default;
        bool allRaysObserved = true;
        int firstOccupiedPixel = -1;
        for (int width = -4; width <= 4; width++)
        {
            Vector2 horizontal = center + lateral * (width * 0.09f);
            for (int height = 0; height < 3; height++)
            {
                if (!geometry.TrySample(horizontal, 0.34f + height * 0.44f,
                    out int index, out float surfaceDepth, out float probeDepth))
                {
                    allRaysObserved = false;
                    continue;
                }
                if (surfaceDepth >= probeDepth + DepthThroughProbeMargin) continue;

                allRaysObserved = false;
                Vector3 surfacePoint = geometry.ReconstructSurface(index, surfaceDepth);
                Vector2 location = new(surfacePoint.X, surfacePoint.Z);
                float rise = surfacePoint.Y - geometry.GetFloorHeight(location);
                Vector2 relative = location - center;
                if (rise < MinimumObstacleHeight || rise > MaximumObstacleHeight ||
                    MathF.Abs(Vector2.Dot(relative, lateral)) > HalfCorridorWidth ||
                    MathF.Abs(Vector2.Dot(relative, forward)) > ProbeSpacing)
                    continue;

                if (firstOccupiedPixel < 0) firstOccupiedPixel = index;
                else if (index != firstOccupiedPixel)
                {
                    if (!HasGroundSupport(geometry, center, forward, lateral)) return ARRouteDepthObservation.Unknown;
                    occupancy = location;
                    return ARRouteDepthObservation.Occupied;
                }
            }
        }

        return allRaysObserved && HasGroundSupport(geometry, center, forward, lateral)
            ? ARRouteDepthObservation.ObservedWithoutObstruction : ARRouteDepthObservation.Unknown;
    }

    private static bool HasGroundSupport(in DepthGeometry geometry, Vector2 center, Vector2 forward, Vector2 lateral)
    {
        // Ground immediately before or beside the sample must also agree with
        // the tracked plane. An unobserved grade change cannot count as clear.
        Vector2 near = center - forward * 0.28f;
        return geometry.IsObservedFloor(near) ||
            geometry.IsObservedFloor(near + lateral * 0.32f) ||
            geometry.IsObservedFloor(near - lateral * 0.32f);
    }

    private readonly struct DepthGeometry
    {
        private readonly ARDepthOcclusionBridge.DepthSnapshot depth;
        private readonly Quaternion rotation;
        private readonly Vector3 camera;
        private readonly Quaternion inverseRotation;

        public DepthGeometry(ARDepthOcclusionBridge.DepthSnapshot depth, Quaternion rotation)
        {
            this.depth = depth;
            this.rotation = rotation;
            camera = new(depth.CameraX, depth.CameraY, depth.CameraZ);
            inverseRotation = Quaternion.Conjugate(rotation);
        }

        public float GetFloorHeight(Vector2 location)
        {
            var plane = depth.GroundWorldPosition;
            var normal = depth.GroundNormal;
            return plane.Y - (normal.X * (location.X - plane.X) + normal.Z * (location.Y - plane.Z)) / normal.Y;
        }

        public bool IsObservedFloor(Vector2 location)
        {
            if (!TrySample(location, 0, out int pixel, out float surfaceDepth, out _)) return false;
            Vector3 surface = ReconstructSurface(pixel, surfaceDepth);
            Vector2 position = new(surface.X, surface.Z);
            return Vector2.DistanceSquared(location, position) <= ProbeSpacing * ProbeSpacing &&
                MathF.Abs(surface.Y - GetFloorHeight(position)) <= GroundSupportTolerance;
        }

        public bool TrySample(Vector2 location, float height, out int pixel, out float surfaceDepth, out float probeDepth)
        {
            pixel = 0;
            surfaceDepth = 0;
            Vector3 cameraPoint = Vector3.Transform(
                new Vector3(location.X, GetFloorHeight(location) + height, location.Y) - camera, inverseRotation);
            probeDepth = -cameraPoint.Z;
            if (probeDepth <= 0.10f) return false;
            float x = (depth.PrincipalPointX + depth.FocalLengthX * cameraPoint.X / probeDepth)
                * depth.Width / depth.TextureWidth;
            float y = (depth.PrincipalPointY - depth.FocalLengthY * cameraPoint.Y / probeDepth)
                * depth.Height / depth.TextureHeight;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || x >= depth.Width || y < 0 || y >= depth.Height)
                return false;
            pixel = (int)y * depth.Width + (int)x;
            ushort rawDepth = depth.DepthMillimeters[pixel];
            if (rawDepth is < 180 or > 10000) return false;
            surfaceDepth = rawDepth * 0.001f;
            return true;
        }

        public Vector3 ReconstructSurface(int pixel, float surfaceDepth)
        {
            float x = (pixel % depth.Width + 0.5f) * depth.TextureWidth / depth.Width;
            float y = (pixel / depth.Width + 0.5f) * depth.TextureHeight / depth.Height;
            return camera + Vector3.Transform(
                new Vector3((x - depth.PrincipalPointX) * surfaceDepth / depth.FocalLengthX,
                    (depth.PrincipalPointY - y) * surfaceDepth / depth.FocalLengthY, -surfaceDepth), rotation);
        }
    }
}
