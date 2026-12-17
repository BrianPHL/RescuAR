using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Models;

namespace RescuAR.Navigation.Routing;

/// <summary>Matches OSRM route annotations against the same validated pedestrian graph.</summary>
public sealed class MldWalkingLineEvidence
{
    // OSRM GeoJSON is rounded to six decimal places. Use this tolerance only
    // to validate geometry of an already identified edge.
    private const double CoordinateToleranceMeters = 0.25;
    private readonly string datasetId;
    private readonly Dictionary<(ulong From, ulong To), RoadEdge?> edges = new();

    public MldWalkingLineEvidence(string datasetId, RoadGraph graph)
    {
        this.datasetId = datasetId;
        foreach (var edge in graph.Edges)
        {
            var key = (edge.From.SourceOsmId, edge.To.SourceOsmId);
            if (key.Item1 == 0 || key.Item2 == 0) continue;
            // The node annotation cannot distinguish parallel ways sharing IDs.
            if (!edges.TryAdd(key, edge))
                edges[key] = null;
        }
    }

    public RouteSegmentSource?[]? Match(string? version, JsonElement route, IReadOnlyList<GeoCoordinate> coordinates)
    {
        if (version != datasetId || !datasetId.StartsWith("central-", StringComparison.Ordinal) ||
            ReadAnnotatedNodes(route, coordinates.Count) is not { } legs)
            return null;
        return Match(legs, coordinates, includeCenterlines: false, out _);
    }

