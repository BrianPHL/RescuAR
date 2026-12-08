using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Microsoft.Maui.Networking;
using NetTopologySuite.Geometries;
using Map = Mapsui.Map;
using Color = Mapsui.Styles.Color;

namespace RescuAR.MAUI.Services.Navigation;

/// <summary>Page-owned cartography only; navigation and Circle presence keep their existing owners.</summary>
public sealed class OfflineBasemapController
{
    private static readonly Lazy<Task<GeometryFeature[]>> CachedOfflineRoadFeatures = new(BuildOfflineRoadFeaturesAsync);

    private readonly OfflineMapLayerController detail;
    private readonly Action<string> status;
    private Map? activeMap;
    private TileLayer? online;
    private MemoryLayer? offlineRoads;
    private CancellationTokenSource? offlineRoadsCts;
    private bool suppressedForCustomOverlay;
    private string detailStatus = "Loading offline map…";
    private string lastPublishedStatus = string.Empty;

    public OfflineBasemapController(Action<string> status)
    {
        this.status = status;
        // Offline detail layers only run when offline. Only load heavy vector basic roads
        // when outside packaged Marikina raster detail or if packaged detail is unavailable.
        detail = new(message =>
        {
            detailStatus = message;
            if (activeMap is { } map && Connectivity.Current.NetworkAccess != NetworkAccess.Internet)
            {
                bool needsBasicVectorRoads = message.Contains("basic offline roads", StringComparison.OrdinalIgnoreCase);
                if (needsBasicVectorRoads)
                {
                    EnsureBasicOfflineRoadsLoaded(map);
                }
                else if (offlineRoads is not null && offlineRoads.Enabled)
                {
                    offlineRoads.Enabled = false;
                    map.Refresh();
                }
            }
            UpdateStatus();
        }, insertionIndex: 0);
    }

    public Task ActivateAsync(Map map)
    {
        // GPS and route redraws must not restart map preparation or replace the viewport.
        if (ReferenceEquals(activeMap, map))
        {
            UpdateConnectivity();
            return Task.CompletedTask;
        }

        Deactivate();
        activeMap = map;
        Connectivity.Current.ConnectivityChanged += ConnectivityChanged;

        // Attach the Default OSM TileLayer immediately (0 ms delay) — keep it enabled even offline
        // so BruTile serves 7-day disk-cached OpenStreetMap tiles seamlessly (same as Satellite mode),
        // while packaged Marikina offline tiles & vector context render underneath for uncached areas.
        online = MapBaseLayer.CreateOnlineLayer("Online basemap");
        bool isOnline = Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
        online.Enabled = !suppressedForCustomOverlay;
        map.Layers.Insert(0, online);
        map.Refresh();

        if (!isOnline)
        {
            EnsureOfflineFallbackActive(map);
        }

        UpdateStatus();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Allows a page-owned opaque overlay (e.g. Satellite imagery) to pause the default OSM tile layer
    /// so two full-screen raster tile pyramids never download and render simultaneously.
    /// </summary>
    public void SetSuppressedForCustomOverlay(bool suppressed)
    {
        if (suppressedForCustomOverlay == suppressed) return;
        suppressedForCustomOverlay = suppressed;
        UpdateConnectivity();
    }

    public bool HasViewportFeatures(Map map)
    {
        if (!ReferenceEquals(activeMap, map)) return false;
        var viewport = map.Navigator.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0 ||
            !double.IsFinite(viewport.Resolution) || viewport.Resolution <= 0) return false;

        var extent = viewport.ToExtent();
        return map.Layers.Any(layer => layer.Enabled &&
            viewport.Resolution >= layer.MinVisible && viewport.Resolution <= layer.MaxVisible &&
            (layer is TileLayer || ReferenceEquals(layer, offlineRoads)) &&
            layer.GetFeatures(extent, viewport.Resolution).Any());
    }

