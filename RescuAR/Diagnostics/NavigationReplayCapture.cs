using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace RescuAR.Diagnostics;

/// <summary>Exact diagnostic inputs for local navigation-policy replay.
/// Production call sites are removed by Conditional, independently of consent UI.</summary>
public static class NavigationReplayCapture
{
    private const int MaximumPendingRecords = 256;
    private static readonly object sync = new();
    private static readonly string captureId = Guid.NewGuid().ToString("N");
    private static readonly Queue<PendingRecord> pending = new();
    private static bool writerRunning;
    private static long sequence;
    private static long writtenRecords;
    private static long droppedRecords;
    private static long lastHandledSequence;
    public static bool IsEnabled => DiagnosticPrivacyPolicy.IsDiagnosticBuild;

    private readonly record struct PendingRecord(long Sequence, Action<long> Write);

    [Conditional("RESCUAR_DIAGNOSTICS")]
    public static void Record<T>(string kind, T data, long? monotonicMilliseconds = null)
    {
        if (!IsEnabled) return;
        lock (sync)
        {
            var utc = DateTimeOffset.UtcNow;
            long monotonic = monotonicMilliseconds ?? Environment.TickCount64;
            if (sequence == 0)
                Enqueue(seq => Write(seq, "capture_start", utc, monotonic,
                    new { exactCoordinates = true, coordinateSystem = "WGS84",
                    clock = "Environment.TickCount64", retentionDays = DiagnosticPrivacyPolicy.MaximumRetentionDays }));
            Enqueue(seq => Write(seq, kind, utc, monotonic, data));
            if (sequence % 100 == 0)
                Enqueue(seq => Write(seq, "capture_checkpoint", utc, monotonic,
                    new { writtenRecords, droppedRecords, throughSequence = seq - 1 }));
            if (writerRunning) return;
            writerRunning = true;
            _ = Task.Run(Drain);
        }
    }

    private static void Enqueue(Action<long> write)
    {
        var next = ++sequence;
        // The writer emits explicit drop receipts for skipped sequence numbers.
        if (pending.Count < MaximumPendingRecords) pending.Enqueue(new(next, write));
    }

    private static void Drain()
    {
        while (true)
        {
            PendingRecord? record = null;
            long through;
            lock (sync)
            {
                if (pending.TryDequeue(out var next)) record = next;
                through = record?.Sequence ?? sequence;
                if (through == lastHandledSequence)
                {
                    writerRunning = false;
                    return;
                }
            }

            // Timestamps were captured at admission. Encoding, hashing and the
            // log sink run here, outside all producer and navigation locks.
            long lastDropped = record.HasValue ? through - 1 : through;
            while (lastHandledSequence < lastDropped)
                NoteDrop(++lastHandledSequence, "QueueFull");
            if (record is { } entry)
            {
                entry.Write(entry.Sequence);
                lastHandledSequence = entry.Sequence;
            }
        }
    }

    private static void Write<T>(long next, string kind, DateTimeOffset utc, long monotonicMilliseconds, T data)
    {
        try
        {
            foreach (string line in NavigationReplayCodec.Encode(captureId, next, kind, utc, monotonicMilliseconds, data))
                AndroidLog.Info("RescuAR-Replay", line);
            writtenRecords++;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Explicitly preserve sequence/record failure evidence. Diagnostic
            // serialization must never interrupt location acquisition/navigation.
            NoteDrop(next, exception.GetType().Name);
        }
    }

    private static void NoteDrop(long sequence, string reason)
    {
        droppedRecords++;
        AndroidLog.Warn("RescuAR-Replay", $"NAV_REPLAY_DROP {captureId} {sequence} {reason}");
    }
}

/// <summary>Bounded ASCII transport, safe below Android's Logcat message limit.</summary>
public static class NavigationReplayCodec
{
    public const string Schema = "rescuar.navigation-replay";
    public const int Version = 1;
    public const int MaximumRecordBytes = 256 * 1024;
    public const int ChunkCharacters = 3000;
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static IReadOnlyList<string> Encode<T>(string captureId, long sequence, string kind,
        DateTimeOffset utc, long monotonicMs, T data)
    {
        if (!Guid.TryParseExact(captureId, "N", out _) || sequence < 1 ||
            string.IsNullOrWhiteSpace(kind) || kind.Length > 64)
            throw new ArgumentException("Invalid navigation replay envelope identity.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = Schema, version = Version, captureId, sequence, kind, utc,
            monotonicMs, data
        }, JsonOptions);
        if (bytes.Length > MaximumRecordBytes)
            throw new ArgumentException("Replay record exceeds the 256 KiB limit; split route geometry into batches.");
        string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string encoded = Convert.ToBase64String(bytes);
        int parts = (encoded.Length + ChunkCharacters - 1) / ChunkCharacters;
        var lines = new List<string>(parts);
        for (int part = 0; part < parts; part++)
        {
            int offset = part * ChunkCharacters;
            lines.Add($"NAV_REPLAY_V1 {captureId} {sequence} {part + 1}/{parts} {digest} " +
                encoded.Substring(offset, Math.Min(ChunkCharacters, encoded.Length - offset)));
        }
        return lines;
    }
}
