using Microsoft.Maui.Controls.Shapes;
using RescuAR.App.Services.Flood;

namespace RescuAR.App.Views.Camera;

public partial class CameraPage
{
    private static readonly Brush FloodPreviewOutline = new SolidColorBrush(Color.FromArgb("#F1D9A0"));
    private static readonly Brush FloodInformationOutline = new SolidColorBrush(Color.FromArgb("#C9DFEC"));
    private static readonly Color FloodPreviewSurface = Color.FromArgb("#FFF1D3");
    private static readonly Color FloodInformationSurface = Color.FromArgb("#E8F2F8");
    private static readonly Color FloodPreviewText = Color.FromArgb("#7A4A00");
    private static readonly Color FloodInformationText = Color.FromArgb("#155273");

    private bool arrangingArOverlays;

    private void ConfigureCompactArLayout()
    {
        cameraWorkspace.SizeChanged += (_, _) => ArrangeArOverlays();
    }

    private void ArrangeArOverlays()
    {
        if (arrangingArOverlays || cameraWorkspace.Width <= 0 || cameraWorkspace.Height <= 0) return;
        arrangingArOverlays = true;
        try
        {
            double width = cameraWorkspace.Width;
            bool landscape = width > cameraWorkspace.Height;
            bool isMap = currentCameraModuleView == CameraModuleViewMode.Map2D;
            bool isFlood = currentCameraModuleView == CameraModuleViewMode.FloodDepth;
            double currentWidthLimit = landscape ? Math.Min(360, width * .48) : Math.Min(480, width - 16);
            double cardWidth = isMap ? currentWidthLimit : Math.Min(landscape ? 320 : 360, width - 16);
            // Natural layout follows wrapped text and visibility in one pass.
            // Measured heights from the previous frame must not set absolute tops.
            arNavigationOverlays.WidthRequest = cardWidth;
            arNavigationOverlays.HorizontalOptions = isMap && landscape ? LayoutOptions.Start : LayoutOptions.Center;
            arNavigationOverlays.Spacing = isMap ? 6 : 4;
            cameraModeStatusBanner.MaximumWidthRequest = cardWidth;
            arTrackingStatusBanner.MaximumWidthRequest = cardWidth;
            lowLightFallbackBanner.MaximumWidthRequest = cardWidth;
            turnGuidancePanel.MaximumWidthRequest = cardWidth;
            routeLocatorPanel.MaximumWidthRequest = cardWidth;
            routeLocatorPanel.HorizontalOptions = isMap ? LayoutOptions.Fill : LayoutOptions.Center;
            routeLocatorPanel.Padding = isMap ? new Thickness(10, 7) : new Thickness(10, 5);
            turnGuidancePanel.Padding = isMap ? new Thickness(10, 7) : new Thickness(10, 6);
            turnGuidancePanel.MinimumHeightRequest = isMap ? 64 : 52;
            if (turnGuidancePanel.StrokeShape is RoundRectangle turnOutline)
            {
                turnOutline.CornerRadius = isMap ? 6 : 12;
            }

            double mapButtonWidth = Math.Clamp(width - 144, 120, 204);
            double buttonWidth = isMap ? mapButtonWidth : Math.Clamp(width - 136, 120, 216);
            double buttonFontSize = width < 360 ? 12 : 14;
            foreach (var button in new[] { exploreSafeZonesButton, endNavigationButton })
            {
                button.WidthRequest = buttonWidth;
                button.FontSize = buttonFontSize;
                // Flood Depth also has its own bottom action. Keep the existing actions separate.
                button.Margin = new Thickness(0, 0, 0, isMap ? 14 : isFlood ? 60 : 8);
            }
            startRoutingButton.WidthRequest = mapButtonWidth;
            startRoutingButton.FontSize = buttonFontSize;
            floodSimulationButton.WidthRequest = buttonWidth;
            floodSimulationButton.FontSize = buttonFontSize;
            cameraModeSwitcherButton.Margin = new Thickness(0, 0, 14, isMap ? 14 : 8);
            confirmUserArrivalButton.Margin = isMap ? new Thickness(72, 0, 72, 100) : new Thickness(68, 0, 68, 60);
            routeLocatorLabel.FontSize = HasArrivalNoticePriority() ? 13 : 12;

            if (isFlood)
            {
                bool isSimulation = currentFloodVisualization.Mode == FloodDepthVisualizationService.FloodVisualizationMode.Simulation;
                floodVisualizationBanner.BackgroundColor = isSimulation ? FloodPreviewSurface : FloodInformationSurface;
                floodVisualizationBanner.Stroke = isSimulation ? FloodPreviewOutline : FloodInformationOutline;
                floodVisualizationPrimaryLabel.TextColor = isSimulation ? FloodPreviewText : FloodInformationText;
                floodPreviewStatusLabel.TextColor = floodVisualizationPrimaryLabel.TextColor;
            }
        }
        finally { arrangingArOverlays = false; }
    }
}
