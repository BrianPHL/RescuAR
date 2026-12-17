using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using RescuAR.Diagnostics;
using RescuAR.Navigation.Models;
using RescuAR.Navigation.State;
using CameraMap = Mapsui.Map;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private sealed record PreparedMapRoute(
        GeometryFeature[] RouteFeatures, GeometryFeature Destination, MPoint Center, double Resolution);

    private CameraMap? initializedCameraRouteMap;
    private (CameraMap Map, long Trip, string Geometry)? pendingCameraMapRoute;

    private void InitializeOrRefresh2DCameraMap()
    {
        if (!pageIsVisible || cameraMapWindowStopped || currentCameraModuleView != CameraModuleViewMode.Map2D ||
            CameraMapControl is null) return;

        var map = CameraMapControl.Map ??= new CameraMap { CRS = "EPSG:3857" };
        RefreshCameraBasemap();
        if (!ReferenceEquals(initializedCameraRouteMap, map))
        {
            initializedCameraRouteMap = map;
            map.Widgets.Clear();
            RefreshCameraShelterPins();
            cameraMapRenderedTrip = -1;
            cameraMapHasInitialFrame = false;
            pendingCameraMapRoute = null;
        }

        var destination = NavigationDestinationBridge.Current;
        var route = GetCameraMapRoute();
        if (cameraMapRenderedTrip == destination.Version && cameraMapRenderedGeometry == route?.GeometryFingerprint)
        {
            RefreshCameraMapLocationPin();
            return;
        }
        if (route is not { Points.Count: >= 2 })
        {
            pendingCameraMapRoute = null;
            ApplyCameraMapRoute(map, destination.Version, route, null, 0);
            return;
        }

        var key = (map, destination.Version, route.GeometryFingerprint);
        if (pendingCameraMapRoute == key) return;
        pendingCameraMapRoute = key;
        if (cameraMapRenderedTrip != destination.Version)
        {
            RemoveCameraMapRouteLayers(map);
            map.RefreshGraphics();
        }
        _ = PrepareCameraMapRouteAsync(key, route, destination.Coordinate);
    }

    private async Task PrepareCameraMapRouteAsync((CameraMap Map, long Trip, string Geometry) key,
        RouteResult route, GeoCoordinate destination)
    {
        long started = Environment.TickCount64;
        PreparedMapRoute? prepared = null;
        try
        {
            prepared = await Task.Run(() => BuildCameraMapRoute(route, destination)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AndroidLog.Warn(RerouteLogTag,
                $"Could not prepare 2D route layer: {DiagnosticPrivacyPolicy.FormatException(exception)}");
        }
        long prepareMs = Environment.TickCount64 - started;

        Dispatcher.Dispatch(() =>
        {
            if (pendingCameraMapRoute != key) return;
            pendingCameraMapRoute = null;
            if (prepared is null || !pageIsVisible || cameraMapWindowStopped ||
                currentCameraModuleView != CameraModuleViewMode.Map2D ||
                !ReferenceEquals(CameraMapControl?.Map, key.Map) ||
                NavigationDestinationBridge.Current.Version != key.Trip ||
                GetCameraMapRoute()?.GeometryFingerprint != key.Geometry) return;
            ApplyCameraMapRoute(key.Map, key.Trip, route, prepared, prepareMs);
        });
    }

    private static PreparedMapRoute BuildCameraMapRoute(RouteResult route, GeoCoordinate destination)
    {
        var coordinates = new Coordinate[route.Points.Count];
        var extent = new Envelope();
        for (int index = 0; index < coordinates.Length; index++)
        {
            var coordinate = route.Points[index].Coordinate;
            var (x, y) = SphericalMercator.FromLonLat(coordinate.Longitude, coordinate.Latitude);
            coordinates[index] = new Coordinate(x, y);
            extent.ExpandToInclude(x, y);
        }
        var lineString = new LineString(coordinates);
        var casing = new GeometryFeature(lineString);
        casing.Styles.Add(new VectorStyle { Line = new Pen(new Mapsui.Styles.Color(21, 87, 176, 255), 9) });
        var line = new GeometryFeature(lineString);
        line.Styles.Add(new VectorStyle { Line = new Pen(new Mapsui.Styles.Color(26, 115, 232, 255), 6) });

        var (targetX, targetY) = SphericalMercator.FromLonLat(destination.Longitude, destination.Latitude);
        var marker = new GeometryFeature(new NetTopologySuite.Geometries.Point(targetX, targetY));
        marker.Styles.Add(new SymbolStyle
        {
            SymbolType = SymbolType.Ellipse,
            SymbolScale = 1.4,
            Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(234, 67, 53)),
            Outline = new Pen(Mapsui.Styles.Color.White, 2.5)
        });
        var center = new MPoint((extent.MinX + extent.MaxX) / 2, (extent.MinY + extent.MaxY) / 2);
        return new PreparedMapRoute([casing, line], marker, center,
            Math.Clamp(Math.Max(extent.Width, extent.Height) / 180, 1.2, 50.0));
    }

    private static void RemoveCameraMapRouteLayers(CameraMap map)
    {
        foreach (var layer in map.Layers.Where(layer =>
                     layer.Name is "Camera2DRoadsLayer" or "Camera2DRouteLayer" or "Camera2DMarkersLayer").ToArray())
            map.Layers.Remove(layer);
    }

    private void ApplyCameraMapRoute(CameraMap map, long trip, RouteResult? route, PreparedMapRoute? prepared, long prepareMs)
    {
        long started = Environment.TickCount64;
#if ANDROID && RESCUAR_DIAGNOSTICS
        using var trace = RescuAR.MAUI.Platforms.Android.AndroidArTrace.Begin("RescuAR.Navigation.ApplyMapRoute");
#endif
        RemoveCameraMapRouteLayers(map);
        if (prepared is not null && route is not null)
        {
            map.Layers.Add(new MemoryLayer { Name = "Camera2DRouteLayer", Features = prepared.RouteFeatures });
            map.Layers.Add(new MemoryLayer { Name = "Camera2DMarkersLayer", Features = new[] { prepared.Destination } });
            if (cameraMapViewport.ShouldFrameRoute(trip, route))
                map.Navigator.CenterOnAndZoomTo(prepared.Center, prepared.Resolution);
        }
        else if (!cameraMapHasInitialFrame)
        {
            // This default is a browsing viewport only, never a user fix.
            var origin = Get2DMapPlanningOriginCoordinate() ?? new GeoCoordinate(14.6507, 121.1029);
            var (x, y) = SphericalMercator.FromLonLat(origin.Longitude, origin.Latitude);
            map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), 14);
        }
        cameraMapHasInitialFrame = true;
        cameraMapRenderedTrip = trip;
        cameraMapRenderedGeometry = route?.GeometryFingerprint;
        RefreshCameraMapLocationPin(refreshGraphics: false);
        map.RefreshGraphics();
        if (prepared is not null && route is not null)
            AndroidLog.Info(RerouteLogTag, $"NAV_MAP_ROUTE_RENDER trip={trip}; algorithm={route.Algorithm}; " +
                $"points={route.Points.Count}; prepareMs={prepareMs}; applyMs={Environment.TickCount64 - started}.");
    }
}
