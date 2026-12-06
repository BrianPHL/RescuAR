namespace RescuAR.Navigation.Models;

/// <summary>
/// Canonical point in a route returned by any routing algorithm.
/// </summary>
public sealed record RoutePoint(
    GeoCoordinate Coordinate,
    double DistanceFromStartMeters)
{
    public RouteSegmentSource? IncomingSegment { get; init; }
}

public readonly record struct RouteSegmentSource(int DirectedEdgeId, string? WayId, WalkingLineKind WalkingLine);

public enum WalkingLineKind
{
    Unknown,
    SharedRoad,
    MappedWalkway,
    MarkedCrossing
}
