using RescuAR.Navigation.Timing;
using RescuAR.Navigation.Progress;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Networking;
using RescuAR.App.Services.Evacuation;
using RescuAR.MAUI.Services.Location;
using RescuAR.MAUI.Services.Navigation;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Hazards;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.State;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private readonly CameraMapViewportPolicy cameraMapViewport = new();
    private RouteResult? cameraMapRenderedRoute;
    private long cameraMapRenderedTrip = -1;
    private RouteResult? cameraDirectionsRoute;
    private long cameraDirectionsTrip = -1;
    private bool cameraMapHasInitialFrame;
    private bool cameraOpenDirectionsWhenReady;
    private bool? cameraMapHadLocation;
    private bool cameraLocationPermissionDenied;
    private LocationReading? cameraMapLastMeasuredLocation;

    private CameraMapPresentationPolicy.LocationMarker? GetCameraMapLocationMarker()
    {
        lock (routeProgressFusionSync)
        {
            var now = NavigationClock.UtcNow;
            if (CameraMapPresentationPolicy.GetLocationMarker(latestRouteStartupReading, now) is { } latest &&
                (cameraMapLastMeasuredLocation is null || latest.Reading.ObservationTime > cameraMapLastMeasuredLocation.ObservationTime))
                cameraMapLastMeasuredLocation = latest.Reading;
            return CameraMapPresentationPolicy.GetLocationMarker(cameraMapLastMeasuredLocation, now);
        }
    }

    private LocationReading? GetCameraMapReading()
    {
        lock (routeProgressFusionSync)
            return CameraMapPresentationPolicy.CanShowCurrent(latestRouteStartupReading,
                NavigationClock.UtcNow, positionObservationHeld) ? latestRouteStartupReading : null;
    }

    private RouteResult? GetCameraMapRoute()
    {
        var destination = NavigationDestinationBridge.Current;
        lock (routeProgressFusionSync)
            return CameraMapPresentationPolicy.ForTrip(activeRoute, activeDestinationVersion,
                destination.Version, destination.IsAvailable && !safeZoneConfirmed && !routeHazardBlocksGuidance);
    }

    // Both views consume the accepted geographic trip. AR alignment never
    // becomes a prerequisite for drawing the map or advancing GPS progress.
    private void RefreshCameraMapNavigation()
    {
        if (!pageIsVisible || cameraMapWindowStopped) return;
        if (Dispatcher.IsDispatchRequired) { Dispatcher.Dispatch(RefreshCameraMapNavigation); return; }
        var destination = NavigationDestinationBridge.Current;
        var route = GetCameraMapRoute();
        if (routeDirectionsSheet.IsVisible &&
            (!ReferenceEquals(cameraDirectionsRoute, route) || cameraDirectionsTrip != destination.Version))
        {
            cameraDirectionsRoute = route;
            cameraDirectionsTrip = destination.Version;
            PopulateRouteDirectionsSheet();
        }
        if (!CanSpeakCurrentRoute()) CancelCameraInstructionSpeech();
        if (currentCameraModuleView != CameraModuleViewMode.Map2D) return;

        if (!ReferenceEquals(cameraMapRenderedRoute, route) || cameraMapRenderedTrip != destination.Version)
        {
            cameraMapRenderedRoute = route;
            cameraMapRenderedTrip = destination.Version;
            InitializeOrRefresh2DCameraMap();
        }
        RefreshCameraMapLocationPin();
        var reading = GetCameraMapReading();
        mapFromLocationLabel.FormattedText = null;
        mapFromLocationLabel.Text = GetCameraMapLocationMarker()?.Label ?? "Waiting for accurate GPS";
        mapSearchOrderLabel.Text = cameraDirectoryRefreshing ? "Fetching shelters…"
            : $"{EvacuationDirectoryRuntime.Current.Current.Centers.Count} shelters · {(reading is null ? "by name" : "nearest first")}";
        if (cameraMapHadLocation != (reading is not null))
        {
            cameraMapHadLocation = reading is not null;
            if (mapCenterSearchOverlay.IsVisible) PopulateCenterSearchResults(centerModalSearchEntry.Text);
            Populate2DMapDestinationCenters();
        }

        bool navigating = destination.IsAvailable && !safeZoneConfirmed;
        mapRouteSearchCard.IsVisible = !navigating && !safeZoneConfirmed;
        mapRouteSummaryPanel.IsVisible = navigating;
        routeCalculatingOverlay.IsVisible = navigating && route is null && routeRequestInProgress && !routeStartupGpsRetryPending;
        endNavigationButton.IsVisible = navigating;
        startRoutingButton.IsVisible = !destination.IsAvailable && _selectedShelterFor2DMap is not null && !safeZoneConfirmed;
        exploreSafeZonesButton.IsVisible = !destination.IsAvailable && _selectedShelterFor2DMap is null && !safeZoneConfirmed;
        mapRouteDestinationNameLabel.Text = $"To: {destination.Name}";
        mapRouteStepsButton.Text = route is null ? "Retry" : "Steps";
        mapRouteStepsButton.IsEnabled = !routeRequestInProgress;
        if (route is null)
            mapRouteStatsLabel.Text = safeZoneConfirmed ? "Arrival confirmed"
                : routeHazardNotice ?? routeStartupFailureMessage ?? "Calculating pedestrian route…";
        else
        {
            var progress = _routeProgressTracker.Current;
            double remaining = progress.HasProgress ? progress.RemainingMeters : route.TotalDistanceMeters;
            var hazardUpdated = _hazardReroutingService.LastRemoteRefreshSuccessUtc;
            string hazardStatus = hazardUpdated is not { } at ? "Hazard data unavailable"
                : Connectivity.Current.NetworkAccess == NetworkAccess.Internet && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(15)
                    ? $"Known hazards updated {at.ToLocalTime():HH:mm}" : $"Saved hazards · {at.ToLocalTime():MMM d, HH:mm}";
            string providerLabel = Is2DMapFallbackRoute(route)
                ? (route.Algorithm.Contains("Direct", StringComparison.OrdinalIgnoreCase) ? "Offline 2D direct" : "Offline 2D map")
                : offlineRouteHandoff.ProviderLabel(route);
            mapRouteStatsLabel.Text = $"{providerLabel} · {remaining:F0} m · ~{Math.Max(1, Math.Round(remaining / 80)):F0} min walk\n{hazardStatus}";
            if (GetCameraMapLocationMarker() is { } marker)
                mapRouteStatsLabel.Text += $"\n{marker.Label}";
        }

        RefreshCameraMapTurnGuidance(route);
        if (cameraOpenDirectionsWhenReady && route is not null)
        {
            cameraOpenDirectionsWhenReady = false;
            OpenRouteDirectionsSheet();
        }
        if (!destination.IsAvailable && !cameraLocationPermissionDenied &&
            NavigationClock.UtcNow - cameraMapLastLocationAttempt >= TimeSpan.FromSeconds(5))
            _ = Refresh2DMapLocationAsync(requestCurrent: false);
    }

    private void RefreshCameraMapTurnGuidance(RouteResult? route)
    {
        var progress = _routeProgressTracker.Current;
        bool held = !HasCurrentGuidancePosition(progress, NavigationClock.UtcNow);
        var guidance = route is null ? PedestrianTurnGuidanceService.TurnGuidanceSnapshot.Unavailable
            : CameraMapPresentationPolicy.Guidance(route, progress, held);
        if (!guidance.IsAvailable || dynamicRerouteInProgress || emergencyAdvisoryVisible ||
            safeZoneConfirmed)
        {
            SetTurnGuidanceVisible(false);
            return;
        }
        turnDirectionIconLabel.Source = RouteDirectionsService.Icon(guidance.Instruction);
        string text = RouteDirectionsService.Text(guidance.Instruction);
        if (RouteDirectionsService.IsTurn(guidance.Instruction) && double.IsFinite(guidance.DistanceToTurnMeters))
            text += $" in {Math.Max(0, guidance.DistanceToTurnMeters):F0} m";
        turnInstructionLabel.Text = text;
        turnDistanceLabel.Text = $"{guidance.RemainingRouteMeters:F0} m remaining to {activeDestinationName}";
        SetTurnGuidanceVisible(true);
        TrySpeakGuidanceCue(guidance, text);
    }

    private bool CanSpeakCurrentRoute() => pageIsVisible && !cameraMapWindowStopped &&
        !dynamicRerouteInProgress && !emergencyAdvisoryVisible && !safeZoneConfirmed &&
        GetCameraMapRoute() is not null &&
        GetCameraMapReading() is not null &&
        HasCurrentGuidancePosition(_routeProgressTracker.Current, NavigationClock.UtcNow);

    private void CancelCameraInstructionSpeech()
    {
        _ttsCancellation?.Cancel();
        ResetVoiceGuidanceTracker();
    }

    private void RefreshCameraMapLocationPin()
    {
        if (CameraMapControl?.Map is not { } map) return;
        var layer = map.Layers.OfType<Mapsui.Layers.MemoryLayer>()
            .FirstOrDefault(item => item.Name == "Camera2DUserLocation");
        if (layer is null)
        {
            layer = new Mapsui.Layers.MemoryLayer { Name = "Camera2DUserLocation" };
            map.Layers.Add(layer);
        }
        var features = new List<Mapsui.Nts.GeometryFeature>();
        if (GetCameraMapLocationMarker() is { } marker)
        {
            var reading = marker.Reading;
            var (x, y) = Mapsui.Projections.SphericalMercator.FromLonLat(reading.Coordinate.Longitude, reading.Coordinate.Latitude);
            var color = marker.IsCurrent ? new Mapsui.Styles.Color(26, 115, 232) : new Mapsui.Styles.Color(110, 110, 110);
            // Web Mercator distances scale with latitude. Draw the reported
            // accuracy around the measured coordinate, never a road-snapped pin.
            double radius = reading.AccuracyMeters!.Value / Math.Cos(reading.Coordinate.Latitude * Math.PI / 180);
            if (radius > 0)
            {
                var uncertainty = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Point(x, y).Buffer(radius));
                uncertainty.Styles.Add(new Mapsui.Styles.VectorStyle
                {
                    Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(color.R, color.G, color.B, 30)),
                    Outline = new Mapsui.Styles.Pen(color, 1)
                });
                features.Add(uncertainty);
            }
            var feature = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Point(x, y));
            feature.Styles.Add(new Mapsui.Styles.SymbolStyle
            {
                SymbolType = Mapsui.Styles.SymbolType.Ellipse,
                SymbolScale = 1.0,
                Fill = new Mapsui.Styles.Brush(color),
                Outline = new Mapsui.Styles.Pen(Mapsui.Styles.Color.White, 2)
            });
            features.Add(feature);
        }
        layer.Features = features;
        // A route redraw appends layers; keep the user's marker above them.
        if (map.Layers.LastOrDefault() != layer)
        {
            map.Layers.Remove(layer);
            map.Layers.Add(layer);
        }
        layer.DataHasChanged();
        map.RefreshGraphics();
    }

    private static RoadGraph? cached2DGraphRef;
    private static Dictionary<int, List<(int NeighborId, double Cost)>>? cached2DUndirectedAdj;
    private static readonly object cached2DGraphSync = new();

    private static bool Is2DMapFallbackRoute(RouteResult? route) =>
        route?.Algorithm.StartsWith("2D Map Offline", StringComparison.OrdinalIgnoreCase) == true;

    private static Dictionary<int, List<(int NeighborId, double Cost)>> GetOrBuild2DUndirectedAdjacency(RoadGraph graph)
    {
        lock (cached2DGraphSync)
        {
            if (ReferenceEquals(cached2DGraphRef, graph) && cached2DUndirectedAdj is not null)
                return cached2DUndirectedAdj;

            var adj = new Dictionary<int, List<(int NeighborId, double Cost)>>(graph.Nodes.Count);
            foreach (int nodeId in graph.Nodes.Keys)
                adj[nodeId] = new List<(int, double)>();

            var seenUndirected = new HashSet<(int, int)>();
            foreach (var edge in graph.Edges)
            {
                int a = edge.From.Id;
                int b = edge.To.Id;
                int min = Math.Min(a, b);
                int max = Math.Max(a, b);
                if (!seenUndirected.Add((min, max))) continue;
                double weight = Math.Max(0.1, edge.LengthMeters);
                adj[a].Add((b, weight));
                adj[b].Add((a, weight));
            }

            cached2DGraphRef = graph;
            cached2DUndirectedAdj = adj;
            return adj;
        }
    }

    /// <summary>
    /// 2D-Map-only resilient offline pedestrian route resolver.
    /// Never publishes to ARRouteBridge and leaves the AR path/engine untouched.
    /// 1) Relaxes snap distance (up to 400 m) and uses undirected walkable streets on the embedded RoadGraph.
    /// 2) Bridges small OSM gate/private-access disconnections (up to 200 m) between road components.
    /// 3) Falls back to a hazard-checked direct walking path when outside embedded GeoJSON bounds.
    /// </summary>
    private async Task<RouteResult?> TryBuild2DMapOfflineRouteAsync(
        GeoCoordinate origin,
        GeoCoordinate destination,
        IReadOnlyList<RouteHazard> hazards,
        CancellationToken cancellationToken)
    {
        if (!origin.IsValid || !destination.IsValid) return null;
        if (hazards.Count > 0 && RouteHazardGeometry.IsDestinationExcluded(destination, hazards))
            return null;

        RoadGraph? graph = null;
        try
        {
            graph = await GetArrivalGraphSafelyAsync().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Proceed to direct fallback if embedded graph failed to load.
        }

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasHazards = hazards.Count > 0;

            bool SegmentSafe(GeoCoordinate a, GeoCoordinate b) =>
                !hasHazards ||
                a.DistanceTo(b) <= 0.05 ||
                RouteHazardGeometry.IsSegmentSafeFromOrigin(a, b, origin, hazards);

            if (graph is not null && graph.Nodes.Count > 0)
            {
                const double maxSnapMeters = 400.0;
                var startCandidates = new List<(RoadNode Node, double Dist)>();
                var endCandidates = new List<(RoadNode Node, double Dist)>();

                foreach (var node in graph.Nodes.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double dStart = origin.DistanceTo(node.Coordinate);
                    if (dStart <= maxSnapMeters && SegmentSafe(origin, node.Coordinate))
                        startCandidates.Add((node, dStart));

                    double dEnd = destination.DistanceTo(node.Coordinate);
                    if (dEnd <= maxSnapMeters && SegmentSafe(node.Coordinate, destination))
                        endCandidates.Add((node, dEnd));
                }

                startCandidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                endCandidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));

                var starts = startCandidates.Take(8).ToList();
                var ends = endCandidates.Take(8).ToList();

                if (starts.Count > 0 && ends.Count > 0)
                {
                    var adj = GetOrBuild2DUndirectedAdjacency(graph);
                    var targetPenalty = new Dictionary<int, double>();
                    foreach (var (node, dist) in ends)
                        targetPenalty[node.Id] = dist;

                    // Tier 1: Undirected hazard-aware A* on embedded RoadGraph
                    var open = new PriorityQueue<int, double>();
                    var gScore = new Dictionary<int, double>();
                    var cameFrom = new Dictionary<int, int>();
                    var closed = new HashSet<int>();

                    foreach (var (node, dist) in starts)
                    {
                        gScore[node.Id] = dist;
                        open.Enqueue(node.Id, dist + node.Coordinate.DistanceTo(destination));
                    }

                    int? reachedTargetId = null;
                    double bestScore = double.PositiveInfinity;
                    const int maxExpansions = 15000;
                    int expansions = 0;

                    while (open.TryDequeue(out int currentId, out double fScore))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (fScore >= bestScore) break;
                        if (!closed.Add(currentId)) continue;
                        if (++expansions > maxExpansions) break;

                        double currentG = gScore[currentId];
                        if (targetPenalty.TryGetValue(currentId, out double endDist))
                        {
                            double total = currentG + endDist;
                            if (total < bestScore)
                            {
                                bestScore = total;
                                reachedTargetId = currentId;
                            }
                        }

                        var currentNode = graph.Nodes[currentId];
                        foreach (var (neighborId, edgeLen) in adj[currentId])
                        {
                            if (closed.Contains(neighborId)) continue;
                            var neighborNode = graph.Nodes[neighborId];
                            if (!SegmentSafe(currentNode.Coordinate, neighborNode.Coordinate)) continue;

                            double tentative = currentG + edgeLen;
                            if (!gScore.TryGetValue(neighborId, out double old) || tentative < old)
                            {
                                gScore[neighborId] = tentative;
                                cameFrom[neighborId] = currentId;
                                open.Enqueue(neighborId, tentative + neighborNode.Coordinate.DistanceTo(destination));
                            }
                        }
                    }

                    if (reachedTargetId is int targetId)
                    {
                        var coords = Reconstruct2DNodePath(graph, cameFrom, targetId);
                        return Build2DRouteResult(origin, coords, destination, "2D Map Offline (A*)");
                    }

                    // Tier 2: Bridge small OSM gate/barrier component gaps (up to 200 m)
                    var destOpen = new PriorityQueue<int, double>();
                    var destG = new Dictionary<int, double>();
                    var destCameFrom = new Dictionary<int, int>();
                    var destClosed = new HashSet<int>();

                    foreach (var (node, dist) in ends)
                    {
                        destG[node.Id] = dist;
                        destOpen.Enqueue(node.Id, dist + node.Coordinate.DistanceTo(origin));
                    }

                    int destExpansions = 0;
                    while (destOpen.TryDequeue(out int currentId, out _))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!destClosed.Add(currentId)) continue;
                        if (++destExpansions > 800) break;

                        double currentG = destG[currentId];
                        var currentNode = graph.Nodes[currentId];
                        foreach (var (neighborId, edgeLen) in adj[currentId])
                        {
                            if (destClosed.Contains(neighborId)) continue;
                            var neighborNode = graph.Nodes[neighborId];
                            if (!SegmentSafe(currentNode.Coordinate, neighborNode.Coordinate)) continue;

                            double tentative = currentG + edgeLen;
                            if (!destG.TryGetValue(neighborId, out double old) || tentative < old)
                            {
                                destG[neighborId] = tentative;
                                destCameFrom[neighborId] = currentId;
                                destOpen.Enqueue(neighborId, tentative + neighborNode.Coordinate.DistanceTo(origin));
                            }
                        }
                    }

                    int? bestOriginBridge = null;
                    int? bestDestBridge = null;
                    double bestBridgeTotal = double.PositiveInfinity;
                    const double maxBridgeMeters = 200.0;

                    // Keep closest origin-reachable nodes to destination to bridge quickly
                    var closestOriginNodes = closed
                        .OrderBy(id => graph.Nodes[id].Coordinate.DistanceTo(destination))
                        .Take(120)
                        .ToList();

                    foreach (int uId in closestOriginNodes)
                    {
                        var uCoord = graph.Nodes[uId].Coordinate;
                        double uCost = gScore[uId];
                        foreach (int vId in destClosed)
                        {
                            var vCoord = graph.Nodes[vId].Coordinate;
                            double gap = uCoord.DistanceTo(vCoord);
                            if (gap > maxBridgeMeters) continue;

                            double total = uCost + gap * 2.5 + destG[vId];
                            if (total < bestBridgeTotal && SegmentSafe(uCoord, vCoord))
                            {
                                bestBridgeTotal = total;
                                bestOriginBridge = uId;
                                bestDestBridge = vId;
                            }
                        }
                    }

                    if (bestOriginBridge is int bridgeU && bestDestBridge is int bridgeV)
                    {
                        var firstHalf = Reconstruct2DNodePath(graph, cameFrom, bridgeU);
                        var secondHalf = Reconstruct2DNodePath(graph, destCameFrom, bridgeV);
                        secondHalf.Reverse();
                        firstHalf.AddRange(secondHalf);
                        return Build2DRouteResult(origin, firstHalf, destination, "2D Map Offline (A*)");
                    }
                }
            }

            // Tier 3: Direct hazard-safe walking guidance when completely outside mapped offline GeoJSON
            if (SegmentSafe(origin, destination))
            {
                double totalDist = origin.DistanceTo(destination);
                int steps = Math.Clamp((int)Math.Ceiling(totalDist / 40.0), 2, 60);
                var directCoords = new List<GeoCoordinate>(steps + 1);
                for (int i = 0; i <= steps; i++)
                {
                    double t = (double)i / steps;
                    directCoords.Add(new GeoCoordinate(
                        origin.Latitude + (destination.Latitude - origin.Latitude) * t,
                        origin.Longitude + (destination.Longitude - origin.Longitude) * t));
                }
                return Build2DRouteResult(origin, directCoords, destination, "2D Map Offline (Direct)");
            }

            return null;
        }, cancellationToken);
    }

    private static List<GeoCoordinate> Reconstruct2DNodePath(
        RoadGraph graph,
        Dictionary<int, int> cameFrom,
        int endNodeId)
    {
        var coords = new List<GeoCoordinate>();
        int current = endNodeId;
        var guard = new HashSet<int>();
        while (guard.Add(current) && graph.Nodes.TryGetValue(current, out var node))
        {
            coords.Add(node.Coordinate);
            if (!cameFrom.TryGetValue(current, out int parent)) break;
            current = parent;
        }
        coords.Reverse();
        return coords;
    }

    private static RouteResult? Build2DRouteResult(
        GeoCoordinate origin,
        List<GeoCoordinate> roadCoordinates,
        GeoCoordinate destination,
        string algorithm)
    {
        var all = new List<GeoCoordinate>(roadCoordinates.Count + 2) { origin };
        all.AddRange(roadCoordinates);
        all.Add(destination);

        var points = new List<RoutePoint>(all.Count);
        double distance = 0.0;
        foreach (var coord in all)
        {
            if (!coord.IsValid) continue;
            if (points.Count > 0)
            {
                double seg = points[^1].Coordinate.DistanceTo(coord);
                if (seg <= 0.5) continue;
                distance += seg;
            }
            points.Add(new RoutePoint(coord, distance));
        }

        if (points.Count < 2) return null;
        return new RouteResult(
            points,
            distance,
            algorithm,
            new RouteProvenance("ASTAR", NavigationDataBootstrap.DatasetId,
                RequestedCoordinates: new[] { origin, destination },
                SnappedWaypoints: new[] { points[0].Coordinate, points[^1].Coordinate }));
    }
}
