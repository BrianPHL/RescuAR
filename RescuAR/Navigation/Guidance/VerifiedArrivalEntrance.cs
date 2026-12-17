using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.Progress;

namespace RescuAR.Navigation.Guidance;

/// <summary>A reviewed pedestrian approach associated with a facility and exact routing dataset.</summary>
public sealed record VerifiedArrivalEntrance(string FacilityId, string DatasetId,
    GeoCoordinate Entrance, GeoCoordinate ApproachStart, double ClearHalfWidthMeters)
{
    private const double MetersPerDegree = Math.PI * 6371008.8 / 180.0;
    private const double MaximumRouteEndGapMeters = 4;

    public double ApproachLengthMeters => Entrance.DistanceTo(ApproachStart);

    public bool IsValid => !string.IsNullOrWhiteSpace(FacilityId) && !string.IsNullOrWhiteSpace(DatasetId) &&
        DatasetId is not ("unreported" or "uninitialized") && Entrance.IsValid && ApproachStart.IsValid &&
        Entrance != default && ApproachStart != default && ApproachLengthMeters is >= 12 and <= 35 &&
        ClearHalfWidthMeters is >= 3 and <= 8;

    public bool MatchesRoute(RouteResult route)
    {
        if (route.Provenance.Provider is not ("ASTAR" or "MLD") || route.Provenance.DatasetId != DatasetId ||
            route.Points.Count < 2 || !route.Points[^1].Coordinate.IsValid ||
            Entrance.DistanceTo(route.Points[^1].Coordinate) > MaximumRouteEndGapMeters) return false;

        // Check the final approach along the accepted polyline, including the
        // direction of travel, so a loop or route on a parallel street cannot
        // qualify just because its last point is close to the gate.
        const double sampleIntervalMeters = 3;
        const double terminalApproachMeters = 12;
        double end = route.Points[^1].DistanceFromStartMeters;
        double nextAlong = double.NegativeInfinity;
        for (double offset = 0; offset <= terminalApproachMeters; offset += sampleIntervalMeters)
        {
            if (!RouteDisplayProgressPolicy.TryAtDistance(route, end - offset, out var point)) return false;
            var (along, lateral) = Project(point.RoadCoordinate);
            if (!double.IsFinite(along) || !double.IsFinite(lateral) || along < -MaximumRouteEndGapMeters ||
                along > ApproachLengthMeters + MaximumRouteEndGapMeters || lateral > ClearHalfWidthMeters ||
                along < nextAlong + (offset == 0 ? 0 : 1)) return false;
            nextAlong = along;
        }

        return nextAlong >= 7;
    }

    internal (double AlongMeters, double LateralMeters) Project(GeoCoordinate point)
    {
        double longitudeScale = MetersPerDegree * Math.Cos(Entrance.Latitude * Math.PI / 180);
        double startX = Math.IEEERemainder(ApproachStart.Longitude - Entrance.Longitude, 360) * longitudeScale;
        double startY = (ApproachStart.Latitude - Entrance.Latitude) * MetersPerDegree;
        double pointX = Math.IEEERemainder(point.Longitude - Entrance.Longitude, 360) * longitudeScale;
        double pointY = (point.Latitude - Entrance.Latitude) * MetersPerDegree;
        double length = Math.Sqrt(startX * startX + startY * startY);
        return ((pointX * startX + pointY * startY) / length,
            Math.Abs(pointX * startY - pointY * startX) / length);
    }
}

public sealed class VerifiedArrivalEntranceCatalog
{
    private readonly Dictionary<(string Facility, string Dataset), VerifiedArrivalEntrance> entries;
    public static VerifiedArrivalEntranceCatalog Empty { get; } = new(new());

    private VerifiedArrivalEntranceCatalog(Dictionary<(string, string), VerifiedArrivalEntrance> entries) =>
        this.entries = entries;

    public VerifiedArrivalEntrance? Find(string? facilityId, string datasetId) =>
        facilityId is null ? null : entries.GetValueOrDefault((facilityId, datasetId));

    /// <summary>Loads the reviewed package asset. Invalid or ambiguous input fails closed.</summary>
    public static VerifiedArrivalEntranceCatalog Read(Stream stream)
    {
        try
        {
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.GetProperty("schemaVersion").GetInt32() != 1) return Empty;
            var verified = new Dictionary<(string, string), VerifiedArrivalEntrance>();
            foreach (var row in root.GetProperty("entrances").EnumerateArray())
            {
                var entrance = new VerifiedArrivalEntrance(row.GetProperty("facilityId").GetString() ?? string.Empty,
                    row.GetProperty("datasetId").GetString() ?? string.Empty,
                    ReadCoordinate(row.GetProperty("entrance")), ReadCoordinate(row.GetProperty("approachStart")),
                    row.GetProperty("clearHalfWidthMeters").GetDouble());
                if (!entrance.IsValid || string.IsNullOrWhiteSpace(row.GetProperty("verificationReference").GetString()) ||
                    !verified.TryAdd((entrance.FacilityId, entrance.DatasetId), entrance)) return Empty;
            }
            return new(verified);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or IOException)
        {
            return Empty;
        }
    }

    private static GeoCoordinate ReadCoordinate(JsonElement node) => new(
        node.GetProperty("latitude").GetDouble(), node.GetProperty("longitude").GetDouble());
}
