using RescuAR.Diagnostics;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.State;
using System;

namespace RescuAR.AR;

public static partial class ARCameraSpatialController
{
    private static readonly object obstructionSync = new();
    private static readonly ARRouteObstructionConfirmation obstructionConfirmation = new();
    private static long obstructionTrip;
    private static long manuallyBlockedTrip;
    private static long sampledDepthSession;
    private static long sampledDepthTimestamp;
    private static ObstructionReference obstructionReference;
    private static float obstructionRootX;
    private static float obstructionRootZ;
    private static ARRouteDepthObservation lastDepthObservation;
    private static ARRouteObstructionStatus depthObstructionStatus;

    public static event Action? RouteObstructionChanged;

    public static ARRouteObstructionSnapshot GetRouteObstruction(long destinationVersion)
    {
        if (destinationVersion <= 0) return default;
        lock (obstructionSync) return GetObstructionLocked(destinationVersion);
    }

    public static void SetManualRouteObstruction(long destinationVersion, bool blocked)
    {
        var destination = NavigationDestinationBridge.Current;
        if (!destination.IsAvailable || destination.Version != destinationVersion) return;
        lock (obstructionSync)
        {
            long next = blocked ? destinationVersion : 0;
            if (manuallyBlockedTrip == next) return;
            manuallyBlockedTrip = next;
        }
        if (blocked) ARRouteRenderer.SuppressPresentedGuidance();
        RouteObstructionChanged?.Invoke();
    }

    private static ARRouteObstructionSnapshot GetObstructionLocked(long destinationVersion)
    {
        bool manualHold = manuallyBlockedTrip == destinationVersion;
        var status = obstructionTrip == destinationVersion
            ? depthObstructionStatus : ARRouteObstructionStatus.Inactive;
        if (manualHold && status != ARRouteObstructionStatus.DepthBlocked)
            status = ARRouteObstructionStatus.ManualBlocked;
        return new(status, manualHold);
    }

    private static ARRouteObstructionSnapshot UpdateRouteObstruction(
        long destinationVersion, ARRouteBridge.RouteSnapshot route, ARCameraPoseBridge.SpatialSnapshot frame,
        bool qualifiedWindow, bool depthEnabled, bool thermalAllowsDepth, float rootX, float rootZ)
    {
        ARRouteObstructionSnapshot next;
        bool changed;
        lock (obstructionSync)
        {
            var before = destinationVersion == 0 ? default : GetObstructionLocked(destinationVersion);
            if (obstructionTrip != destinationVersion)
            {
                obstructionTrip = destinationVersion;
                if (manuallyBlockedTrip != destinationVersion) manuallyBlockedTrip = 0;
                obstructionConfirmation.SetDestination(destinationVersion);
                obstructionReference = default;
                lastDepthObservation = ARRouteDepthObservation.Unknown;
            }

            var reference = qualifiedWindow
                ? new ObstructionReference(frame.Generation, frame.TrackingEpoch, frame.WorldFrame,
                    frame.Anchor.ReferenceGeneration, route.RouteGeometryFingerprint)
                : default;
            float shiftX = rootX - obstructionRootX;
            float shiftZ = rootZ - obstructionRootZ;
            bool movedRegistration = qualifiedWindow && shiftX * shiftX + shiftZ * shiftZ > 0.25f * 0.25f;
            if (reference != obstructionReference || movedRegistration || !thermalAllowsDepth)
            {
                obstructionReference = reference;
                obstructionRootX = rootX;
                obstructionRootZ = rootZ;
                obstructionConfirmation.ResetEvidence();
                lastDepthObservation = ARRouteDepthObservation.Unknown;
            }

            depthObstructionStatus = ARRouteObstructionStatus.Inactive;
            if (qualifiedWindow)
            {
                depthObstructionStatus = depthEnabled
                    ? ARRouteObstructionStatus.ThermalPause : ARRouteObstructionStatus.Unavailable;
                if (depthEnabled && thermalAllowsDepth)
                {
                    if (sampledDepthSession != frame.Generation.SessionGeneration)
                    {
                        sampledDepthSession = frame.Generation.SessionGeneration;
                        sampledDepthTimestamp = 0;
                    }
                    using var depthLease = ARFrameCoherencePolicy.AcquireDepthForSpatialFrame(frame, sampledDepthTimestamp);
                    if (depthLease is not null)
                    {
                        var depth = depthLease.Snapshot;
                        sampledDepthTimestamp = depth.FrameTimestamp;
                        var occupancy = default(System.Numerics.Vector2);
                        lastDepthObservation = depth.GroundIsVerified &&
                            depth.GroundReferenceGeneration == frame.Anchor.ReferenceGeneration &&
                            ARRouteVisualPolicy.IsDepthSnapshotUsable(depth, frame.FrameTimestamp)
                            ? ARRouteObstructionPolicy.Evaluate(depth, route.Points, rootX, rootZ,
                                out occupancy)
                            : ARRouteDepthObservation.Unknown;
                        obstructionConfirmation.Observe(depth.FrameTimestamp, lastDepthObservation, occupancy);
                    }

                    depthObstructionStatus = lastDepthObservation == ARRouteDepthObservation.ObservedWithoutObstruction &&
                        frame.FrameTimestamp - obstructionConfirmation.LastDepthTimestamp <=
                            ARFrameCoherencePolicy.MaximumDepthPoseSkewNanoseconds
                        ? ARRouteObstructionStatus.Observed : ARRouteObstructionStatus.Unknown;
                }
            }
            if (obstructionConfirmation.IsBlocked) depthObstructionStatus = ARRouteObstructionStatus.DepthBlocked;

            next = destinationVersion == 0 ? default : GetObstructionLocked(destinationVersion);
            // Unknown and observed-without-obstruction both use the same UI
            // presentation. Between spaced Depth images these may fluctuate.
            changed = before != next &&
                !(IsChecking(before.Status) && IsChecking(next.Status));
        }
        if (changed)
        {
            if (next.BlocksGuidance) ARRouteRenderer.SuppressPresentedGuidance();
            AndroidLog.Info("RescuAR-ARRoute", $"AR WALKING CORRIDOR: state={next.Status}.");
            RouteObstructionChanged?.Invoke();
        }
        return next;
    }

    private static bool IsChecking(ARRouteObstructionStatus status) =>
        status is ARRouteObstructionStatus.Unknown or ARRouteObstructionStatus.Observed;

    private readonly record struct ObstructionReference(ARRenderGenerationToken Generation, long TrackingEpoch,
        long WorldFrame, long GroundReference, string? RouteFingerprint);
}
