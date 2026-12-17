using RescuAR.Diagnostics;
using RescuAR.Navigation.Guidance;
using RescuAR.Navigation.Models;
using System;

namespace RescuAR.Navigation.State;

/// <summary>
/// Cross-module handoff for the verified evacuation destination selected by
/// the MAUI application.
///
/// Besides the route target coordinate, the destination snapshot now carries
/// the facility-specific safe-zone radius. This lets arrival confirmation
/// treat an evacuation center as an area rather than requiring the user to
/// stand on one exact map pin.
/// </summary>
public static class NavigationDestinationBridge
{
    private const string LogTag =
        "RescuAR-MLD";

    private static readonly object sync =
        new();

    private static DestinationSnapshot current =
        DestinationSnapshot.Unavailable;
    private static long version;

    public static event EventHandler? DestinationChanged;

    public static DestinationSnapshot Current
    {
        get
        {
            lock (sync)
            {
                return current;
            }
        }
    }

    public static bool Set(
        EvacuationCenter center)
    {
        ArgumentNullException.ThrowIfNull(
            center);

        if (center.Coordinate is not GeoCoordinate coordinate ||
            !coordinate.IsValid)
        {
            AndroidLog.Warn(
                LogTag,
                $"Destination rejected: '{DiagnosticPrivacyPolicy.FormatRouteLabel(center.Name)}' has no verified coordinate.");

            return false;
        }

        Set(
            center.Name,
            coordinate);

        return true;
    }

    public static void Set(
        string name,
        GeoCoordinate coordinate,
        string? facilityId = null)
    {
        double safeZoneRadiusMeters =
            SafeZoneFacilityCatalog.GetArrivalRadiusMeters(
                name);

        Set(
            name,
            coordinate,
            safeZoneRadiusMeters,
            facilityId);
    }

    public static void Set(
        string name,
        GeoCoordinate coordinate,
        double safeZoneRadiusMeters,
        string? facilityId = null) =>
        Publish(name, coordinate, safeZoneRadiusMeters, expectedEmptyVersion: null, facilityId);

    public static bool TrySetIfUnselected(
        long expectedVersion,
        string name,
        GeoCoordinate coordinate,
        string? facilityId = null) =>
        Publish(name, coordinate, SafeZoneFacilityCatalog.GetArrivalRadiusMeters(name), expectedVersion, facilityId);

    private static bool Publish(
        string name,
        GeoCoordinate coordinate,
        double safeZoneRadiusMeters,
        long? expectedEmptyVersion,
        string? facilityId)
    {
        if (!coordinate.IsValid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(coordinate));
        }

        double effectiveSafeZoneRadiusMeters =
            double.IsFinite(
                safeZoneRadiusMeters) &&
            safeZoneRadiusMeters >
                0.0
                    ? Math.Clamp(
                        safeZoneRadiusMeters,
                        SafeZoneConfirmationService.MinimumSupportedArrivalRadiusMeters,
                        SafeZoneConfirmationService.MaximumSupportedArrivalRadiusMeters)
                    : SafeZoneFacilityCatalog.GetArrivalRadiusMeters(
                        name);

        DestinationSnapshot next;

        lock (sync)
        {
            if (expectedEmptyVersion is { } expected &&
                (current.IsAvailable || current.Version != expected))
                return false;

            next = new DestinationSnapshot(true, name ?? string.Empty, coordinate,
                effectiveSafeZoneRadiusMeters, ++version) { FacilityId = facilityId };
            current =
                next;
        }

        AndroidLog.Debug(
            LogTag,
            "Navigation destination published: " +
            $"name='{DiagnosticPrivacyPolicy.FormatRouteLabel(next.Name)}', " +
            $"coordinate={DiagnosticPrivacyPolicy.FormatCoordinate(next.Coordinate.Latitude, next.Coordinate.Longitude)}, " +
            $"safeZoneRadius={next.SafeZoneRadiusMeters:F1} m");

        DestinationChanged?.Invoke(
            null,
            EventArgs.Empty);
        return true;
    }

    public static void Clear()
    {
        lock (sync)
        {
            current = DestinationSnapshot.Unavailable with { Version = ++version };
        }

        AndroidLog.Debug(
            LogTag,
            "Navigation destination cleared.");

        DestinationChanged?.Invoke(
            null,
            EventArgs.Empty);
    }

    public readonly record struct DestinationSnapshot(
        bool IsAvailable,
        string Name,
        GeoCoordinate Coordinate,
        double SafeZoneRadiusMeters,
        long Version = 0)
    {
        public string? FacilityId { get; init; }

        public static DestinationSnapshot Unavailable =>
            new(
                false,
                string.Empty,
                default,
                SafeZoneConfirmationService.ArrivalRadiusMeters);
    }
}
