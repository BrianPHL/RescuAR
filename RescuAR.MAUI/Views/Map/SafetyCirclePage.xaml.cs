using Microsoft.Maui.Controls;
using RescuAR.App.ViewModels.Map;

namespace RescuAR.App.Views.Map
{
    public partial class SafetyCirclePage : ContentPage
    {
        private Window? mapWindow;
        private bool pageVisible;
        public SafetyCircleViewModel ViewModel { get; }

        public SafetyCirclePage(SafetyCircleViewModel viewModel)
        {
            ViewModel = viewModel;
            InitializeComponent();
            BindingContext = ViewModel;
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            pageVisible = true;
            mapWindow = Window;
            if (mapWindow is not null)
            {
                mapWindow.Stopped += MapWindowStopped;
                mapWindow.Resumed += MapWindowResumed;
            }

            if (BindingContext is SafetyCircleViewModel vm)
            {
                _ = InitializeAndLoadAsync(vm);
            }
        }

        private async Task InitializeAndLoadAsync(SafetyCircleViewModel vm)
        {
            var mapTask = vm.InitializeMapAsync(MapControl);
            var circlesTask = pageVisible ? vm.LoadMyCirclesAsync(force: false) : Task.CompletedTask;
            await Task.WhenAll(mapTask, circlesTask);
        }

        protected override void OnDisappearing()
        {
            pageVisible = false;
            ViewModel.DeactivateMap();
            if (mapWindow is not null)
            {
                mapWindow.Stopped -= MapWindowStopped;
                mapWindow.Resumed -= MapWindowResumed;
                mapWindow = null;
            }
            base.OnDisappearing();
        }

        private void MapWindowStopped(object? sender, EventArgs args) => ViewModel.DeactivateMap();
        private async void MapWindowResumed(object? sender, EventArgs args)
        {
            if (pageVisible) await ViewModel.InitializeMapAsync(MapControl);
        }

        protected override bool OnBackButtonPressed()
        {
            if (ViewModel.IsDeleteConfirmPopupVisible)
            {
                ViewModel.CancelDeleteCircleCommand.Execute(null);
                return true;
            }
            if (ViewModel.IsCreatedCirclePopupOpen)
            {
                ViewModel.CloseCreatedCirclePopupCommand.Execute(null);
                return true;
            }
            if (ViewModel.IsTutorialPopupVisible)
            {
                ViewModel.CloseTutorialCommand.Execute(null);
                return true;
            }
            if (ViewModel.IsMapTypeSheetOpen)
            {
                ViewModel.ToggleMapTypeSheetCommand.Execute(null);
                return true;
            }
            if (ViewModel.IsCircleDropdownOpen)
            {
                ViewModel.ToggleCircleDropdownCommand.Execute(null);
                return true;
            }
            return base.OnBackButtonPressed();
        }
    }
}
