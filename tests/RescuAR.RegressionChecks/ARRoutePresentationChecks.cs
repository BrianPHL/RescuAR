using System.Numerics;
using System.Reflection;
using RescuAR.AR;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.State;

internal static class ARRoutePresentationChecks
{
    public static void Run(Action<bool, string> check)
    {
        var previousGeneration = ARRenderGenerationBridge.Current;
        bool previousAccepting = ARRenderGenerationBridge.IsAcceptingFrames;
        var previousDestination = NavigationDestinationBridge.Current;
        var generation = new ARRenderGenerationToken(631, 632, 633);
        ARFrameMetadata camera = default;
        var completeDraw = typeof(ARRouteRenderer).GetMethod("CompleteGuidanceDraw",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var expireDraw = typeof(ARRouteRenderer).GetMethod("ExpireGuidanceDraw",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var permissionVersion = typeof(ARCameraSpatialController).GetProperty("RouteGuidancePresentationVersion",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        ArHorizontalRoutePoint[] points = [new(0, -1, 0), new(0, -4, 3)];
        try
        {
            ARRenderGenerationBridge.Activate(generation);
            ARCameraSpatialController.SetRouteRenderingEnabled(true, "presentation fixture");
            ARCameraSpatialController.SetRouteRecoveryRebasePending(false, "presentation fixture");
            ARCameraPoseBridge.Clear();
            ARTrackingStateBridge.Clear();
            NavigationDestinationBridge.Set("Presentation fixture", new(14.6, 121.0));
            long trip = NavigationDestinationBridge.Current.Version;
            camera = new ARFrameMetadata(generation, 1_000_000_000, new(633, 0, 1080, 1920));
            ARTrackingStateBridge.PublishObservation(generation.SessionGeneration, "TRACKING", "NONE",
                camera.FrameTimestamp, true);
            ARCameraPoseBridge.PublishFrame(true, "NONE", 0, 1, 0, 0, 0, 0, 1,
                [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, -1, 0, 0, -.2f, 0], .1f, 100,
                new(7, generation, 11, ARGroundLifecycleState.Provisional, ARGroundTrust.Provisional,
                    Environment.TickCount64, "presentation fixture"), 0, 0, 0, camera);
            var frame = ARCameraPoseBridge.CurrentFrame;
            var placement = new ARRoutePlacement(generation, frame.Anchor.ReferenceGeneration, frame.Version,
                Environment.TickCount64, 0, 0, 0, 0, null, "fixture", 0,
                TrackingEpoch: frame.TrackingEpoch, WorldFrame: frame.WorldFrame);

            ARRouteBridge.RouteSnapshot Publish(string geometry, long destination)
            {
                ARRouteBridge.Publish(points, "AStar", 10, RouteVisualKind.RouteWindow, 0, 0, placement,
                    routeGeometryFingerprint: geometry, destinationVersion: destination);
                return ARRouteBridge.Current;
            }

            var published = Publish("original route", trip);
            check(Publish("original route", trip).Version == published.Version,
                "equivalent local windows still retain the same version for one route and destination");
            check(!ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a published local window cannot drive cues until a completed draw supplies it");
            var drawn = new ARRouteRenderer.PresentedGuidanceSnapshot(published.Version, camera,
                frame.TrackingEpoch, frame.WorldFrame, frame.Anchor.ReferenceGeneration, 0, true, true,
                ARRouteRenderer.RouteLocatorDirection.None, 0, points, points.Length,
                (long)permissionVersion.GetValue(null)!);
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            check(ARRouteRenderer.TryGetPresentedGuidance(published, frame, out var current) &&
                current.FrameTimestamp == camera.FrameTimestamp && current.EnabledPointCount == points.Length,
                "cues can use the matching completed window and camera frame");
            expireDraw.Invoke(null, [generation.GraphicsGeneration, camera.AcquiredAtMonotonicMilliseconds + 100]);
            check(ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a short skipped conversion retains current completed guidance");
            expireDraw.Invoke(null, [generation.GraphicsGeneration, camera.AcquiredAtMonotonicMilliseconds + 751]);
            check(!ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a skipped draw invalidates guidance after the camera acquisition budget expires");
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            ARCameraSpatialController.SetRouteRenderingEnabled(false, "presentation interrupted");
            check(!ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a hard rendering hold removes the previous completed guidance immediately");
            ARCameraSpatialController.SetRouteRenderingEnabled(true, "presentation resumed");
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            check(!ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a draw still in flight from before suppression cannot restore cues when permission returns");
            drawn = drawn with { PermissionVersion = (long)permissionVersion.GetValue(null)! };
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            check(ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a completed draw admitted after resuming restores the cues");
            ARCameraSpatialController.SetRouteRecoveryRebasePending(true, "world placement requires revalidation");
            ARCameraSpatialController.SetRouteRecoveryRebasePending(false, "world placement recovered");
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            check(!ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _),
                "a draw from before an alignment rebase cannot restore cues after the rebase ends");
            drawn = drawn with { PermissionVersion = (long)permissionVersion.GetValue(null)! };
            completeDraw.Invoke(null, [drawn, camera, Environment.TickCount64]);
            var newRoute = Publish("different geographic route", trip);
            check(newRoute.Version > published.Version &&
                !ARRouteRenderer.TryGetPresentedGuidance(published, frame, out _) &&
                !ARRouteRenderer.TryGetPresentedGuidance(newRoute, frame, out _),
                "matching local shape and distance cannot reuse a presented window from another geographic route");
            var newTrip = Publish("different geographic route", trip + 1);
            check(newTrip.Version > newRoute.Version && newTrip.DestinationVersion != newRoute.DestinationVersion,
                "an identical route window for a different destination obtains distinct ownership");

            check(FloodSimulationProjection.TryProjectSegment(new(-4, 0, -2), new(4, 0, -2),
                    Vector3.Zero, Quaternion.Identity, frame.Projection, out var left, out var right) &&
                left.X < .01f && right.X > .99f &&
                !FloodSimulationProjection.TryProjectSegment(new(3, 0, -2), new(4, 0, -2),
                    Vector3.Zero, Quaternion.Identity, frame.Projection, out _, out _),
                "whole-segment clipping distinguishes a ribbon crossing the viewport from an off-screen ribbon");
        }
        finally
        {
            completeDraw.Invoke(null, [default(ARRouteRenderer.PresentedGuidanceSnapshot), camera, Environment.TickCount64]);
            ARRouteBridge.Clear();
            ARCameraPoseBridge.Clear();
            ARTrackingStateBridge.Clear();
            if (previousDestination.IsAvailable)
                NavigationDestinationBridge.Set(previousDestination.Name, previousDestination.Coordinate,
                    previousDestination.SafeZoneRadiusMeters);
            else NavigationDestinationBridge.Clear();
            if (previousAccepting) ARRenderGenerationBridge.Activate(previousGeneration);
            else ARRenderGenerationBridge.Invalidate();
        }
    }
}
