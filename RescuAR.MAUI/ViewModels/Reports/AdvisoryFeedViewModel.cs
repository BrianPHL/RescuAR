using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using RescuAR.App.Models;
using RescuAR.App.Services.Reports;

namespace RescuAR.App.ViewModels.Reports;

public partial class AdvisoryFeedViewModel : ObservableObject
{
    private const int InitialPageSize = 5;
    private const int ScrollBatchSize = 1;

    private readonly AdvisoryService _advisoryService;
    private readonly List<DisasterAdvisory> _loadedAdvisories = new();
    private readonly HashSet<string> _loadedIds = new(StringComparer.OrdinalIgnoreCase);
    private int _nextServerOffset;
    private bool _hasMoreFromServer = true;
    private bool _isLoadingPage;

    public ObservableCollection<DisasterAdvisory> Advisories { get; } = new();

    [ObservableProperty]
    private bool isRefreshing;
    [ObservableProperty]
    private bool isLoadingMore;
    [ObservableProperty]
    private bool hasMoreAdvisories;
    [ObservableProperty]
    private bool showAllLoadedFooter;
    [ObservableProperty]
    private string selectedFilter = "All";
    [ObservableProperty]
    private string latestWaterLevelText = "16.5 m";
    [ObservableProperty]
    private string currentAlertStatus = "Level 2 — Warning";
    [ObservableProperty]
    private string currentDateTimeText = DateTime.Now.ToString("dddd, MMMM d, yyyy • h:mm tt");
    [ObservableProperty]
    private DisasterAdvisory? selectedAdvisory = new DisasterAdvisory();
    [ObservableProperty]
    private bool isPopupVisible;

    public AdvisoryFeedViewModel()
    {
        _advisoryService = new AdvisoryService();
        _ = LoadAdvisoriesAsync();
    }

    public void StartUpdates()
    {
        CurrentDateTimeText = DateTime.Now.ToString("dddd, MMMM d, yyyy • h:mm tt");
        StartClockTicker();
        try
        {
            RealtimeAdvisoryManager.OnNewAdvisoryPushed -= HandleNewAdvisoryPushed;
            RealtimeAdvisoryManager.OnNewAdvisoryPushed += HandleNewAdvisoryPushed;
            RealtimeAdvisoryManager.StartRealtimeListener();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AdvisoryFeedViewModel listener init warning: {ex.Message}");
        }
    }

    public void StopUpdates()
    {
        try
        {
            _clockTimer?.Stop();
            RealtimeAdvisoryManager.OnNewAdvisoryPushed -= HandleNewAdvisoryPushed;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AdvisoryFeedViewModel stop updates warning: {ex.Message}");
        }
    }

