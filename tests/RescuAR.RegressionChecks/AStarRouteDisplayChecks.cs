using RescuAR.AR;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Projection;
using RescuAR.Navigation.Routing;

internal static class AStarRouteDisplayChecks
{
    private static GeoCoordinate C(double east, double north = 0) => new(
        14.64 + north / 6371008.8 * 180 / Math.PI,
        121.095 + east / (6371008.8 * Math.Cos(14.64 * Math.PI / 180)) * 180 / Math.PI);

    public static async Task RunAsync(Action<bool, string> check)
    {
        var graph = new RoadGraphBuilder().Build(new[] { new GeoJsonRoadFeature {
            OsmId = "accuracy-street", Highway = "footway", Coordinates = new[] { C(0), C(120) } } });
        var router = new AStarRoutingService(graph, "astar-accuracy-fixture");
        var route = await router.FindRouteAsync(C(0), C(120));
        check(route is { Points.Count: 2, Provenance.Provider: "ASTAR" },
            "A* accuracy: the production offline router supplies the sparse straight-street route");
        string geometry = route!.GeometryFingerprint;
        var generation = new ARRenderGenerationToken(2700, 2701, 2702);
        var previous = ARRenderGenerationBridge.Current;
        bool accepting = ARRenderGenerationBridge.IsAcceptingFrames;
        ARRenderGenerationBridge.Activate(generation);
        try
        {
            foreach (double yaw in new[] { 0d, 37d, -78d })
            {
                var at = DateTimeOffset.UtcNow.AddSeconds(-3);
                RouteBacktrackingPolicy.TrackedMotion M(double east = 0)
                {
                    var offset = MapToArCoordinates.Rotate(east, 0, yaw);
                    return new((float)offset.X, (float)offset.Z, yaw, generation.SessionGeneration, 1, 2, 0);
                }
                var tracker = new RouteProgressTracker();
                tracker.SetRoute(route);
                var registration = new RouteDisplayProgressPolicy();
                var seed = tracker.Update(C(10, 3), 8);
                registration.ObserveGps(route, seed, at);
                registration.ObserveRegistration(route, seed, at, at, M());

                // A plausible GPS wobble can be accepted geographically while
                // stationary motion keeps trip progress held. The old A* display
                // selected this raw match, despite its retained world reference.
                var noisyGps = tracker.Update(C(17, 3), 8);
                var held = tracker.ApplyFusionCorrection(seed.CommittedProgressMeters, noisyGps, "GPS_PDR_HoldStationary");
                registration.ObserveGps(route, held, at.AddSeconds(2));
                registration.ObserveRegistration(route, held, at.AddSeconds(2), at.AddSeconds(2), M());
                var progress = tracker.Current;
                check(registration.TryGetObservedPosition(route, at.AddSeconds(3), out var raw) &&
                    Math.Abs(raw.ProgressMeters - 17) < .02,
                    $"A* accuracy/{yaw}: fixture reproduces raw GPS moving seven metres without tracked walking");
                check(AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(), out var stationary) &&
                    Math.Abs(stationary.ProgressMeters - 10) < .02,
                    $"A* accuracy/{yaw}: stationary GPS noise cannot slide the registered visual window");
                check(AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(5), out var walking) &&
                    Math.Abs(walking.ProgressMeters - 15) < .02 &&
                    Math.Abs(walking.AlignmentCoordinate.DistanceTo(walking.RoadCoordinate) - 3) < .02,
                    $"A* accuracy/{yaw}: five metres of tracked walking advances the display five metres and preserves lateral road offset");
                check(tracker.Current == progress && held.GpsCoordinate == noisyGps.GpsCoordinate &&
                    route.GeometryFingerprint == geometry,
                    $"A* accuracy/{yaw}: display correction cannot change GPS observations, navigation progress, arrival evidence or map geometry");

                check(!AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), null, out _) &&
                    !AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(5) with { TrackingEpoch = 3 }, out _) &&
                    !AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(5) with { WorldFrame = 1 }, out _) &&
                    !AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(5) with { YawDegrees = yaw + 2 }, out _),
                    $"A* accuracy/{yaw}: missing tracking and changed frame or heading cannot fall back to raw GPS placement");
                check(!AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(11), M(5), out _) &&
                    !AStarRouteDisplayPolicy.TryGetDisplayPosition(new(route.Points, route.TotalDistanceMeters, "AStar"),
                        registration, at.AddSeconds(3), M(5), out _) &&
                    !AStarRouteDisplayPolicy.TryGetDisplayPosition(route, registration, at.AddSeconds(3), M(90), out _),
                    $"A* accuracy/{yaw}: expired support, another route and a camera jump reject the display");

                registration.TryGetRegisteredReference(route, walking.RoadCoordinate, at.AddSeconds(3), M(5), out var reference);
                var placement = new ARRoutePlacement(generation, 1, 1, Environment.TickCount64,
                    0, 0, M(5).X, M(5).Z, at.AddSeconds(2), "ASTAR_ACCURACY", yaw, TrackingEpoch: 2);
                double window = AStarRouteDisplayPolicy.LimitWindow(route, 40);
                check(new MLDARIntegrationService(router).PublishProgressWindow(route, walking.ProgressMeters,
                    walking.RoadCoordinate, yaw, 0, 0, window, sourceSegmentIndex: walking.SegmentIndex,
                    placement: placement, registeredReference: reference),
                    $"A* accuracy/{yaw}: the registered short window publishes through the production AR projector");
                var drawn = ARRouteBridge.Current;
                var first = drawn.Points[0]; var last = drawn.Points[^1];
                double length = Math.Sqrt(Math.Pow(last.X - first.X, 2) + Math.Pow(last.Z - first.Z, 2));
                check(Math.Abs(length - 7.5) < .02 &&
                    Math.Abs(first.X + placement.AnchorX - reference.WorldX) < .01 &&
                    Math.Abs(first.Z + placement.AnchorZ - reference.WorldZ) < .01,
                    $"A* accuracy/{yaw}: nearby geometry retains its registered origin and metre scale");
            }

            check(AStarRouteDisplayPolicy.LimitWindow(route, 40) == 7.5 &&
                AStarRouteDisplayPolicy.LimitWindow(route, 3) == 3,
                "A* accuracy: local look-ahead is bounded without extending a shorter hazard-safe prefix");
            double headingError = 5 * Math.PI / 180;
            check(AStarRouteDisplayPolicy.LimitWindow(route, 40) * Math.Sin(headingError) < .66 &&
                40 * Math.Sin(headingError) > 3.48,
                "A* accuracy: a five-degree heading error spans under 0.66m over the new horizon instead of over 3.48m");
            var mld = new RouteResult(route.Points, route.TotalDistanceMeters, "MLD (Railway OSRM)", new RouteProvenance("MLD"));
            check(!AStarRouteDisplayPolicy.AppliesTo(mld) && AStarRouteDisplayPolicy.LimitWindow(mld, 40) == 40 &&
                !AStarRouteDisplayPolicy.TryGetDisplayPosition(mld, new(), DateTimeOffset.UtcNow, null, out _),
                "MLD lock: A* display policy cannot alter MLD's window or position path");
            await CheckWalkingLineAsync(check);
            await CheckDestinationAccessAsync(check);
        }
        finally
        {
            ARRouteBridge.Clear();
            if (accepting) ARRenderGenerationBridge.Activate(previous);
            else ARRenderGenerationBridge.Invalidate();
        }
    }

    private static async Task CheckDestinationAccessAsync(Action<bool, string> check)
    {
        var graph = new RoadGraphBuilder().Build(new[] { new GeoJsonRoadFeature
        {
            OsmId = "shared-road-near-destination",
            Highway = "residential",
            Coordinates = [C(0), C(100)]
        } });
        var destination = C(100, 22);
        var route = (await new AStarRoutingService(graph).FindRouteAsync(C(0), destination))!;
        var now = DateTimeOffset.UnixEpoch;
        var reading = C(100, 1.5);
        check(route.Points.Count == 2 &&
            AStarDestinationAccessPolicy.GetUnmappedGapMeters(route, destination) is double gap && Math.Abs(gap - 22) < .01 &&
            route.Points[^1].Coordinate.DistanceTo(C(100)) < .01 &&
            RouteWalkingLinePolicy.GetWalkableWindowMeters(route, 0, 7.5) == 0,
            "A* destination access: a 22m gap on a shared road never gains a connector or floor ribbon");
        check(AStarDestinationAccessPolicy.ShouldShow(route, destination, .17, reading, 1.5, now, now, false) &&
            !UserArrivalConfirmationPolicy.CanOffer(reading, destination, 1.5, now, now),
            "A* destination access: a route endpoint presents missing access while preserving actual arrival eligibility");
        check(AStarDestinationAccessPolicy.ShouldShow(route, destination, 0, C(100, 12), 2, now, now, false) &&
            !AStarDestinationAccessPolicy.ShouldShow(route, destination, 0, C(81), 1.5, now, now, false),
            "A* destination access: the notice stays useful while looking for an entrance and clears after walking away");
        check(!AStarDestinationAccessPolicy.ShouldShow(route, destination, 7, reading, 1.5, now, now, false) &&
            !AStarDestinationAccessPolicy.ShouldShow(route, destination, 0, reading, 1.5, now, now.AddSeconds(6), false) &&
            !AStarDestinationAccessPolicy.ShouldShow(route, destination, 0, reading, 1.5, now, now, true),
            "A* destination access: a distant route, stale fix or held position cannot claim the endpoint is nearby");
        var mld = new RouteResult(route.Points, route.TotalDistanceMeters, "MLD", new RouteProvenance("MLD"));
        check(AStarDestinationAccessPolicy.GetUnmappedGapMeters(route, C(100, 2)) is null &&
            AStarDestinationAccessPolicy.GetUnmappedGapMeters(mld, destination) is null,
            "A* destination access: a close snap and an MLD route do not enter the A* access fallback");

        var recovery = new NavigationRecoveryPolicy().Evaluate(1, NavigationBlockers.WalkingLine, 0);
        check(recovery.RecommendMap && recovery.DominantBlocker == NavigationBlockers.WalkingLine &&
            recovery.Message.Contains("Mapped walking line unavailable", StringComparison.Ordinal),
            "A* walking line: a shared-road block identifies missing map geometry immediately");
    }

    private static async Task CheckWalkingLineAsync(Action<bool, string> check)
    {
        static GeoJsonRoadFeature Way(string id, string highway, double start, double end,
            IReadOnlyDictionary<string, string>? tags = null) => new()
        {
            OsmId = id,
            Highway = highway,
            Coordinates = [C(start), C(end)],
            Tags = tags ?? new Dictionary<string, string>()
        };

        var graph = new RoadGraphBuilder().Build(new[]
        {
            Way("sidewalk", "footway", 0, 80, new Dictionary<string, string> { ["footway"] = "sidewalk" }),
            Way("zebra", "footway", 80, 85, new Dictionary<string, string> { ["footway"] = "crossing", ["crossing"] = "marked" }),
            Way("centerline", "residential", 85, 165, new Dictionary<string, string> { ["sidewalk"] = "both" }),
            Way("unmarked", "footway", 165, 173, new Dictionary<string, string> { ["footway"] = "crossing", ["crossing"] = "unmarked" }),
            Way("conditional", "footway", 173, 180, new Dictionary<string, string> { ["foot:conditional"] = "no @ (sunset-sunrise)" }),
            Way("path", "pedestrian", 180, 285)
        });
        var router = new AStarRoutingService(graph, "walking-line-fixture");
        var route = (await router.FindRouteAsync(C(12), C(277)))!;
        var reverse = (await router.FindRouteAsync(C(277), C(12)))!;
        var sameEdge = (await router.FindRouteAsync(C(64), C(12)))!;
        var byWay = route.Points.Skip(1).Select(p => p.IncomingSegment!.Value).ToArray();
        check(byWay.Select(p => p.WalkingLine).SequenceEqual(new[]
            {
                WalkingLineKind.MappedWalkway, WalkingLineKind.MarkedCrossing,
                WalkingLineKind.SharedRoad, WalkingLineKind.Unknown, WalkingLineKind.Unknown,
                WalkingLineKind.MappedWalkway
            }) && byWay.Select(p => p.WayId).SequenceEqual(new[] { "sidewalk", "zebra", "centerline", "unmarked", "conditional", "path" }),
            "A* walking line: route provenance follows each directed graph segment, including marked and ambiguous crossings");
        check(reverse.Points[^1].IncomingSegment is { WayId: "sidewalk" } reverseEdge &&
            sameEdge.Points[1].IncomingSegment == reverseEdge && reverseEdge.DirectedEdgeId != byWay[0].DirectedEdgeId,
            "A* walking line: reverse partial and same-segment routes use the actual directed source");

        var publisher = new MLDARIntegrationService(router);
        bool Publish(RouteResult candidate, double progress, double horizon) =>
            RouteDisplayProgressPolicy.TryAtDistance(candidate, progress, out var display) &&
            publisher.PublishProgressWindow(candidate, progress, display.RoadCoordinate, 0, 0, 0,
                horizon, clearRouteOnFailure: false, sourceSegmentIndex: display.SegmentIndex);
        double crossingEnd = route.Points[2].DistanceFromStartMeters;
        double clippedStart = crossingEnd - 7;
        check(Publish(route, clippedStart, 20) && ARRouteBridge.Current.Points[^1].DistanceFromWindowStartMeters <= 7.001 &&
            Math.Abs(ARRouteBridge.Current.Points[^1].DistanceFromWindowStartMeters - 7) < 0.01,
            "A* walking line: a qualified crossing is included, then the floor ribbon clips at the shared-road boundary");
        check(Publish(route, clippedStart, 2) && Math.Abs(ARRouteBridge.Current.Points[^1].DistanceFromWindowStartMeters - 2) < .01,
            "A* walking line: walking qualification cannot extend a shorter requested hazard prefix");
        check(!Publish(route, crossingEnd, 7.5) && !ARRouteBridge.Current.IsAvailable &&
            !RouteWalkingLinePolicy.CanRetainWalkingWindow(route, crossingEnd, clippedStart, 7),
            "A* walking line: exact entry into a shared road clears the previous bridge even when ordinary publication would retain it");

        double walkwayRestart = route.Points[^2].DistanceFromStartMeters;
        check(Publish(route, walkwayRestart, 7.5) &&
            !RouteWalkingLinePolicy.CanRetainWalkingWindow(route, clippedStart, walkwayRestart, 7.5),
            "A* walking line: a later mapped walkway may publish without retaining a window across the unsupported gap");
        var unknown = new RouteResult(route.Points.Select(p => p with { IncomingSegment = null }).ToArray(),
            route.TotalDistanceMeters, route.Algorithm, route.Provenance);
        check(unknown.GeometryFingerprint == route.GeometryFingerprint && !Publish(unknown, walkwayRestart, 7.5) &&
            !ARRouteBridge.Current.IsAvailable,
            "A* walking line: identical coordinates without segment evidence cannot reuse a previously qualified floor ribbon");
        var mld = new RouteResult(unknown.Points, route.TotalDistanceMeters, "MLD (Railway OSRM)", new RouteProvenance("MLD"));
        check(!Publish(mld, crossingEnd, 7.5) && !ARRouteBridge.Current.IsAvailable &&
            mld.GeometryFingerprint == route.GeometryFingerprint &&
            RouteDisplayProgressPolicy.TryAtDistance(mld, crossingEnd, out var mldGeographic) &&
            mldGeographic.ProgressMeters == crossingEnd,
            "MLD display: unclassified geometry is withheld from AR while preserving geographic route progress");
    }
}
