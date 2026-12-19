using RescuAR.Navigation.Timing;
using RescuAR.Navigation.Progress;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Networking;
using RescuAR.App.Services.Evacuation;
using RescuAR.App.Services.Reports;
using RescuAR.MAUI.Services.Location;
using RescuAR.MAUI.Services.Navigation;
using RescuAR.Navigation.Data;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Hazards;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.State;

namespace RescuAR.App.Views.Camera;

public sealed class OriginSearchDisplayItem
{
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public GeoCoordinate Coordinate { get; set; }
    public bool IsOnlineResult { get; set; }
    public string SourceBadge => IsOnlineResult ? "Online" : "Offline";
    public Color SourceBadgeBackground => IsOnlineResult ? Color.FromArgb("#E8F1FB") : Color.FromArgb("#E5F3F0");
    public Color SourceBadgeTextColor => IsOnlineResult ? Color.FromArgb("#1D6FA5") : Color.FromArgb("#00747D");
}

public partial class CameraPage
{
    private sealed record Custom2DOrigin(string Name, string Subtitle, GeoCoordinate Coordinate);

    private readonly CameraMapViewportPolicy cameraMapViewport = new();
    private string? cameraMapRenderedGeometry;
    private long cameraMapRenderedTrip = -1;
    private RouteResult? cameraDirectionsRoute;
    private long cameraDirectionsTrip = -1;
    private bool cameraMapHasInitialFrame;
    private bool cameraOpenDirectionsWhenReady;
    private bool? cameraMapHadLocation;
    private bool cameraLocationPermissionDenied;
    private LocationReading? cameraMapLastMeasuredLocation;
    private bool? cameraOriginShowsAuto;

    // 2D-Map-only optional custom starting point (never used by AR Route).
    private Custom2DOrigin? _custom2DMapOrigin;
    private bool _activeRouteUsesCustom2DOrigin;
    private CancellationTokenSource? _originSearchDebounceCts;
    private readonly OsmGeocodingService _originGeocodingService = new();
    private static List<OriginSearchDisplayItem>? _cachedOfflineOriginPlaces;
    private static readonly object _offlineOriginPlacesSync = new();

    private GeoCoordinate? Get2DMapPlanningOriginCoordinate()
    {
        if (currentCameraModuleView == CameraModuleViewMode.Map2D && _custom2DMapOrigin is { } custom)
            return custom.Coordinate;
        return GetCameraMapReading()?.Coordinate;
    }

    private string Format2DMapDistanceTo(GeoCoordinate destination)
    {
        if (currentCameraModuleView == CameraModuleViewMode.Map2D && _custom2DMapOrigin is { } custom)
        {
            return CameraMapPresentationPolicy.CanProject(destination)
                ? $"~{custom.Coordinate.DistanceTo(destination):0} m from start"
                : "Distance unknown";
        }
        return CameraMapPresentationPolicy.DistanceTo(destination, GetCameraMapReading(), NavigationClock.UtcNow);
    }

