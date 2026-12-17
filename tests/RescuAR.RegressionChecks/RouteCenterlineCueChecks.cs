using System.Text.Json;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;
using RescuAR.Navigation.Routing;

internal static class RouteCenterlineCueChecks
{
    private static GeoCoordinate Point(double eastMeters, double northMeters) =>
        new(northMeters / 111_195, eastMeters / 111_195);

    public static async Task RunAsync(Action<bool, string> check)
    {
        var points = new RoutePoint[]
        {
            new(Point(0, 0), 0),
            new(Point(10, 0), 10) { IncomingSegment = new(1, "street", WalkingLineKind.SharedRoad) },
            new(Point(10, 10), 20) { IncomingSegment = new(2, "side-street", WalkingLineKind.SharedRoad) },
            new(Point(10, 30), 40) { IncomingSegment = new(3, "sidewalk", WalkingLineKind.MappedWalkway) }
        };
        var aStar = new RouteResult(points, 40, "AStar", new("ASTAR"));
        check(RouteCenterlineCuePolicy.TryGetCue(aStar, 2, out var straight) &&
            straight.SegmentIndex == 0 && Math.Abs(straight.BearingDegrees - 90) < .1 && straight.AvailableMeters == 5,
            "centerline A*: a clear straight span uses the forward route bearing and a short cue range");
        check(RouteCenterlineCuePolicy.TryGetCue(aStar, 8, out var beforeTurn) &&
            beforeTurn.SegmentIndex == 0 && Math.Abs(beforeTurn.BearingDegrees - 90) < .1 &&
            beforeTurn.AvailableMeters == 2 &&
            RouteCenterlineCuePolicy.TryGetCue(aStar, 10, out var turn) &&
            turn.SegmentIndex == 1 && Math.Abs(turn.BearingDegrees) < .1 && turn.AvailableMeters == 5,
            "centerline A*: the cue does not cut a corner and takes the next route bearing at the vertex");
        check(RouteCenterlineCuePolicy.TryGetCue(aStar, 18, out var beforeSidewalk) &&
            beforeSidewalk.AvailableMeters == 2 &&
            !RouteCenterlineCuePolicy.TryGetCue(aStar, 20, out _) &&
            RouteWalkingLinePolicy.GetWalkableWindowMeters(aStar, 20, 5) == 5,
            "centerline A*: the hover range stops at a mapped sidewalk and yields to floor geometry");
        var overlap = new RoutePoint[]
        {
            points[0], points[1],
            new(Point(20, 0), 20) { IncomingSegment = new(2, "street", WalkingLineKind.SharedRoad) },
            new(Point(30, 0), 30)
        };
        var continued = new RouteResult(overlap, 30, "AStar", new("ASTAR"));
        check(RouteCenterlineCuePolicy.TryGetCue(continued, 9, out var smooth) &&
            smooth.AvailableMeters == 5 &&
            RouteCenterlineCuePolicy.TryGetCue(continued, 18, out var beforeUnknown) &&
            beforeUnknown.AvailableMeters == 2 &&
            !RouteCenterlineCuePolicy.TryGetCue(continued, 20, out _),
            "centerline A*: contiguous aligned evidence keeps the cue stable and unknown geometry bounds it");
        check(!RouteCenterlineCuePolicy.TryGetCue(aStar, -1, out _) &&
            !RouteCenterlineCuePolicy.TryGetCue(aStar, 40, out _) &&
            !RouteCenterlineCuePolicy.TryGetCue(aStar, double.NaN, out _),
            "centerline A*: past-end, pre-route and invalid progress never produce a cue");

        string version = "central-" + new string('a', 64);
        var street = new GeoJsonRoadFeature
        {
            Highway = "residential",
            OsmId = "verified-centerline",
            Coordinates = [points[0].Coordinate, points[1].Coordinate],
            OsmNodeIds = ["1001", "1002"],
            Tags = new Dictionary<string, string> { ["oneway:foot"] = "yes" }
        };
        var graph = new RoadGraphBuilder(new PedestrianRoadFilter()).Build([street], []);
        var index = new Lazy<Task<MldWalkingLineEvidence?>>(
            () => Task.FromResult<MldWalkingLineEvidence?>(new MldWalkingLineEvidence(version, graph)));
        using var annotations = JsonDocument.Parse("""{"legs":[{"annotation":{"nodes":[1001,1002]}}]}""");
        var mldPoints = new[] { points[0], points[1] with { IncomingSegment = null } };
        var mld = MakeMld(version, annotations.RootElement, mldPoints, index);
        check(!RouteCenterlineCuePolicy.TryGetCue(mld, 2, out _) && mld.HasPendingWalkingLineEvidence,
            "centerline MLD: tentative attribution leaves the cue off while the graph match is pending");
        bool hasFloor = await mld.WaitForWalkingLineEvidenceAsync();
        check(!hasFloor && mld.WalkingLineEvidenceStatus == RouteWalkingLineEvidenceStatus.NoMappedSegments &&
            RouteWalkingLinePolicy.GetWalkableWindowMeters(mld, 2, 5) == 0 &&
            RouteCenterlineCuePolicy.TryGetCue(mld, 2, out var mldCue) && mldCue == straight,
            "centerline MLD: verified directed street metadata yields the same cue as A* without enabling the floor");

        var unverified = MakeMld("legacy-regional-unverified", annotations.RootElement, mldPoints, index);
        await unverified.WaitForWalkingLineEvidenceAsync();
        check(unverified.WalkingLineEvidenceStatus == RouteWalkingLineEvidenceStatus.DatasetMismatch &&
            !RouteCenterlineCuePolicy.TryGetCue(unverified, 2, out _) &&
            !RouteCenterlineCuePolicy.TryGetCue(new RouteResult(points, 40, "MLD"), 2, out _),
            "centerline MLD: legacy responses and raw route metadata cannot borrow verified street eligibility");
        using var wrongNodes = JsonDocument.Parse("""{"legs":[{"annotation":{"nodes":[1002,1001]}}]}""");
        var wrong = MakeMld(version, wrongNodes.RootElement, mldPoints, index);
        await wrong.WaitForWalkingLineEvidenceAsync();
        check(wrong.WalkingLineEvidenceStatus == RouteWalkingLineEvidenceStatus.DirectedMatchUnavailable &&
            !RouteCenterlineCuePolicy.TryGetCue(wrong, 2, out _),
            "centerline MLD: reversed or unmatched source nodes supply no street cue");
    }

    private static RouteResult MakeMld(string version, JsonElement annotations, RoutePoint[] points,
        Lazy<Task<MldWalkingLineEvidence?>> index) =>
        new(points, points[^1].DistanceFromStartMeters, "MLD", new("MLD"))
        {
            DeferredWalkingLineEvidence = MldWalkingLineEvidence.DeferMatch(version, annotations,
                points.Select(point => point.Coordinate).ToArray(), points.Length, index)
        };
}
