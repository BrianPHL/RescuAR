using Microsoft.Maui.Controls;
using RescuAR.App.ViewModels.Reports;

namespace RescuAR.App.Views.Reports;

public partial class AdvisoryFeedPage : ContentPage
{
    public AdvisoryFeedViewModel ViewModel { get; }

    public AdvisoryFeedPage(AdvisoryFeedViewModel viewModel)
    {
        ViewModel = viewModel ?? new AdvisoryFeedViewModel();
        InitializeComponent();
        BindingContext = ViewModel;
    }

    public AdvisoryFeedPage() : this(new AdvisoryFeedViewModel())
    {
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        ViewModel.StartUpdates();
    }

    protected override void OnDisappearing()
    {
        ViewModel.StopUpdates();
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (ViewModel.IsPopupVisible)
        {
            ViewModel.ClosePopupCommand.Execute(null);
            return true;
        }
        return base.OnBackButtonPressed();
    }
}
