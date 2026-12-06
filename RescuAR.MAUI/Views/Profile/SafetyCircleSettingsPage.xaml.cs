using System.ComponentModel;
using RescuAR.App.ViewModels.Profile;

namespace RescuAR.App.Views.Profile;

public partial class SafetyCircleSettingsPage : ContentPage
{
    public SafetyCircleSettingsViewModel ViewModel { get; } = new();

    public SafetyCircleSettingsPage()
    {
        InitializeComponent();
        BindingContext = ViewModel;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SafetyCircleSettingsViewModel.IsCircleSelectedModalVisible) &&
            ViewModel.IsCircleSelectedModalVisible &&
            CircleSelectedCard != null)
        {
            CircleSelectedCard.Scale = 0.90;
            CircleSelectedCard.Opacity = 0;
            await Task.WhenAll(
                CircleSelectedCard.ScaleTo(1.0, 160, Easing.CubicOut),
                CircleSelectedCard.FadeTo(1.0, 140, Easing.CubicOut));
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await ViewModel.LoadCircleDataAsync();
    }

    protected override void OnDisappearing()
    {
        ViewModel.Stop();
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (ViewModel.IsCircleSelectedModalVisible)
        {
            ViewModel.CloseCircleSelectedModalCommand.Execute(null);
            return true;
        }
        if (ViewModel.IsDeleteModalVisible)
        {
            ViewModel.CancelDeleteCommand.Execute(null);
            return true;
        }
        return base.OnBackButtonPressed();
    }
}
