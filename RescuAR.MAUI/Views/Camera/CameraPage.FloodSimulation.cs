#if ANDROID
using Android.Util;
#endif
using RescuAR.App.Services.Flood;

namespace RescuAR.App.Views.Camera;

// User-selected flood previews are available in normal and diagnostic builds.
public partial class CameraPage
{
    private static readonly Color FloodSheetInk = Color.FromArgb("#17363D");
    private static readonly Color FloodSheetMuted = Color.FromArgb("#5D7377");
    private static readonly Color FloodSheetOutline = Color.FromArgb("#DFEAE7");
    private static readonly Color FloodSheetAction = Color.FromArgb("#00747D");

    private Grid floodSimulationConfigurationSheet = null!;
    private Slider floodSimulationDepthSlider = null!;
    private Label floodSimulationDepthValueLabel = null!;

    private void CloseFloodSimulationSheet()
    {
        floodSimulationConfigurationSheet.IsVisible = false;
        floodSimulationConfigurationHost.IsVisible = false;
    }

    private void OnFloodSimulationConfigureClicked(
        object? sender,
        EventArgs e)
    {
        navigationAwarenessSheet.IsVisible =
            false;

        if (currentFloodVisualization.LocalDepthMeters.HasValue)
        {
            floodSimulationDepthSlider.Value =
                Math.Clamp(
                    currentFloodVisualization.LocalDepthMeters.Value,
                    floodSimulationDepthSlider.Minimum,
                    floodSimulationDepthSlider.Maximum);
        }

        floodSimulationDepthValueLabel.Text =
            floodSimulationDepthSlider.Value.ToString("0.0");

        floodSimulationConfigurationSheet.IsVisible = true;
        floodSimulationConfigurationHost.IsVisible = true;
    }

    private void OnFloodSimulationSliderChanged(
        object? sender,
        ValueChangedEventArgs e)
    {
        if (floodSimulationDepthValueLabel is null)
        {
            return;
        }

        floodSimulationDepthValueLabel.Text =
            e.NewValue.ToString("0.0");
    }

    private void OnSaveFloodSimulationClicked(
        object? sender,
        EventArgs e)
    {
        double depth =
            Math.Clamp(
                floodSimulationDepthSlider.Value,
                0.1,
                3.0);

        FloodDepthVisualizationService.FloodVisualizationSnapshot snapshot =
            _floodDepthVisualizationService.FromSimulation(depth);

        ApplyFloodVisualization(
            snapshot,
            "user-selected flood simulation");

        CloseFloodSimulationSheet();

#if ANDROID
        Log.Info(
            FloodDepthLogTag,
            "FLOOD SIMULATION APPLIED: " +
            $"depth={depth:F2}m, groundRelative=True.");
#endif
    }

    private void ConfigureFloodSimulationSheet()
    {
        floodSimulationConfigurationHost.IsVisible = false;

        floodSimulationConfigurationHost.InputTransparent = false;

        floodSimulationConfigurationSheet =
            new Grid
            {
                IsVisible = false,
                VerticalOptions = LayoutOptions.End
            };

        Border panel =
            new()
            {
                Margin = new Thickness(12, 0, 12, 8),
                Padding = new Thickness(16, 12),
                BackgroundColor = Colors.White,
                Stroke = new SolidColorBrush(FloodSheetOutline),
                StrokeThickness = 1,
                StrokeShape =
                    new Microsoft.Maui.Controls.Shapes.RoundRectangle
                    {
                        CornerRadius = new CornerRadius(20)
                    }
            };

        VerticalStackLayout content =
            new()
            {
                Spacing = 6
            };

        content.Children.Add(
            new Label
            {
                Text = "Flood simulation",
                TextColor = FloodSheetInk,
                FontSize = 18,
                FontFamily = "OpenSansSemibold"
            });

        content.Children.Add(
            new Label
            {
                Text = "Water height above the floor (m)",
                TextColor = FloodSheetMuted,
                FontSize = 13
            });

        Grid sliderRow =
            new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition
                    {
                        Width = GridLength.Star
                    },
                    new ColumnDefinition
                    {
                        Width = GridLength.Auto
                    }
                },
                ColumnSpacing = 8
            };

        floodSimulationDepthSlider =
            new Slider
            {
                Minimum = 0.1,
                Maximum = 3.0,
                Value = 0.6,
                MinimumHeightRequest = 44,
                MinimumTrackColor = FloodSheetAction,
                MaximumTrackColor = FloodSheetOutline,
                ThumbColor = FloodSheetAction
            };

        floodSimulationDepthSlider.ValueChanged +=
            OnFloodSimulationSliderChanged;

        floodSimulationDepthValueLabel =
            new Label
            {
                Text = "0.6",
                TextColor = FloodSheetAction,
                FontSize = 16,
                FontFamily = "OpenSansSemibold",
                MinimumWidthRequest = 36,
                HorizontalTextAlignment = TextAlignment.End,
                VerticalTextAlignment = TextAlignment.Center
            };

        Grid.SetColumn(
            floodSimulationDepthValueLabel,
            1);

        sliderRow.Children.Add(
            floodSimulationDepthSlider);

        sliderRow.Children.Add(
            floodSimulationDepthValueLabel);

        content.Children.Add(
            sliderRow);

        Button apply =
            CreateFloodSimulationButton(
                "Apply water height",
                primary: true);

        apply.Clicked +=
            OnSaveFloodSimulationClicked;

        content.Children.Add(
            apply);

        Button close =
            CreateFloodSimulationButton(
                "Close");

        close.Clicked +=
            OnFloodSimulationSheetCloseButtonClicked;

        content.Children.Add(close);
        Button clear = CreateFloodSimulationButton("Clear simulation");
        clear.Clicked += (_, _) =>
        {
            ClearFloodVisualization("user cleared the simulation");
            CloseFloodSimulationSheet();
        };
        content.Children.Add(clear);

        panel.Content = new ScrollView
        {
            Content = content
        };

        floodSimulationConfigurationSheet.Children.Add(
            panel);

        floodSimulationConfigurationHost.Children.Add(
            floodSimulationConfigurationSheet);
    }

    private void OnFloodSimulationSheetCloseButtonClicked(
        object? sender,
        EventArgs e)
    {
        CloseFloodSimulationSheet();
    }

    private static Button CreateFloodSimulationButton(
        string text,
        bool primary = false) =>
        new()
        {
            Text = text,
            MinimumHeightRequest = 48,
            Padding = new Thickness(10, 6),
            BackgroundColor = primary ? FloodSheetAction : Colors.White,
            BorderColor = primary ? FloodSheetAction : FloodSheetOutline,
            BorderWidth = 1,
            TextColor = primary ? Colors.White : FloodSheetAction,
            FontSize = 14,
            FontFamily = "OpenSansSemibold",
            CornerRadius = 14
        };
}