    public void Deactivate()
    {
        Connectivity.Current.ConnectivityChanged -= ConnectivityChanged;
        CancelOfflineRoadsLoad();
        detail.Deactivate();

        if (activeMap is { } map)
        {
            if (online is not null)
            {
                online.Enabled = false;
                map.Layers.Remove(online);
                online.Dispose();
                online = null;
            }
            if (offlineRoads is not null)
            {
                offlineRoads.Enabled = false;
                map.Layers.Remove(offlineRoads);
                offlineRoads.Dispose();
                offlineRoads = null;
            }
            map.Refresh();
        }
        else
        {
            online?.Dispose();
            online = null;
            offlineRoads?.Dispose();
            offlineRoads = null;
        }

        activeMap = null;
        lastPublishedStatus = string.Empty;
    }

    private void CancelOfflineRoadsLoad()
    {
        var cts = offlineRoadsCts;
        offlineRoadsCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void EnsureOfflineFallbackActive(Map map)
    {
        // Activate fast packaged Marikina raster tiles first — skip drawing 15,000+ vector roads
        // unless the user pans outside packaged detail or packaged detail is disabled/unavailable.
        _ = detail.ActivateAsync(map);
    }

    private void EnsureBasicOfflineRoadsLoaded(Map map)
    {
        if (offlineRoads is not null)
        {
            if (!offlineRoads.Enabled)
            {
                offlineRoads.Enabled = true;
                map.Refresh();
            }
            return;
        }
        _ = LoadOfflineRoadsAsync(map);
    }

    private async Task LoadOfflineRoadsAsync(Map map)
    {
        CancelOfflineRoadsLoad();
        var cts = new CancellationTokenSource();
        offlineRoadsCts = cts;
        var token = cts.Token;

        try
        {
            PublishStatus("Loading offline roads…");
            var features = await CachedOfflineRoadFeatures.Value.WaitAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(activeMap, map)) return;
                bool isOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet;

                offlineRoads = new MemoryLayer
                {
                    Name = "Offline basic roads",
                    Features = features,
                    Enabled = isOffline,
                    Style = new VectorStyle { Line = new Pen(Color.FromString("#94A3B8"), 1.5) },
                    Attribution = new() { Text = "© OpenStreetMap contributors", Url = "https://www.openstreetmap.org/copyright" }
                };
                map.Layers.Insert(0, offlineRoads);
                if (isOffline)
                {
                    map.Refresh();
                }
                UpdateStatus();
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!token.IsCancellationRequested && ReferenceEquals(activeMap, map))
                PublishStatus("Map unavailable · reopen to retry.");
        }
    }

    private static async Task<GeometryFeature[]> BuildOfflineRoadFeaturesAsync()
    {
        var roads = await CameraOfflineMapDataService.LoadAsync().ConfigureAwait(false);
        return await Task.Run(() => roads.Select(road => new GeometryFeature(new LineString(road.Select(coordinate =>
        {
            var (x, y) = Mapsui.Projections.SphericalMercator.FromLonLat(coordinate.Longitude, coordinate.Latitude);
            return new Coordinate(x, y);
        }).ToArray()))).ToArray()).ConfigureAwait(false);
    }

    private void ConnectivityChanged(object? sender, ConnectivityChangedEventArgs args) =>
        MainThread.BeginInvokeOnMainThread(UpdateConnectivity);

    private void UpdateConnectivity()
    {
        if (activeMap is not { } map || online is null) return;
        bool isOnline = Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

        // Keep Default OSM tile layer enabled even when offline (unless Satellite overlay is active)
        // so all 7-day disk-cached OpenStreetMap tiles remain visible offline.
        online.Enabled = !suppressedForCustomOverlay;

        if (isOnline)
        {
            // While online, disable heavy offline vector & packaged detail layers so SkiaSharp
            // never draws tens of thousands of hidden polygons behind opaque online/satellite tiles.
            if (offlineRoads is not null) offlineRoads.Enabled = false;
            CancelOfflineRoadsLoad();
            detail.Deactivate();
        }
        else
        {
            EnsureOfflineFallbackActive(map);
        }

        map.Refresh();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (activeMap is null) return;
        bool isOnline = Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
        PublishStatus(isOnline
            ? "Online map · offline roads and Marikina detail available."
            : detailStatus);
    }

    private void PublishStatus(string message)
    {
        if (string.Equals(lastPublishedStatus, message, StringComparison.Ordinal)) return;
        lastPublishedStatus = message;
        status(message);
    }
}
