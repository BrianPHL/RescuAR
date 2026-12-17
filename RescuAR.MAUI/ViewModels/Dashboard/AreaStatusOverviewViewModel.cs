using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Devices.Sensors;
using RescuAR.App.Models;
using RescuAR.App.Services.AreaStatus;
using RescuAR.App.Services.Reports;

namespace RescuAR.App.ViewModels.Dashboard;

public partial class AreaStatusOverviewViewModel : ObservableObject
{
    private readonly IAreaStatusService _statusService;
    private readonly AdvisoryService _advisoryService;

    [ObservableProperty]
    private string _riskTitle = "Low Flood Risk";

    [ObservableProperty]
    private string _advisoriesText = "Checking active advisories for Marikina City. Evacuation guidance available.";

    [ObservableProperty]
    private string _nearestCenterName = "Marikina City Hall";

    [ObservableProperty]
    private string _nearestCenterDistance = "0.5 km";

    [ObservableProperty]
    private string _recommendedAction = "Monitor official weather updates and stay alert near flood-prone areas.";

    [ObservableProperty]
    private string _updatedText = "Just now";

    // RescuAR redesign theme bindings (aligned with DashboardPage palette)
    [ObservableProperty]
    private string _backgroundColor = "#E7F6F1";

    [ObservableProperty]
    private string _borderColor = "#C6E6DC";

    [ObservableProperty]
    private string _badgeBackgroundColor = "#FFFFFF";

    [ObservableProperty]
    private string _badgeDotColor = "#17683F";

    [ObservableProperty]
    private string _badgeTextColor = "#17683F";

    [ObservableProperty]
    private string _textColor = "#17363D";

    [ObservableProperty]
    private string _subtitleColor = "#17683F";

    [ObservableProperty]
    private string _labelColor = "#5D7377";

    [ObservableProperty]
    private string _linkColor = "#00747D";

    [ObservableProperty]
    private string _dividerColor = "#CBE5DD";

    // Dynamic User Coordinates
    public double UserLatitude { get; set; } = 14.6340;
    public double UserLongitude { get; set; } = 121.0990;

    public AreaStatusOverviewViewModel() : this(AreaStatusService.Instance)
    {
    }

