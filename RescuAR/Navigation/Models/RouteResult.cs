using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RescuAR.Navigation.Models;

/// <summary>
/// Common routing result consumed by later map-to-AR conversion.
///
/// Both MLD and A* should eventually return this same model.
/// </summary>
public sealed class RouteResult
{
    public IReadOnlyList<RoutePoint> Points { get; }

    public double TotalDistanceMeters { get; }

    public string Algorithm { get; }
    public string GeometryFingerprint { get; }
    public RouteProvenance Provenance { get; }
    internal Lazy<Task<RouteSegmentSource?[]?>>? DeferredWalkingLineEvidence { get; init; }

    public bool HasPendingWalkingLineEvidence =>
        DeferredWalkingLineEvidence is { } evidence && (!evidence.IsValueCreated || !evidence.Value.IsCompleted);

    /// <summary>Prepares the route's optional ground-placement evidence without changing its geometry or progress.</summary>
    public async Task<bool> WaitForWalkingLineEvidenceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DeferredWalkingLineEvidence is { } evidence &&
            (await evidence.Value.WaitAsync(cancellationToken).ConfigureAwait(false))?.Length == Points.Count;
    }

    internal IReadOnlyList<RouteSegmentSource?>? GetResolvedWalkingLineEvidence()
    {
        if (DeferredWalkingLineEvidence is not { IsValueCreated: true } evidence ||
            !evidence.Value.IsCompletedSuccessfully)
            return null;
        var matches = evidence.Value.Result;
        return matches?.Length == Points.Count ? matches : null;
    }

    public RouteResult(
        IReadOnlyList<RoutePoint> points,
        double totalDistanceMeters,
        string algorithm,
        RouteProvenance? provenance = null)
    {
        Points =
            points ??
            throw new ArgumentNullException(
                nameof(points));

        TotalDistanceMeters =
            totalDistanceMeters;

        Algorithm =
            algorithm ??
            string.Empty;
        Provenance = provenance ?? RouteProvenance.Unreported;
        var geometry = new StringBuilder();
        foreach (var point in Points)
            geometry.Append(point.Coordinate.Latitude.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(point.Coordinate.Longitude.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                .Append(point.DistanceFromStartMeters.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        GeometryFingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(geometry.ToString()))).ToLowerInvariant();
    }
}
