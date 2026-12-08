using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace RescuAR.MAUI.Services.Navigation;

/// <summary>Reads an indexed PNG tile package directly, with no network or tile extraction.</summary>
public sealed class OfflineTileArchive : IDisposable
{
    private const int MaxMemoryCachedTiles = 96;
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    private readonly ZipArchive archive;
    private readonly Dictionary<(int Z, int X, int Y), ZipArchiveEntry> entryIndex = new();
    private readonly ConcurrentDictionary<(int Z, int X, int Y), byte[]> memoryCache = new();
    private readonly object sync = new();
    public OfflineMapManifest Manifest { get; }

    public OfflineTileArchive(Stream stream)
    {
        archive = new ZipArchive(stream, ZipArchiveMode.Read);
        try
        {
            var entry = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("Missing offline map manifest.");
            if (entry.Length > 16_384) throw new InvalidDataException("Invalid offline map manifest.");
            using var metadata = entry.Open();
            Manifest = JsonSerializer.Deserialize<OfflineMapManifest>(metadata) ?? throw new InvalidDataException("Invalid offline map manifest.");
            if (Manifest.Version != 1 || Manifest.Format != "png" || Manifest.Scheme != "xyz" ||
                Manifest.MinZoom < 0 || Manifest.MaxZoom > 22 || Manifest.MinZoom > Manifest.MaxZoom || Manifest.TileCount is < 1 or > 1_000_000 ||
                Manifest.Bounds is not { Length: 4 } bounds || bounds.Any(value => !double.IsFinite(value)) ||
                bounds[0] < -180 || bounds[2] > 180 || bounds[1] < -85.05112878 || bounds[3] > 85.05112878 ||
                bounds[0] >= bounds[2] || bounds[1] >= bounds[3])
                throw new InvalidDataException("Unsupported offline map format or coverage.");

            // Build O(1) tile lookup table once so panning/zooming does zero string allocations or linear scans.
            foreach (var item in archive.Entries)
            {
                if (!item.FullName.StartsWith("tiles/", StringComparison.Ordinal) ||
                    !item.FullName.EndsWith(".png", StringComparison.Ordinal))
                    continue;

                ReadOnlySpan<char> span = item.FullName.AsSpan(6, item.FullName.Length - 10);
                int firstSlash = span.IndexOf('/');
                if (firstSlash <= 0) continue;
                int secondSlash = span[(firstSlash + 1)..].IndexOf('/');
                if (secondSlash <= 0) continue;
                secondSlash += firstSlash + 1;

                if (int.TryParse(span[..firstSlash], out int z) &&
                    int.TryParse(span[(firstSlash + 1)..secondSlash], out int x) &&
                    int.TryParse(span[(secondSlash + 1)..], out int y))
                {
                    entryIndex[(z, x, y)] = item;
                }
            }
        }
        catch { archive.Dispose(); throw; }
    }

    private bool Index(int zoom, int column, int row) => zoom >= Manifest.MinZoom && zoom <= Manifest.MaxZoom
        && column >= 0 && row >= 0 && column < (1 << zoom) && row < (1 << zoom);
    public bool HasTile(int zoom, int column, int row)
    {
        if (!Index(zoom, column, row)) return false;
        return entryIndex.ContainsKey((zoom, column, row));
    }
    public bool Covers(double longitude, double latitude, int zoom)
    {
        if (!double.IsFinite(longitude) || !double.IsFinite(latitude) || zoom < Manifest.MinZoom || zoom > Manifest.MaxZoom ||
            longitude < Manifest.Bounds[0] || longitude > Manifest.Bounds[2] || latitude < Manifest.Bounds[1] || latitude > Manifest.Bounds[3]) return false;
        int extent = 1 << zoom;
        int column = Math.Clamp((int)Math.Floor((longitude + 180) / 360 * extent), 0, extent - 1);
        int row = Math.Clamp((int)Math.Floor((1 - Math.Asinh(Math.Tan(latitude * Math.PI / 180)) / Math.PI) / 2 * extent), 0, extent - 1);
        return HasTile(zoom, column, row);
    }
    public byte[]? ReadTile(int zoom, int column, int row)
    {
        if (!Index(zoom, column, row)) return null;
        var key = (zoom, column, row);
        if (memoryCache.TryGetValue(key, out var cached)) return cached;
        if (!entryIndex.TryGetValue(key, out var entry)) return null;

        byte[] bytes;
        lock (sync)
        {
            if (memoryCache.TryGetValue(key, out cached)) return cached;
            if (entry.Length is < 8 or > 2_097_152) throw new InvalidDataException("Invalid offline tile size.");
            int length = (int)entry.Length;
            bytes = new byte[length];
            using var input = entry.Open();
            input.ReadExactly(bytes, 0, length);
        }

        if (!bytes.AsSpan(0, 8).SequenceEqual(PngSignature))
            throw new InvalidDataException("Offline tile is not PNG.");

        if (memoryCache.Count >= MaxMemoryCachedTiles)
            memoryCache.Clear();
        memoryCache[key] = bytes;
        return bytes;
    }

    public void Dispose() { lock (sync) { memoryCache.Clear(); archive.Dispose(); } }
}

public sealed record OfflineMapManifest(int Version, string Format, string Scheme, int MinZoom,
    int MaxZoom, int TileCount, double[] Bounds, string Source);
