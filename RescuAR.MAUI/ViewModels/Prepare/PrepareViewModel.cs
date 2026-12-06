using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using RescuAR.App.Services.Dashboard;

namespace RescuAR.App.ViewModels.Prepare;

public partial class PrepareViewModel : ObservableObject
{
    private readonly IDashboardDataService _dataService;

    [ObservableProperty]
    private string _title = "Prepare Page";

    [ObservableProperty]
    private string _subtitle = "Essential tools, emergency checklists, safety guides, and shelter information.";

    [ObservableProperty]
    private int _percentReady = 60;

    [ObservableProperty]
    private int _preparedItems = 6;

    [ObservableProperty]
    private int _totalItems = 10;

    [ObservableProperty]
    private double _progressFraction = 0.6;

    [ObservableProperty]
    private string _preparednessStatus = "60% Ready • 6 of 10 Items Prepared";

    [ObservableProperty]
    private string _kitSummaryText = "6 of 10 essentials prepared";

    [ObservableProperty]
    private string _passScoreDisplay = "72%";

    [ObservableProperty]
    private string _nearestShelterDistance = "877 m";

    [ObservableProperty]
    private string _nearestShelterName = "Malanday Elementary School";

    public PrepareViewModel() : this(DashboardDataService.Instance)
    {
    }

    public PrepareViewModel(IDashboardDataService dataService)
    {
        _dataService = dataService;
        _ = LoadDataAsync();
    }

    public async Task LoadDataAsync()
    {
        try
        {
            var data = await _dataService.GetPreparednessDataAsync();
            PercentReady = data.PercentReady;
            PreparedItems = data.PreparedItems;
            TotalItems = data.TotalItems;
            ProgressFraction = TotalItems > 0 ? (double)PreparedItems / TotalItems : 0.0;
            PreparednessStatus = $"{PercentReady}% Ready • {PreparedItems} of {TotalItems} Items Prepared";
            KitSummaryText = $"{PreparedItems} of {TotalItems} essentials prepared";

            var pass = await _dataService.GetPASSDataAsync();
            PassScoreDisplay = $"{pass.ScorePercentage}%";

            var evac = await _dataService.GetEvacuationDataAsync();
            if (!string.IsNullOrWhiteSpace(evac.CenterName))
            {
                NearestShelterName = evac.CenterName;
            }
            NearestShelterDistance = evac.DistanceMeters >= 1000
                ? $"{evac.DistanceMeters / 1000.0:0.1} km"
                : $"{Math.Round(evac.DistanceMeters):0} m";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading prepare data: {ex.Message}");
        }
    }
    
    private bool _isNavigating;

    [RelayCommand]
    private async Task BackAsync()
    {
        if (_isNavigating || Shell.Current == null) return;
        _isNavigating = true;
        try
        {
            await Shell.Current.GoToAsync("..");
        }
        catch
        {
            try { await Shell.Current.GoToAsync("//Home"); } catch { }
        }
        finally
        {
            await Task.Delay(180);
            _isNavigating = false;
        }
    }

    [RelayCommand]
    private async Task NavigateToRouteAsync(string? route)
    {
        if (_isNavigating || string.IsNullOrWhiteSpace(route) || Shell.Current == null)
            return;

        _isNavigating = true;
        try
        {
            await Shell.Current.GoToAsync(route);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Navigation error to {route}: {ex.Message}");
        }
        finally
        {
            await Task.Delay(180);
            _isNavigating = false;
        }
    }

    [RelayCommand]
    private async Task OpenChecklistAsync()
    {
        await NavigateToRouteAsync("ChecklistPage");
    }

    [RelayCommand]
    private async Task OpenAssessmentAsync()
    {
        // Household Hazard Assessment linked to PASSViewModel (PASSPage)
        await NavigateToRouteAsync("PASSPage");
    }

    [RelayCommand]
    private async Task OpenEvacuationCenterAsync()
    {
        await NavigateToRouteAsync("EvacuationCenterInfoPage");
    }

    [RelayCommand]
    private async Task OpenHotlineDirectoryAsync()
    {
        await NavigateToRouteAsync("HotlineDirectoryPage");
    }

    [RelayCommand]
    private async Task OpenPreparednessGuideAsync()
    {
        await NavigateToRouteAsync("PreparednessGuidePage");
    }

    [RelayCommand]
    private async Task OpenPracticeARAsync()
    {
        // AR Evacuation Practice routed directly to Camera
        await NavigateToRouteAsync("//Camera");
    }
}