    private static ulong[][]? ReadAnnotatedNodes(JsonElement route, int coordinateCount)
    {
        if (coordinateCount < 2 || route.ValueKind != JsonValueKind.Object ||
            !route.TryGetProperty("legs", out var legs) || legs.ValueKind != JsonValueKind.Array ||
            legs.GetArrayLength() >= coordinateCount)
            return null;
        var result = new ulong[legs.GetArrayLength()][];
        int edgeCount = 0;
        int legIndex = 0;
        foreach (var leg in legs.EnumerateArray())
        {
            if (leg.ValueKind != JsonValueKind.Object || !leg.TryGetProperty("annotation", out var annotation) ||
                annotation.ValueKind != JsonValueKind.Object || !annotation.TryGetProperty("nodes", out var nodes) ||
                nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() < 2 ||
                nodes.GetArrayLength() - 1 >= coordinateCount - edgeCount)
                return null;

            var nodeIds = new ulong[nodes.GetArrayLength()];
            int nodeIndex = 0;
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Number || !node.TryGetUInt64(out ulong id) || id == 0)
                    return null;
                nodeIds[nodeIndex++] = id;
            }
            result[legIndex++] = nodeIds;
            edgeCount += nodeIds.Length - 1;
        }
        return edgeCount == coordinateCount - 1 ? result : null;
    }

    internal static Lazy<Task<ResolvedWalkingLineEvidence>>? DeferMatch(string version, JsonElement route,
        IReadOnlyList<GeoCoordinate> rawCoordinates, int pointCount, Lazy<Task<MldWalkingLineEvidence?>> index)
    {
        if (ReadAnnotatedNodes(route, rawCoordinates.Count) is not { } legs) return null;
        return new Lazy<Task<ResolvedWalkingLineEvidence>>(() => Task.Run<ResolvedWalkingLineEvidence>(async () =>
        {
            try
            {
                var evidence = await index.Value.ConfigureAwait(false);
                if (evidence is null) return new(RouteWalkingLineEvidenceStatus.LocalBundleUnavailable);
                if (version != evidence.datasetId || !evidence.datasetId.StartsWith("central-", StringComparison.Ordinal))
                    return new(RouteWalkingLineEvidenceStatus.DatasetMismatch);

                var rawMatches = evidence.Match(legs, rawCoordinates, includeCenterlines: true, out bool identified);
                var matches = new RouteSegmentSource?[pointCount];
                int pointIndex = 1;
                bool foundFloor = false;
                bool foundCenterline = false;
                for (int rawIndex = 1; rawIndex < rawCoordinates.Count; rawIndex++)
                {
                    if (rawCoordinates[rawIndex] == rawCoordinates[rawIndex - 1]) continue;
                    if (pointIndex >= pointCount) return new(RouteWalkingLineEvidenceStatus.InvalidNodeAnnotations);
                    var source = rawMatches[rawIndex];
                    matches[pointIndex++] = source;
                    foundFloor |= source?.WalkingLine is WalkingLineKind.MappedWalkway or WalkingLineKind.MarkedCrossing;
                    foundCenterline |= source?.WalkingLine is WalkingLineKind.SharedRoad;
                }
                if (pointIndex != pointCount) return new(RouteWalkingLineEvidenceStatus.InvalidNodeAnnotations);
                if (foundFloor) return new(RouteWalkingLineEvidenceStatus.Matched, matches);
                return new(identified ? RouteWalkingLineEvidenceStatus.NoMappedSegments
                    : RouteWalkingLineEvidenceStatus.DirectedMatchUnavailable, foundCenterline ? matches : null);
            }
            catch (Exception failure)
            {
                // Evidence is optional for geographic routing. Keep this
                // route unqualified if its embedded index or matching fails.
                AndroidLog.Warn("RescuAR-MLD", "Unable to verify walking-line evidence: " + failure.GetType().Name);
                return new(RouteWalkingLineEvidenceStatus.LocalBundleUnavailable);
            }
        }));
    }

    private RouteSegmentSource?[] Match(ulong[][] legs, IReadOnlyList<GeoCoordinate> coordinates,
        bool includeCenterlines, out bool identified)
    {
        // The unsimplified OSRM overview joins leg geometries at their snapped
        // waypoints. Each leg's annotated first/last nodes bracket its snaps.
        var matches = new RouteSegmentSource?[coordinates.Count];
        identified = false;
        int index = 0;
        RoadEdge? previous = null;
        foreach (var nodes in legs)
        {
            for (int i = 1; i < nodes.Length; i++)
            {
                GeoCoordinate start = coordinates[index], end = coordinates[++index];
                if (start == end) continue;
                RoadEdge? edge = FindMatchingEdge(nodes[i - 1], nodes[i], start, end);
                if (edge is not null && (previous is null || previous.To == edge.From || i == 1 && previous == edge))
                {
                    identified = true;
                    var kind = EvacuationRoutingPolicy.ClassifyWalkingLine(edge);
                    if (kind is WalkingLineKind.MappedWalkway or WalkingLineKind.MarkedCrossing ||
                        includeCenterlines && kind == WalkingLineKind.SharedRoad)
                        matches[index] = new(edge.Id, edge.OsmId, kind);
                }
                previous = edge;
            }
        }
        return matches;
    }

    private RoadEdge? FindMatchingEdge(ulong from, ulong to, GeoCoordinate start, GeoCoordinate end)
    {
        if (!edges.TryGetValue((from, to), out var edge) || edge is null) return null;
        GeoCoordinate a = edge.From.Coordinate, b = edge.To.Coordinate;
        double startFraction = Project(a, b, start, out double startError);
        double endFraction = Project(a, b, end, out double endError);
        return startError <= CoordinateToleranceMeters && endError <= CoordinateToleranceMeters &&
            endFraction > startFraction ? edge : null;
    }

    private static double Project(GeoCoordinate a, GeoCoordinate b, GeoCoordinate point, out double error)
    {
        double longitudeScale = Math.Cos(a.Latitude * Math.PI / 180);
        double ax = (b.Longitude - a.Longitude) * longitudeScale, ay = b.Latitude - a.Latitude;
        double px = (point.Longitude - a.Longitude) * longitudeScale, py = point.Latitude - a.Latitude;
        double fraction = Math.Clamp((px * ax + py * ay) / (ax * ax + ay * ay), 0, 1);
        var projected = new GeoCoordinate(a.Latitude + (b.Latitude - a.Latitude) * fraction,
            a.Longitude + (b.Longitude - a.Longitude) * fraction);
        error = projected.DistanceTo(point);
        return fraction;
    }
}
