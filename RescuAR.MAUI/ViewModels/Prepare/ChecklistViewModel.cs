using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Storage;

namespace RescuAR.App.ViewModels.Prepare;

public partial class ChecklistItem : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = "General";

    [ObservableProperty]
    private bool _isCompleted;
}

public partial class ChecklistViewModel : ObservableObject
{
    private List<ChecklistItem> _allMasterItems = new();

    public ObservableCollection<ChecklistItem> FilteredItems { get; } = new();

    [ObservableProperty]
    private double _progressValue = 0.6;

    [ObservableProperty]
    private int _percentReady = 60;

    [ObservableProperty]
    private string _preparedCountText = "6 of 10 items prepared";

    [ObservableProperty]
    private string _essentialsSummaryTitle = "6 of 10 essentials ready";

    [ObservableProperty]
    private string _itemsLeftText = "4 items left to prepare";

    [ObservableProperty]
    private string _selectedStatusFilter = "All";

    [ObservableProperty]
    private string _pageHeading = "Prepare your essentials";

    [ObservableProperty]
    private string _selectedCategory = "All";

    [ObservableProperty]
    private bool _isAddModalVisible = false;

    [ObservableProperty]
    private string _newItemTitle = string.Empty;

    [ObservableProperty]
    private string _newItemDescription = string.Empty;

    [ObservableProperty]
    private string _newItemCategory = "Food & Water";

    public List<string> AvailableCategories { get; } = new()
    {
        "Food & Water",
        "Medical & Safety",
        "Tools & Power",
        "Documents"
    };

    private bool _isNavigating;
    private readonly string _cachedUserId;

    public ChecklistViewModel()
    {
        _cachedUserId = RescuAR.Services.SupabaseService.Instance.Client?.Auth.CurrentUser?.Id
                        ?? Preferences.Get("CurrentUserId", "");
        InitializeItems();
        ApplyFilter();
        UpdateProgress();
    }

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

    private void InitializeItems()
    {
        _allMasterItems = new List<ChecklistItem>
        {
            new ChecklistItem { Title = "Drinking Water (3-Day Supply)", Description = "At least 1 gallon per person per day.", Category = "Food & Water", IsCompleted = Preferences.Get("item_1", true) },
            new ChecklistItem { Title = "Non-perishable Food", Description = "Canned goods, protein bars, dry snacks.", Category = "Food & Water", IsCompleted = Preferences.Get("item_2", true) },
            new ChecklistItem { Title = "First Aid Kit", Description = "Bandages, antiseptics, gauze, tape, tweezers.", Category = "Medical & Safety", IsCompleted = Preferences.Get("item_3", true) },
            new ChecklistItem { Title = "Prescription Medications", Description = "7-day essential personal medication supply.", Category = "Medical & Safety", IsCompleted = Preferences.Get("item_4", false) },
            new ChecklistItem { Title = "LED Flashlight & Batteries", Description = "Bright flashlight with spare batteries.", Category = "Tools & Power", IsCompleted = Preferences.Get("item_5", true) },
            new ChecklistItem { Title = "Power Bank (20,000 mAh)", Description = "Fully charged power bank for phone charging.", Category = "Tools & Power", IsCompleted = Preferences.Get("item_6", true) },
            new ChecklistItem { Title = "Emergency Signal Whistle", Description = "Loud whistle for rescue signaling.", Category = "Tools & Power", IsCompleted = Preferences.Get("item_7", true) },
            new ChecklistItem { Title = "Waterproof Document Folder", Description = "IDs, insurance policies, medical certificates.", Category = "Documents", IsCompleted = Preferences.Get("item_8", false) },
            new ChecklistItem { Title = "Emergency Cash & Coins", Description = "Small denominations for power outages.", Category = "Documents", IsCompleted = Preferences.Get("item_9", false) },
            new ChecklistItem { Title = "Portable AM/FM Radio", Description = "Solar or battery operated radio for updates.", Category = "Tools & Power", IsCompleted = Preferences.Get("item_10", false) }
        };
    }

    [RelayCommand]
    private void SelectCategory(string category)
    {
        SelectedCategory = category;
        ApplyFilter();
    }