    private void HandleNewAdvisoryPushed(DisasterAdvisory newAdvisory)
    {
        if (newAdvisory == null) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                SelectedAdvisory = newAdvisory;
                IsPopupVisible = true;
                _ = LoadAdvisoriesAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HandleNewAdvisoryPushed error: {ex.Message}");
            }
        });
    }

    private IDispatcherTimer? _clockTimer;

    private void StartClockTicker()
    {
        try
        {
            if (_clockTimer != null)
            {
                if (!_clockTimer.IsRunning) _clockTimer.Start();
                return;
            }
            _clockTimer = Application.Current?.Dispatcher?.CreateTimer();
            if (_clockTimer != null)
            {
                _clockTimer.Interval = TimeSpan.FromSeconds(30);
                _clockTimer.Tick += (s, e) =>
                {
                    try
                    {
                        CurrentDateTimeText = DateTime.Now.ToString("dddd, MMMM d, yyyy • h:mm tt");
                    }
                    catch
                    {
                    }
                };
                _clockTimer.Start();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StartClockTicker error: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RefreshAdvisoriesAsync()
    {
        IsRefreshing = true;
        await LoadAdvisoriesAsync();
        IsRefreshing = false;
    }

    private async Task LoadAdvisoriesAsync()
    {
        if (_isLoadingPage) return;
        _isLoadingPage = true;
        try
        {
            var (items, hasMore, _) = await Task.Run(() => _advisoryService.GetAdvisoriesPageAsync(0, InitialPageSize));

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                _loadedAdvisories.Clear();
                _loadedIds.Clear();
                Advisories.Clear();

                foreach (var item in items)
                {
                    if (item is null) continue;
                    if (!string.IsNullOrWhiteSpace(item.Id) && !_loadedIds.Add(item.Id)) continue;
                    _loadedAdvisories.Add(item);
                    if (MatchesFilter(item))
                    {
                        Advisories.Add(item);
                    }
                }

                _nextServerOffset = items.Count;
                _hasMoreFromServer = hasMore;
                HasMoreAdvisories = _hasMoreFromServer;
                ShowAllLoadedFooter = !_hasMoreFromServer && Advisories.Count > 0;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"LoadAdvisoriesAsync error: {ex.Message}");
        }
        finally
        {
            _isLoadingPage = false;
        }
    }

    [RelayCommand]
    public async Task LoadNextAdvisoryAsync()
    {
        if (_isLoadingPage || !_hasMoreFromServer) return;
        _isLoadingPage = true;
        IsLoadingMore = true;

        try
        {
            const int maxFilterProbes = 10;
            int probes = 0;

            while (_hasMoreFromServer && probes < maxFilterProbes)
            {
                probes++;
                int offset = _nextServerOffset;
                var (items, hasMore, _) = await Task.Run(() => _advisoryService.GetAdvisoriesPageAsync(offset, ScrollBatchSize));

                _nextServerOffset += items.Count;
                _hasMoreFromServer = hasMore && items.Count > 0;

                if (items.Count == 0)
                {
                    _hasMoreFromServer = false;
                    break;
                }

                bool appendedVisibleItem = false;
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    foreach (var item in items)
                    {
                        if (item is null) continue;
                        if (!string.IsNullOrWhiteSpace(item.Id) && !_loadedIds.Add(item.Id)) continue;
                        _loadedAdvisories.Add(item);
                        if (MatchesFilter(item))
                        {
                            Advisories.Add(item);
                            appendedVisibleItem = true;
                        }
                    }

                    HasMoreAdvisories = _hasMoreFromServer;
                    ShowAllLoadedFooter = !_hasMoreFromServer && Advisories.Count > 0;
                });

                if (appendedVisibleItem)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"LoadNextAdvisoryAsync error: {ex.Message}");
        }
        finally
        {
            IsLoadingMore = false;
            HasMoreAdvisories = _hasMoreFromServer;
            ShowAllLoadedFooter = !_hasMoreFromServer && Advisories.Count > 0;
            _isLoadingPage = false;
        }
    }

    [RelayCommand]
    private void SelectFilter(string filter)
    {
        SelectedFilter = filter;
        ApplyFilter();
    }

    private bool MatchesFilter(DisasterAdvisory item) => SelectedFilter switch
    {
        "Critical" =>
            item.DisplayAlertLevel.Equals("Critical", StringComparison.OrdinalIgnoreCase) ||
            item.DisplayAlertLevel.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
            item.DisplayAlertLevel.Equals("High", StringComparison.OrdinalIgnoreCase),
        "Standby" =>
            item.DisplayAlertLevel.Equals("Standby", StringComparison.OrdinalIgnoreCase) ||
            item.DisplayAlertLevel.Equals("Low", StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    private void ApplyFilter()
    {
        try
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    var filtered = _loadedAdvisories.Where(x => x != null && MatchesFilter(x)).ToList();

                    if (Advisories.Count == filtered.Count && Advisories.SequenceEqual(filtered))
                    {
                        return;
                    }

                    Advisories.Clear();
                    foreach (var item in filtered)
                    {
                        Advisories.Add(item);
                    }

                    ShowAllLoadedFooter = !_hasMoreFromServer && Advisories.Count > 0;

                    if (Advisories.Count == 0 && _hasMoreFromServer)
                    {
                        _ = LoadNextAdvisoryAsync();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"ApplyFilter inner error: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ApplyFilter dispatch error: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ShowAdvisoryDetail(DisasterAdvisory advisory)
    {
        if (advisory != null)
        {
            SelectedAdvisory = advisory;
            IsPopupVisible = true;
        }
    }

    [RelayCommand]
    private void ClosePopup()
    {
        IsPopupVisible = false;
        try
        {
            RealtimeAdvisoryManager.StopAlarmAudio();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StopAlarmAudio error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task OpenTranslationMenuAsync()
    {
        try
        {
            if (SelectedAdvisory == null || Shell.Current == null) return;

            string result = await Shell.Current.DisplayActionSheet("Translation", "Cancel", null, "English", "Tagalog");
            if (result == "Tagalog")
            {
                SelectedAdvisory.SetLanguage(true);
            }
            else if (result == "English")
            {
                SelectedAdvisory.SetLanguage(false);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OpenTranslationMenu error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task GoToAdvisoriesFeedAsync()
    {
        IsPopupVisible = false;
        try
        {
            if (Shell.Current != null)
            {
                await Shell.Current.GoToAsync("AdvisoryFeedPage");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GoToAdvisoriesFeed error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task NavigateToEvacuationCentersAsync(string? emergencyType = "flood")
    {
        try
        {
            if (Shell.Current != null)
            {
                var param = string.IsNullOrWhiteSpace(emergencyType) ? "flood" : emergencyType;
                await Shell.Current.GoToAsync($"EvacuationCenterInfoPage?type={Uri.EscapeDataString(param)}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"NavigateToEvacuationCenters error: {ex.Message}");
        }
    }

    [ObservableProperty]
    private int unreadNotificationsCount = 2;

    [RelayCommand]
    private async Task OpenNotificationsAsync()
    {
        try
        {
            UnreadNotificationsCount = 0;
            if (Shell.Current != null)
            {
                await Shell.Current.GoToAsync("NotificationsPage");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OpenNotifications error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task BackAsync()
    {
        try
        {
            if (Shell.Current != null)
            {
                await Shell.Current.GoToAsync("..");
            }
        }
        catch
        {
            try
            {
                if (Shell.Current != null)
                {
                    await Shell.Current.GoToAsync("//Home");
                }
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private async Task GoBackAsync() => await BackAsync();
}