    private void Update2DMapOriginCardUi()
    {
        if (mapFromLocationLabel is null) return;
        string? gpsLabel = GetCameraMapLocationMarker()?.Label;
        SetLabelText(mapFromLocationLabel, _custom2DMapOrigin?.Name ?? gpsLabel ??
            "Your current location (acquiring GPS…)");
        if (originAutomaticStatusLabel is not null)
            SetLabelText(originAutomaticStatusLabel, gpsLabel is not null
                ? $"Automatic · {gpsLabel}"
                : "Automatic GPS · Live turn-by-turn guidance");

        bool isAuto = _custom2DMapOrigin is null;
        if (cameraOriginShowsAuto == isAuto) return;
        cameraOriginShowsAuto = isAuto;
        if (mapFromModeLabel is not null)
            mapFromModeLabel.Text = isAuto ? "From · Automatic GPS" : "From · Custom start (2D preview)";
        if (mapFromIconBadge is not null)
            mapFromIconBadge.BackgroundColor = Color.FromArgb(isAuto ? "#E5F3F0" : "#E8F1FB");
        if (mapFromIconPath is not null)
            mapFromIconPath.Fill = new SolidColorBrush(Color.FromArgb(isAuto ? "#00747D" : "#1D6FA5"));
        if (originAutomaticCard is not null)
        {
            originAutomaticCard.Stroke = new SolidColorBrush(Color.FromArgb(isAuto ? "#00747D" : "#DFEAE7"));
            originAutomaticCard.StrokeThickness = isAuto ? 1.5 : 1;
        }
        if (originAutomaticActiveBadge is not null)
            originAutomaticActiveBadge.BackgroundColor = Color.FromArgb(isAuto ? "#00747D" : "#E5F3F0");
        if (originAutomaticBadgeLabel is not null)
        {
            originAutomaticBadgeLabel.Text = isAuto ? "Active" : "Use Auto";
            originAutomaticBadgeLabel.TextColor = Color.FromArgb(isAuto ? "#FFFFFF" : "#00747D");
        }
    }

    private void OnOpenOriginSearchOverlayClicked(object? sender, EventArgs e)
    {
        if (mapOriginSearchOverlay is null) return;
        Update2DMapOriginCardUi();
        mapOriginSearchOverlay.IsVisible = true;
        if (originModalSearchEntry is not null)
        {
            originModalSearchEntry.Text = string.Empty;
            originModalSearchEntry.Focus();
        }
        _ = RefreshOriginSearchResultsAsync(string.Empty, immediateOfflineOnly: true);
        _ = Refresh2DMapLocationAsync(requestCurrent: false);
    }

    private void OnCloseOriginSearchOverlayClicked(object? sender, EventArgs e)
    {
        CancelOriginSearchDebounce();
        if (mapOriginSearchOverlay is not null)
            mapOriginSearchOverlay.IsVisible = false;
    }

    private void OnClearOriginSearchClicked(object? sender, EventArgs e)
    {
        if (originModalSearchEntry is not null)
            originModalSearchEntry.Text = string.Empty;
        _ = RefreshOriginSearchResultsAsync(string.Empty, immediateOfflineOnly: true);
    }