    public AreaStatusOverviewViewModel(IAreaStatusService statusService)
    {
        _statusService = statusService;
        _advisoryService = new AdvisoryService();

        // Subscribe to real-time admin advisory updates from Supabase (unsubscribe first to prevent listener leaks)
        RealtimeAdvisoryManager.OnNewAdvisoryPushed -= HandleNewAdvisoryPushed;
        RealtimeAdvisoryManager.OnNewAdvisoryPushed += HandleNewAdvisoryPushed;

        // Defer network/GPS work slightly so Home renders immediately without hitching
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            await LoadRealDataAsync().ConfigureAwait(false);
        });
    }

    private void HandleNewAdvisoryPushed(DisasterAdvisory newAdvisory)
    {
        _ = Task.Run(LoadRealDataAsync);
    }

    [RelayCommand]
    public async Task LoadRealDataAsync()
    {
        try
        {
            double lat = UserLatitude;
            double lon = UserLongitude;

            // 1. Fetch real GPS location cleanly
            try
            {
                var status = await MainThread.InvokeOnMainThreadAsync(
                    () => Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>());
                if (status == PermissionStatus.Granted)
                {
                    var lastLoc = await Geolocation.Default.GetLastKnownLocationAsync();
                    if (lastLoc != null)
                    {
                        lat = lastLoc.Latitude;
                        lon = lastLoc.Longitude;
                        UserLatitude = lat;
                        UserLongitude = lon;
                    }
                }
            }
            catch (Exception)
            {
                // Permission not granted or acquiring
            }

            // 2. Fetch live advisories and nearest evacuation center in parallel off the UI thread
            var advisoriesTask = _advisoryService.GetAdvisoriesAsync();
            var nearestCenterTask = _statusService.GetRealNearestEvacuationCenterAsync(lat, lon);
            await Task.WhenAll(advisoriesTask, nearestCenterTask).ConfigureAwait(false);

            var advisories = advisoriesTask.Result;
            var (centerName, distanceMeters) = nearestCenterTask.Result;

            string nextRiskTitle;
            string nextAdvisoriesText;
            string nextRecommendedAction;
            string nextUpdatedText;
            FloodRiskLevel nextRiskLevel;

            if (advisories != null && advisories.Count > 0)
            {
                var top = advisories.FirstOrDefault()!;
                int totalCount = advisories.Count;
                string advisoryWord = totalCount == 1 ? "Active Advisory" : "Active Advisories";
                nextAdvisoriesText = $"{totalCount} {advisoryWord} for {top.DisplayAffectedArea}. Evacuation guidance available.";

                if (top.HasActionPlan)
                {
                    nextRecommendedAction = top.DisplayActionPlan;
                }
                else
                {
                    nextRecommendedAction = top.DisplayAlertLevel.ToLowerInvariant() switch
                    {
                        "critical" or "level 3" or "evacuate" or "high" or "high severity" => "Evacuate immediately to the nearest safe shelter.",
                        "warning" or "level 2" or "alarm" or "medium" or "moderate" => "Secure electrical outlets, prepare go-bags, and monitor water levels.",
                        _ => "Bring rain protection and use caution on wet roads. Monitor official weather updates, especially if you are near flood-prone areas."
                    };
                }

                var localCreated = top.CreatedAt.Kind == DateTimeKind.Utc
                    ? top.CreatedAt.ToLocalTime()
                    : top.CreatedAt;
                nextUpdatedText = top.CreatedAt != default
                    ? localCreated.ToString("MMM d • h:mm tt", CultureInfo.InvariantCulture)
                    : top.TimeAgoText;

                string alertLevelLower = top.DisplayAlertLevel.ToLowerInvariant();
                if (alertLevelLower.Contains("critical") || alertLevelLower.Contains("level 3") || alertLevelLower.Contains("evacuate") || alertLevelLower.Contains("high"))
                {
                    nextRiskTitle = "Critical Flood Risk";
                    nextRiskLevel = FloodRiskLevel.Critical;
                }
                else if (alertLevelLower.Contains("warning") || alertLevelLower.Contains("level 2") || alertLevelLower.Contains("alarm") || alertLevelLower.Contains("medium") || alertLevelLower.Contains("moderate"))
                {
                    nextRiskTitle = "Moderate Flood Risk";
                    nextRiskLevel = FloodRiskLevel.Moderate;
                }
                else
                {
                    nextRiskTitle = "Low Flood Risk";
                    nextRiskLevel = FloodRiskLevel.Low;
                }
            }
            else
            {
                var areaStatus = _statusService.GetCurrentAreaStatus();
                nextRiskLevel = areaStatus.RiskLevel;
                nextRiskTitle = $"{areaStatus.RiskLevel} Flood Risk";
                string fallbackWord = areaStatus.ActiveAdvisoriesCount == 1 ? "Active Advisory" : "Active Advisories";
                nextAdvisoriesText = $"{areaStatus.ActiveAdvisoriesCount} {fallbackWord} for Marikina City. Evacuation guidance available.";
                nextRecommendedAction = areaStatus.RecommendedAction;
                nextUpdatedText = DateTime.Now.ToString("MMM d • h:mm tt", CultureInfo.InvariantCulture);
            }

            string nextCenterName;
            string nextCenterDistance;
            if (!string.IsNullOrWhiteSpace(centerName))
            {
                nextCenterName = centerName.Length > 22
                    ? centerName.Substring(0, 21) + "…"
                    : centerName;

                nextCenterDistance = double.IsFinite(distanceMeters) && distanceMeters >= 0
                    ? (distanceMeters >= 1000
                        ? $"{distanceMeters / 1000:F1} km"
                        : $"{(int)distanceMeters} m")
                    : "Nearby";
            }
            else
            {
                nextCenterName = "Marikina City Hall";
                nextCenterDistance = "0.5 km";
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                RiskTitle = nextRiskTitle;
                AdvisoriesText = nextAdvisoriesText;
                RecommendedAction = nextRecommendedAction;
                UpdatedText = nextUpdatedText;
                NearestCenterName = nextCenterName;
                NearestCenterDistance = nextCenterDistance;
                UpdateThemeColors(nextRiskLevel);
            });
        }
        catch (Exception)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                RiskTitle = "Low Flood Risk";
                AdvisoriesText = "Monitoring Marikina City advisories. Evacuation guidance available.";
                RecommendedAction = "Monitor official weather updates, especially if you are near flood-prone areas.";
                UpdatedText = DateTime.Now.ToString("MMM d • h:mm tt", CultureInfo.InvariantCulture);
                UpdateThemeColors(FloodRiskLevel.Low);
            });
        }
    }

    private void UpdateThemeColors(FloodRiskLevel riskLevel)
    {
        switch (riskLevel)
        {
            case FloodRiskLevel.Low:
                // Harmonized with RescuAR redesign Mint (#E1F2E9 / #17683F / #00747D)
                BackgroundColor = "#E7F6F1";
                BorderColor = "#C6E6DC";
                BadgeBackgroundColor = "#FFFFFF";
                BadgeDotColor = "#17683F";
                BadgeTextColor = "#17683F";
                TextColor = "#17363D";
                SubtitleColor = "#17683F";
                LabelColor = "#5D7377";
                LinkColor = "#00747D";
                DividerColor = "#CBE5DD";
                break;

            case FloodRiskLevel.Moderate:
                // Harmonized with RescuAR redesign Warning Amber (#FFF1D3 / #7A4A00 / #00747D)
                BackgroundColor = "#FFF7E6";
                BorderColor = "#F2DCAD";
                BadgeBackgroundColor = "#FFFFFF";
                BadgeDotColor = "#B4690E";
                BadgeTextColor = "#7A4A00";
                TextColor = "#17363D";
                SubtitleColor = "#7A4A00";
                LabelColor = "#5D7377";
                LinkColor = "#00747D";
                DividerColor = "#EED8A8";
                break;

            case FloodRiskLevel.High:
            case FloodRiskLevel.Critical:
                // Harmonized with RescuAR redesign Alert Rose (#FEECEE / #A32830 / #00747D)
                BackgroundColor = "#FEF1F2";
                BorderColor = "#F5CDD1";
                BadgeBackgroundColor = "#FFFFFF";
                BadgeDotColor = "#C8323C";
                BadgeTextColor = "#A32830";
                TextColor = "#17363D";
                SubtitleColor = "#A32830";
                LabelColor = "#5D7377";
                LinkColor = "#00747D";
                DividerColor = "#F0C6CA";
                break;
        }
    }

    [RelayCommand]
    private async Task NavigateToEvacuationCenterAsync()
    {
        if (Shell.Current != null)
        {
            try
            {
                await Shell.Current.GoToAsync("EvacuationCenterInfoPage");
            }
            catch
            {
                await Shell.Current.GoToAsync("//Map");
            }
        }
    }

    [RelayCommand]
    private async Task ViewEmergencySummaryAsync()
    {
        if (Shell.Current != null)
        {
            await Shell.Current.GoToAsync("SummaryPage");
        }
    }

    [RelayCommand]
    private async Task NavigateToSummaryAsync()
    {
        if (Shell.Current != null)
        {
            await Shell.Current.GoToAsync("SummaryPage");
        }
    }

    [RelayCommand]
    private async Task CycleRiskLevelAsync()
    {
        _statusService.CycleRiskLevel();
        await LoadRealDataAsync();
    }
}
