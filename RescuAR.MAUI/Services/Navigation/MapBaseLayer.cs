using BruTile;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using Mapsui.Tiling.Layers;
using Microsoft.Maui.Networking;
using RescuAR.MAUI.Services.Settings;

namespace RescuAR.MAUI.Services.Navigation;

public static class MapBaseLayer
{
    // Keep a stable, truthful application identifier; do not use a library default or an unconfirmed contact address.
    public const string UserAgent = "RescuAR-Mobile/1.0 (Marikina Emergency System)";

    private static readonly HttpClient SharedTileHttpClient = CreateSharedHttpClient();

    private static readonly Lazy<ITileSource> OsmSource = new(() => CreateSource(
        "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
        "OpenStreetMap",
        "openstreetmap",
        "png",
        new Attribution("© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright")));

    private static readonly Lazy<ITileSource> SatelliteImagerySource = new(() => CreateSource(
        "https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
        "EsriWorldImagery",
        "esri-world-imagery",
        "jpg",
        new Attribution("© Esri, Maxar, Earthstar Geographics", "https://www.esri.com")));

    private static readonly Lazy<ITileSource> SatelliteRoadsSource = new(() => CreateSource(
        "https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Transportation/MapServer/tile/{z}/{y}/{x}",
        "EsriWorldTransportation",
        "esri-world-transportation",
        "png",
        new Attribution("© Esri", "https://www.esri.com")));

    private static readonly Lazy<ITileSource> SatellitePlacesSource = new(() => CreateSource(
        "https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Boundaries_and_Places/MapServer/tile/{z}/{y}/{x}",
        "EsriWorldBoundariesAndPlaces",
        "esri-world-places",
        "png",
        new Attribution("© Esri", "https://www.esri.com")));

    private static HttpClient CreateSharedHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        return client;
    }

    private static ITileSource CreateSource(
        string urlFormatter,
        string sourceName,
        string cacheSubfolder,
        string format,
        Attribution attribution)
    {
        var cacheRoot = new DerivedMapCache(FileSystem.CacheDirectory).Root;
        var cache = new FileCache(Path.Combine(cacheRoot, cacheSubfolder), format, TimeSpan.FromDays(7));
        return new OfflineAwareTileSource(urlFormatter, sourceName, cache, attribution);
    }

    public static TileLayer CreateOnlineLayer(string name) =>
        new(OsmSource.Value) { Name = name };

    public static TileLayer CreateSatelliteImageryLayer(string name) =>
        new(SatelliteImagerySource.Value) { Name = name };

    public static TileLayer CreateSatelliteRoadsLabelLayer(string name) =>
        new(SatelliteRoadsSource.Value) { Name = name };

    public static TileLayer CreateSatellitePlacesLabelLayer(string name) =>
        new(SatellitePlacesSource.Value) { Name = name };

    /// <summary>
    /// Serves disk-cached tiles instantaneously whether online or offline, and short-circuits
    /// uncached tile requests immediately when offline (0 HTTP calls, 0 DNS failures, 0 exceptions).
    /// </summary>
    private sealed class OfflineAwareTileSource : ILocalTileSource
    {
        private const int MaxMemoryTiles = 96;
        private readonly string _urlFormatter;
        private readonly FileCache _cache;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<TileIndex, byte[]> _memoryCache = new();

        public string Name { get; }
        public ITileSchema Schema { get; } = new GlobalSphericalMercator();
        public Attribution Attribution { get; }

        public OfflineAwareTileSource(string urlFormatter, string name, FileCache cache, Attribution attribution)
        {
            _urlFormatter = urlFormatter;
            Name = name;
            _cache = cache;
            Attribution = attribution;
        }

        private void Remember(TileIndex index, byte[] bytes)
        {
            if (_memoryCache.Count >= MaxMemoryTiles) _memoryCache.Clear();
            _memoryCache[index] = bytes;
        }

        public async Task<byte[]?> GetTileAsync(TileInfo tileInfo)
        {
            // 0. Instant in-memory hit (0 disk I/O, 0 network)
            if (_memoryCache.TryGetValue(tileInfo.Index, out var memCached))
                return memCached;

            // 1. Off-UI-thread disk-cache hit (works 100% offline for both Default & Satellite!)
            try
            {
                var cached = await Task.Run(() => _cache.Find(tileInfo.Index)).ConfigureAwait(false);
                if (cached is { Length: > 0 })
                {
                    Remember(tileInfo.Index, cached);
                    return cached;
                }
            }
            catch { }

            // 2. When offline, immediately return null instead of firing dozens of failing HTTP/DNS calls.
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet)
                return null;

            // 3. Online fetch via pooled HttpClient and persist to 7-day disk cache.
            try
            {
                string url = _urlFormatter
                    .Replace("{z}", tileInfo.Index.Level.ToString(), StringComparison.Ordinal)
                    .Replace("{x}", tileInfo.Index.Col.ToString(), StringComparison.Ordinal)
                    .Replace("{y}", tileInfo.Index.Row.ToString(), StringComparison.Ordinal);

                using var response = await SharedTileHttpClient.GetAsync(url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;

                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    Remember(tileInfo.Index, bytes);
                    _ = Task.Run(() => { try { _cache.Add(tileInfo.Index, bytes); } catch { } });
                    return bytes;
                }
            }
            catch { }

            return null;
        }
    }
}
