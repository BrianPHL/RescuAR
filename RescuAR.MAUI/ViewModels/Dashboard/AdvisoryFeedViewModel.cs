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

namespace RescuAR.App.ViewModels.Dashboard
{
    public partial class CategoryChipItem : ObservableObject
    {
        [ObservableProperty]
        private string name = string.Empty;

        [ObservableProperty]
        private bool isSelected;

        public string BgColor => IsSelected ? "#0A8491" : "#FFFFFF";
        public string TextColor => IsSelected ? "#FFFFFF" : "#000000";
        public string BorderColor => IsSelected ? "#0A8491" : "#E5E5EA";

        partial void OnIsSelectedChanged(bool value)
        {
            OnPropertyChanged(nameof(BgColor));
            OnPropertyChanged(nameof(TextColor));
            OnPropertyChanged(nameof(BorderColor));
        }
    }

    public partial class AdvisoryFeedViewModel : ObservableObject
    {
        private const int InitialPageSize = 5;
        private const int ScrollBatchSize = 1;

        private readonly AdvisoryService _advisoryService;
        private readonly HashSet<string> _loadedIds = new(StringComparer.OrdinalIgnoreCase);
        private int _nextServerOffset;
        private bool _hasMoreFromServer = true;
        private bool _isLoadingPage;

        [ObservableProperty]
        private string selectedCategory = "All";

        [ObservableProperty]
        private string selectedStatus = "All";

        [ObservableProperty]
        private string lastUpdatedText = "Last updated just now";

        [ObservableProperty]
        private bool isLoadingMore;

        public ObservableCollection<CategoryChipItem> CategoryChips { get; } = new();
        public ObservableCollection<CategoryChipItem> StatusChips { get; } = new();
        public ObservableCollection<DisasterAdvisory> DisplayedAdvisories { get; } = new();

        public AdvisoryFeedViewModel() : this(new AdvisoryService())
        {
        }

        public AdvisoryFeedViewModel(AdvisoryService advisoryService)
        {
            _advisoryService = advisoryService;

            InitializeFilterChips();
            _ = LoadAdvisoriesAsync();
        }

        private void InitializeFilterChips()
        {
            CategoryChips.Clear();
            var categories = new[] { "All", "Earthquake", "Typhoon", "Flood", "Advisory" };
            foreach (var cat in categories)
            {
                CategoryChips.Add(new CategoryChipItem { Name = cat, IsSelected = cat == "All" });
            }

            StatusChips.Clear();
            var statuses = new[] { "All", "Active", "Cleared" };
            foreach (var stat in statuses)
            {
                StatusChips.Add(new CategoryChipItem { Name = stat, IsSelected = stat == "All" });
            }
        }

        private bool MatchesCategory(DisasterAdvisory item)
        {
            if (string.IsNullOrWhiteSpace(SelectedCategory) ||
                SelectedCategory.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return string.Equals(item.Category, SelectedCategory, StringComparison.OrdinalIgnoreCase);
        }

        [RelayCommand]
        public async Task LoadAdvisoriesAsync()
        {
            if (_isLoadingPage) return;
            _isLoadingPage = true;
            try
            {
                var (items, hasMore, _) = await Task.Run(() => _advisoryService.GetAdvisoriesPageAsync(0, InitialPageSize));
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    _loadedIds.Clear();
                    DisplayedAdvisories.Clear();
                    foreach (var item in items)
                    {
                        if (item is null) continue;
                        if (!string.IsNullOrWhiteSpace(item.Id) && !_loadedIds.Add(item.Id)) continue;
                        if (MatchesCategory(item))
                        {
                            DisplayedAdvisories.Add(item);
                        }
                    }
                    _nextServerOffset = items.Count;
                    _hasMoreFromServer = hasMore;
                });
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
                const int maxProbes = 10;
                int probes = 0;
                while (_hasMoreFromServer && probes < maxProbes)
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

                    bool added = false;
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        foreach (var item in items)
                        {
                            if (item is null) continue;
                            if (!string.IsNullOrWhiteSpace(item.Id) && !_loadedIds.Add(item.Id)) continue;
                            if (MatchesCategory(item))
                            {
                                DisplayedAdvisories.Add(item);
                                added = true;
                            }
                        }
                    });
                    if (added) break;
                }
            }
            finally
            {
                IsLoadingMore = false;
                _isLoadingPage = false;
            }
        }

        [RelayCommand]
        private async Task SelectCategoryAsync(string categoryName)
        {
            if (string.IsNullOrWhiteSpace(categoryName)) return;

            SelectedCategory = categoryName;
            foreach (var chip in CategoryChips)
            {
                chip.IsSelected = chip.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase);
            }
            await LoadAdvisoriesAsync();
        }

        [RelayCommand]
        private async Task SelectStatusAsync(string statusName)
        {
            if (string.IsNullOrWhiteSpace(statusName)) return;

            SelectedStatus = statusName;
            foreach (var chip in StatusChips)
            {
                chip.IsSelected = chip.Name.Equals(statusName, StringComparison.OrdinalIgnoreCase);
            }
            await LoadAdvisoriesAsync();
        }

        [ObservableProperty]
        private int unreadNotificationsCount = 0;

        [RelayCommand]
        private async Task BackAsync() => await GoBackAsync();

        [RelayCommand]
        private async Task GoBackAsync()
        {
            if (Shell.Current != null)
            {
                await Shell.Current.GoToAsync("..");
            }
        }

        [RelayCommand]
        private async Task ViewDetailsAsync(DisasterAdvisory advisory)
        {
            if (advisory == null || Shell.Current == null) return;

            await Shell.Current.DisplayAlert(
                advisory.Title,
                $"Affected Area: {advisory.DisplayAffectedArea}\nMessage: {advisory.DisplayMessage}\nAlert Level: {advisory.DisplayAlertLevel}",
                "OK");
        }

        [RelayCommand]
        private async Task OpenNotificationsAsync()
        {
            if (Shell.Current != null)
            {
                await Shell.Current.DisplayAlert(
                    "Advisory Notifications",
                    "Push notifications for real-time disaster advisories are ACTIVE.",
                    "OK");
            }
        }
    }
}
