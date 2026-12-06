using Microsoft.Maui.Controls;
using RescuAR.App.ViewModels.Dashboard;

namespace RescuAR.App.Views.Dashboard;

public partial class DashboardPage : ContentPage
{
    public DashboardViewModel ViewModel { get; }

    public DashboardPage()
    {
        ViewModel = new DashboardViewModel();
        InitializeComponent();
        BindingContext = ViewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is DashboardViewModel vm)
        {
            vm.RefreshDashboard();
        }
    }

    protected override bool OnBackButtonPressed()
    {
        if (ViewModel.IsCustomizeQuickActionsVisible)
        {
            ViewModel.IsCustomizeQuickActionsVisible = false;
            return true;
        }
        if (ViewModel.IsWeatherSheetVisible)
        {
            ViewModel.IsWeatherSheetVisible = false;
            return true;
        }
        if (ViewModel.IsPopupVisible)
        {
            ViewModel.ClosePopupCommand.Execute(null);
            return true;
        }
        return base.OnBackButtonPressed();
    }
}