    private void OnOriginModalSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _ = RefreshOriginSearchResultsAsync(e.NewTextValue ?? string.Empty, immediateOfflineOnly: false);
    }

    private void OnSelectAutomaticOriginClicked(object? sender, TappedEventArgs e)
    {
        CancelOriginSearchDebounce();
        _custom2DMapOrigin = null;
        _activeRouteUsesCustom2DOrigin = false;
        if (mapOriginSearchOverlay is not null)
            mapOriginSearchOverlay.IsVisible = false;

        Update2DMapOriginCardUi();
        Populate2DMapDestinationCenters();
        RefreshCameraMapLocationPin();
        if (CameraMapControl?.Map is { } map && GetCameraMapLocationMarker() is { } marker)
        {
            var (cx, cy) = Mapsui.Projections.SphericalMercator.FromLonLat(
                marker.Reading.Coordinate.Longitude,
                marker.Reading.Coordinate.Latitude);
            map.Navigator.CenterOnAndZoomTo(new Mapsui.MPoint(cx, cy), 6);
        }
        RefreshCameraMapNavigation();
        _ = Refresh2DMapLocationAsync(requestCurrent: true);
    }

    private void OnOriginSearchResultSelected(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not OriginSearchDisplayItem item || !item.Coordinate.IsValid) return;

        CancelOriginSearchDebounce();
        _custom2DMapOrigin = new Custom2DOrigin(item.Name, item.Subtitle, item.Coordinate);
        if (mapOriginSearchOverlay is not null)
            mapOriginSearchOverlay.IsVisible = false;

        Update2DMapOriginCardUi();
        Populate2DMapDestinationCenters();
        RefreshCameraMapLocationPin();
        if (CameraMapControl?.Map is { } map)
        {
            var (cx, cy) = Mapsui.Projections.SphericalMercator.FromLonLat(
                item.Coordinate.Longitude,
                item.Coordinate.Latitude);
            map.Navigator.CenterOnAndZoomTo(new Mapsui.MPoint(cx, cy), 4);
            map.Refresh();
            CameraMapControl.Refresh();
        }
        RefreshCameraMapNavigation();
    }

    private void CancelOriginSearchDebounce()
    {
        var cts = _originSearchDebounceCts;
        _originSearchDebounceCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private async Task<List<OriginSearchDisplayItem>> GetOfflineOriginPlacesAsync(CancellationToken ct)
    {
        lock (_offlineOriginPlacesSync)
        {
            if (_cachedOfflineOriginPlaces is not null)
                return _cachedOfflineOriginPlaces;
        }

        IReadOnlyList<GeoJsonRoadFeature> roads = Array.Empty<GeoJsonRoadFeature>();
        try
        {
            roads = await NavigationDataBootstrap.GetRoadFeaturesAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var shelters = EvacuationCenterRepository.GetEvacuationCenters();

        var built = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var items = new List<OriginSearchDisplayItem>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var shelter in shelters)
            {
                if (string.IsNullOrWhiteSpace(shelter.Name)) continue;
                var coord = new GeoCoordinate(shelter.Latitude, shelter.Longitude);
                if (!coord.IsValid) continue;
                string trimmed = shelter.Name.Trim();
                if (!seenNames.Add(trimmed)) continue;
                items.Add(new OriginSearchDisplayItem
                {
                    Name = trimmed,
                    Subtitle = "Evacuation center / landmark · Offline",
                    Coordinate = coord,
                    IsOnlineResult = false
                });
            }

            // Collect unique named streets from embedded offline road GeoJSON.
            var streetBest = new Dictionary<string, (GeoCoordinate Coord, int PointCount, string Highway)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var road in roads)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(road.Name) || road.Coordinates.Count == 0) continue;
                string streetName = road.Name.Trim();
                var mid = road.Coordinates[road.Coordinates.Count / 2];
                if (!mid.IsValid) continue;
                if (!streetBest.TryGetValue(streetName, out var existing) || road.Coordinates.Count > existing.PointCount)
                    streetBest[streetName] = (mid, road.Coordinates.Count, road.Highway ?? string.Empty);
            }

            foreach (var kvp in streetBest)
            {
                if (!seenNames.Add(kvp.Key)) continue;
                items.Add(new OriginSearchDisplayItem
                {
                    Name = kvp.Key,
                    Subtitle = "Street · Offline road map",
                    Coordinate = kvp.Value.Coord,
                    IsOnlineResult = false
                });
            }

            return items;
        }, ct);

        lock (_offlineOriginPlacesSync)
        {
            _cachedOfflineOriginPlaces ??= built;
            return _cachedOfflineOriginPlaces;
        }
    }

    private async Task RefreshOriginSearchResultsAsync(string rawQuery, bool immediateOfflineOnly)
    {
        CancelOriginSearchDebounce();
        var cts = new CancellationTokenSource();
        _originSearchDebounceCts = cts;
        var token = cts.Token;

        string query = (rawQuery ?? string.Empty).Trim();

        try
        {
            var offlinePlaces = await GetOfflineOriginPlacesAsync(token);
            if (token.IsCancellationRequested) return;

            var referenceCoord = GetCameraMapReading()?.Coordinate;

            List<OriginSearchDisplayItem> localMatches;
            if (string.IsNullOrWhiteSpace(query))
            {
                localMatches = offlinePlaces
                    .OrderBy(p => referenceCoord?.DistanceTo(p.Coordinate) ?? double.PositiveInfinity)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(25)
                    .ToList();
            }
            else
            {
                localMatches = offlinePlaces
                    .Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(p => referenceCoord?.DistanceTo(p.Coordinate) ?? double.PositiveInfinity)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(20)
                    .ToList();
            }

            bool canQueryOnline = !immediateOfflineOnly &&
                query.Length >= 3 &&
                Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

            Dispatcher.Dispatch(() =>
            {
                if (token.IsCancellationRequested || mapOriginSearchOverlay?.IsVisible != true) return;
                if (originSearchResultsView is not null)
                    originSearchResultsView.ItemsSource = localMatches;
                if (originSearchStatusLabel is not null)
                {
                    originSearchStatusLabel.Text = canQueryOnline
                        ? "Searching online…"
                        : (string.IsNullOrWhiteSpace(query)
                            ? $"{localMatches.Count} offline places"
                            : $"{localMatches.Count} offline match{(localMatches.Count == 1 ? "" : "es")}");
                }
                if (originSearchEmptyLabel is not null)
                {
                    originSearchEmptyLabel.Text = canQueryOnline
                        ? "Searching places online…"
                        : "No offline street or landmark matched. Connect to the internet to search more places.";
                }
            });

            if (!canQueryOnline) return;

            await Task.Delay(350, token);
            var onlineRaw = await _originGeocodingService.SearchLocationsAsync(query);
            if (token.IsCancellationRequested) return;

            var merged = new List<OriginSearchDisplayItem>();
            foreach (var r in onlineRaw)
            {
                var coord = new GeoCoordinate(r.Latitude, r.Longitude);
                if (!coord.IsValid) continue;
                string name = string.IsNullOrWhiteSpace(r.Name) ? r.DisplayName : r.Name;
                string subtitle = string.IsNullOrWhiteSpace(r.DisplayName) ? "OpenStreetMap location" : r.DisplayName;
                merged.Add(new OriginSearchDisplayItem
                {
                    Name = name,
                    Subtitle = subtitle,
                    Coordinate = coord,
                    IsOnlineResult = true
                });
            }

            foreach (var local in localMatches)
            {
                bool duplicate = merged.Any(m =>
                    m.Coordinate.DistanceTo(local.Coordinate) <= 80.0 &&
                    string.Equals(m.Name, local.Name, StringComparison.OrdinalIgnoreCase));
                if (!duplicate) merged.Add(local);
            }

            Dispatcher.Dispatch(() =>
            {
                if (token.IsCancellationRequested || mapOriginSearchOverlay?.IsVisible != true) return;
                if (originSearchResultsView is not null)
                    originSearchResultsView.ItemsSource = merged;
                if (originSearchStatusLabel is not null)
                    originSearchStatusLabel.Text = onlineRaw.Count > 0
                        ? $"{merged.Count} online + offline"
                        : $"{merged.Count} offline match{(merged.Count == 1 ? "" : "es")}";
                if (originSearchEmptyLabel is not null)
                    originSearchEmptyLabel.Text = "No places matched your search. Try a nearby street or barangay.";
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.Dispatch(() =>
            {
                if (originSearchStatusLabel is not null)
                    originSearchStatusLabel.Text = "Offline map places";
            });
        }
    }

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
#if ANDROID && RESCUAR_DIAGNOSTICS
        using var trace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.RefreshMap");
#endif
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

        if (!string.Equals(cameraMapRenderedGeometry, route?.GeometryFingerprint, StringComparison.Ordinal) ||
            cameraMapRenderedTrip != destination.Version)
            InitializeOrRefresh2DCameraMap();
        else
            RefreshCameraMapLocationPin();
        var reading = GetCameraMapReading();
        Update2DMapOriginCardUi();
        SetLabelText(mapSearchOrderLabel, cameraDirectoryRefreshing ? "Fetching shelters…"
            : $"{EvacuationDirectoryRuntime.Current.Current.Centers.Count} shelters · {(_custom2DMapOrigin is not null ? "nearest to start" : (reading is null ? "by name" : "nearest first"))}");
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
        SetLabelText(mapRouteDestinationNameLabel, _activeRouteUsesCustom2DOrigin && _custom2DMapOrigin is { } activeCustomOrigin
            ? $"From: {activeCustomOrigin.Name} → {destination.Name}"
            : $"To: {destination.Name}");
        string stepsButtonText = route is null ? "Retry" : "Steps";
        if (mapRouteStepsButton.Text != stepsButtonText) mapRouteStepsButton.Text = stepsButtonText;
        mapRouteStepsButton.IsEnabled = !routeRequestInProgress;
        string stats;
        if (route is null)
        {
            stats = safeZoneConfirmed ? "Arrival confirmed"
                : routeHazardNotice ?? routeStartupFailureMessage ?? "Calculating pedestrian route…";
            if (!safeZoneConfirmed && activeRoute is not null)
                stats += $"\n{GetRouteHazardCoverageDescription()}";
        }
        else if (_activeRouteUsesCustom2DOrigin)
        {
            string providerLabel = Is2DMapFallbackRoute(route)
                ? (route.Algorithm.Contains("Direct", StringComparison.OrdinalIgnoreCase) ? "2D preview (offline direct)" : "2D preview (offline)")
                : "2D preview";
            stats = $"{providerLabel} · {route.TotalDistanceMeters:F0} m · ~{Math.Max(1, Math.Round(route.TotalDistanceMeters / 80)):F0} min walk\n{GetRouteHazardCoverageDescription()}";
        }
        else
        {
            var progress = _routeProgressTracker.Current;
            double remaining = progress.HasProgress ? progress.RemainingMeters : route.TotalDistanceMeters;
            string providerLabel = Is2DMapFallbackRoute(route)
                ? (route.Algorithm.Contains("Direct", StringComparison.OrdinalIgnoreCase) ? "Offline 2D direct" : "Offline 2D map")
                : offlineRouteHandoff.ProviderLabel(route);
            stats = $"{providerLabel} · {remaining:F0} m · ~{Math.Max(1, Math.Round(remaining / 80)):F0} min walk\n{GetRouteHazardCoverageDescription()}";
            if (GetCameraMapLocationMarker() is { } marker)
                stats += $"\n{marker.Label}";
            if (routeHazardNotice is null &&
                (dynamicRerouteInProgress ? "Recalculating route…" : GetRerouteNotice(route, destination.Version)) is { } rerouteStatus)
                stats += $"\n{rerouteStatus}";
        }
        SetLabelText(mapRouteStatsLabel, stats);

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
        var destination = NavigationDestinationBridge.Current;
        if (TryShowArrivalCue(GetArrivalCard(destination, NavigationClock.UtcNow))) return;
        if (_activeRouteUsesCustom2DOrigin)
        {
            if (route is null || dynamicRerouteInProgress || emergencyAdvisoryVisible || safeZoneConfirmed)
            {
                SetTurnGuidanceVisible(false);
                return;
            }

            SetTurnGuidanceStyle(correctiveGuidance: false);
            SetGuidanceImage(turnDirectionIconLabel, "lucide_arrow_up_teal.png");
            SetLabelText(turnInstructionLabel, _custom2DMapOrigin is { } custom
                ? $"Route preview from {custom.Name}"
                : "2D route preview");
            SetLabelText(turnDistanceLabel, $"{route.TotalDistanceMeters:F0} m to {activeDestinationName} · Tap Steps for turns");
            SetTurnGuidanceVisible(true);
            return;
        }

        if (TryShowDestinationAccess(route)) return;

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
        SetTurnGuidanceStyle(correctiveGuidance: false);
        SetGuidanceImage(turnDirectionIconLabel, RouteDirectionsService.Icon(guidance.Instruction));
        string text = RouteDirectionsService.Text(guidance.Instruction);
        if (RouteDirectionsService.IsTurn(guidance.Instruction) && double.IsFinite(guidance.DistanceToTurnMeters))
            text += $" in {Math.Max(0, guidance.DistanceToTurnMeters):F0} m";
        SetLabelText(turnInstructionLabel, guidance.Instruction == PedestrianTurnGuidanceService.TurnInstruction.Arrive &&
            guidance.RemainingRouteMeters < .5 ? "Near the end of the mapped route" : text);
        SetLabelText(turnDistanceLabel, guidance.RemainingRouteMeters < .5
            ? "Check the entrance and your position"
            : $"{guidance.RemainingRouteMeters:F0} m remaining to {activeDestinationName}");
        SetTurnGuidanceVisible(true);
        LogFirstRouteStartupPresentation(destination.Version, route, maneuver: true);
        TrySpeakGuidanceCue(guidance, text);
    }

    private bool CanSpeakCurrentRoute() => pageIsVisible && !cameraMapWindowStopped &&
        !_activeRouteUsesCustom2DOrigin &&
        !dynamicRerouteInProgress && !emergencyAdvisoryVisible && !safeZoneConfirmed &&
        GetCameraMapRoute() is not null &&
        GetCameraMapReading() is not null &&
        HasCurrentGuidancePosition(_routeProgressTracker.Current, NavigationClock.UtcNow);

    private void CancelCameraInstructionSpeech()
    {
        _ttsCancellation?.Cancel();
        ResetVoiceGuidanceTracker();
    }

    private (double Latitude, double Longitude, double Accuracy, bool Current, Custom2DOrigin? Origin)
        lastCameraMapLocationPin;
    private static readonly (double X, double Y)[] accuracyCircleUnitOffsets = Enumerable.Range(0, 32)
        .Select(index => index * (2 * Math.PI / 32))
        .Select(angle => (Math.Cos(angle), Math.Sin(angle))).ToArray();
    private static readonly (Mapsui.Styles.VectorStyle Area, Mapsui.Styles.SymbolStyle Pin) currentGpsStyles =
        CreateGpsStyles(new Mapsui.Styles.Color(26, 115, 232));
    private static readonly (Mapsui.Styles.VectorStyle Area, Mapsui.Styles.SymbolStyle Pin) agedGpsStyles =
        CreateGpsStyles(new Mapsui.Styles.Color(110, 110, 110));

    private static (Mapsui.Styles.VectorStyle Area, Mapsui.Styles.SymbolStyle Pin) CreateGpsStyles(
        Mapsui.Styles.Color color) => (new Mapsui.Styles.VectorStyle
        {
            Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(color.R, color.G, color.B, 30)),
            Outline = new Mapsui.Styles.Pen(color, 1)
        }, new Mapsui.Styles.SymbolStyle
        {
            SymbolType = Mapsui.Styles.SymbolType.Ellipse,
            SymbolScale = 1.0,
            Fill = new Mapsui.Styles.Brush(color),
            Outline = new Mapsui.Styles.Pen(Mapsui.Styles.Color.White, 2)
        });

    private void RefreshCameraMapLocationPin(bool refreshGraphics = true)
    {
#if ANDROID && RESCUAR_DIAGNOSTICS
        using var trace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.RefreshMapLocationPin");
#endif
        if (CameraMapControl?.Map is not { } map) return;
        var marker = GetCameraMapLocationMarker();
        var customOrigin = _custom2DMapOrigin;

        var signature = marker is { } m
            ? (Math.Round(m.Reading.Coordinate.Latitude, 5), Math.Round(m.Reading.Coordinate.Longitude, 5),
                Math.Round(m.Reading.AccuracyMeters ?? 0), m.IsCurrent, customOrigin)
            : (0d, 0d, -1d, false, customOrigin);

        var layer = map.Layers.OfType<Mapsui.Layers.MemoryLayer>()
            .FirstOrDefault(item => item.Name == "Camera2DUserLocation");
        bool pinChanged = layer is null || signature != lastCameraMapLocationPin;
        if (!pinChanged && map.Layers.LastOrDefault() == layer) return;

        if (layer is not null && !pinChanged)
        {
            map.Layers.Remove(layer);
            map.Layers.Add(layer);
            if (refreshGraphics) map.RefreshGraphics();
            return;
        }

        if (layer is null)
        {
            layer = new Mapsui.Layers.MemoryLayer { Name = "Camera2DUserLocation" };
            map.Layers.Add(layer);
        }
        var features = new List<Mapsui.Nts.GeometryFeature>();
        if (marker is { } activeMarker)
        {
            var reading = activeMarker.Reading;
            var (x, y) = Mapsui.Projections.SphericalMercator.FromLonLat(reading.Coordinate.Longitude, reading.Coordinate.Latitude);
            var styles = activeMarker.IsCurrent ? currentGpsStyles : agedGpsStyles;
            // Web Mercator distances scale with latitude. Draw the reported
            // accuracy around the measured coordinate, never a road-snapped pin.
            double radius = reading.AccuracyMeters!.Value / Math.Cos(reading.Coordinate.Latitude * Math.PI / 180);
            if (radius > 0)
            {
                // Use the regular 32-segment circle used by the point buffer.
                // This avoids a topology operation every time the fix moves.
                var ring = new NetTopologySuite.Geometries.Coordinate[accuracyCircleUnitOffsets.Length + 1];
                for (int index = 0; index < accuracyCircleUnitOffsets.Length; index++)
                {
                    var offset = accuracyCircleUnitOffsets[index];
                    ring[index] = new(x + radius * offset.X, y + radius * offset.Y);
                }
                ring[^1] = new(ring[0]);
                var uncertainty = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Polygon(
                    new NetTopologySuite.Geometries.LinearRing(ring)));
                uncertainty.Styles.Add(styles.Area);
                features.Add(uncertainty);
            }
            var feature = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Point(x, y));
            feature.Styles.Add(styles.Pin);
            features.Add(feature);
        }
        if (customOrigin is { } activeCustomOrigin && CameraMapPresentationPolicy.CanProject(activeCustomOrigin.Coordinate))
        {
            var (sx, sy) = Mapsui.Projections.SphericalMercator.FromLonLat(
                activeCustomOrigin.Coordinate.Longitude,
                activeCustomOrigin.Coordinate.Latitude);
            var startFeature = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Point(sx, sy));
            startFeature.Styles.Add(new Mapsui.Styles.SymbolStyle
            {
                SymbolType = Mapsui.Styles.SymbolType.Ellipse,
                SymbolScale = 1.25,
                Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(0, 116, 125)), // RescuAR Teal #00747D
                Outline = new Mapsui.Styles.Pen(Mapsui.Styles.Color.White, 2.5)
            });
            startFeature.Styles.Add(new Mapsui.Styles.LabelStyle
            {
                Text = $"Start: {activeCustomOrigin.Name}",
                ForeColor = new Mapsui.Styles.Color(23, 54, 61),
                BackColor = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(255, 255, 255, 235)),
                Font = new Mapsui.Styles.Font { FontFamily = "Arial", Size = 9.5, Bold = true },
                Offset = new Mapsui.Styles.Offset(0, -18),
                HorizontalAlignment = Mapsui.Styles.LabelStyle.HorizontalAlignmentEnum.Center
            });
            features.Add(startFeature);
        }
        layer.Features = features;
        lastCameraMapLocationPin = signature;
        // A route redraw appends layers; keep the user's marker above them.
        if (map.Layers.LastOrDefault() != layer)
        {
            map.Layers.Remove(layer);
            map.Layers.Add(layer);
        }
        layer.DataHasChanged();
        if (refreshGraphics) map.RefreshGraphics();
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