    [RelayCommand]
    private void SelectStatusFilter(string filter)
    {
        SelectedStatusFilter = string.IsNullOrWhiteSpace(filter) ? "All" : filter;
        PageHeading = SelectedStatusFilter == "Needed" ? "What's still needed" : "Prepare your essentials";
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredItems.Clear();
        IEnumerable<ChecklistItem> items = _allMasterItems;

        if (SelectedStatusFilter == "Needed")
        {
            items = items.Where(x => !x.IsCompleted);
        }

        if (SelectedCategory != "All")
        {
            items = items.Where(x => x.Category.Equals(SelectedCategory, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in items)
        {
            FilteredItems.Add(item);
        }
    }

    [RelayCommand]
    private void ToggleItem(ChecklistItem item)
    {
        if (item == null) return;
        item.IsCompleted = !item.IsCompleted;
        
        int index = _allMasterItems.IndexOf(item);
        if (index >= 0)
        {
            Preferences.Set($"item_{index + 1}", item.IsCompleted);
        }

        if (SelectedStatusFilter == "Needed" && item.IsCompleted)
        {
            // Remove just this single row instead of tearing down and rebuilding the entire checklist
            FilteredItems.Remove(item);
        }

        UpdateProgress();
    }

    private void UpdateProgress()
    {
        int completedCount = _allMasterItems.Count(x => x.IsCompleted);
        int totalCount = _allMasterItems.Count;
        if (totalCount > 0)
        {
            ProgressValue = (double)completedCount / totalCount;
            PercentReady = (int)(ProgressValue * 100);
            PreparedCountText = $"{completedCount} of {totalCount} emergency kit items ready";
            EssentialsSummaryTitle = $"{completedCount} of {totalCount} essentials ready";
            int remaining = totalCount - completedCount;
            ItemsLeftText = remaining == 0
                ? "All essentials packed and ready"
                : (remaining == 1 ? "1 item left to prepare" : $"{remaining} items left to prepare");

            Preferences.Set("PASS_ChecklistScore", PercentReady);
            Preferences.Set("PASS_ChecklistCompleted", completedCount);
            Preferences.Set("PASS_ChecklistTotal", totalCount);

            if (!string.IsNullOrWhiteSpace(_cachedUserId))
            {
                Preferences.Set($"PASS_ChecklistScore_{_cachedUserId}", PercentReady);
                Preferences.Set($"PASS_ChecklistCompleted_{_cachedUserId}", completedCount);
                Preferences.Set($"PASS_ChecklistTotal_{_cachedUserId}", totalCount);
            }
        }
    }

    [RelayCommand]
    private void OpenAddModal()
    {
        NewItemTitle = string.Empty;
        NewItemDescription = string.Empty;
        NewItemCategory = "Food & Water";
        IsAddModalVisible = true;
    }

    [RelayCommand]
    private void CloseAddModal()
    {
        IsAddModalVisible = false;
    }

    [RelayCommand]
    private void SaveNewItem()
    {
        if (string.IsNullOrWhiteSpace(NewItemTitle)) return;

        var newItem = new ChecklistItem
        {
            Title = NewItemTitle.Trim(),
            Description = string.IsNullOrWhiteSpace(NewItemDescription) ? "Custom emergency item." : NewItemDescription.Trim(),
            Category = NewItemCategory,
            IsCompleted = true
        };

        _allMasterItems.Add(newItem);
        ApplyFilter();
        UpdateProgress();

        IsAddModalVisible = false;
    }

    [RelayCommand]
    private async Task DeleteItemAsync(ChecklistItem item)
    {
        if (item == null) return;

        bool confirm = false;
        if (Application.Current?.Windows.Count > 0 && Application.Current.Windows[0].Page != null)
        {
            confirm = await Application.Current.Windows[0].Page!.DisplayAlert(
                "Delete Item",
                $"Are you sure you want to delete \"{item.Title}\" from your checklist?",
                "Delete",
                "Cancel");
        }

        if (confirm)
        {
            _allMasterItems.Remove(item);
            ApplyFilter();
            UpdateProgress();
        }
    }

    [RelayCommand]
    private async Task NavigateToEvacuationCentersAsync()
    {
        if (Shell.Current != null)
        {
            await Shell.Current.GoToAsync("EvacuationCenterInfoPage");
        }
    }
}
