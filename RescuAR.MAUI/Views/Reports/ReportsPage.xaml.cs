using Microsoft.Maui.Controls;
using RescuAR.App.Services.Reports;
using RescuAR.App.ViewModels.Reports;

namespace RescuAR.App.Views.Reports
{
    public partial class ReportsPage : ContentPage
    {
        public ReportsViewModel ViewModel { get; }

        public ReportsPage(ReportsViewModel viewModel)
        {
            ViewModel = viewModel;
            InitializeComponent();
            BindingContext = ViewModel;
        }

        public ReportsPage() : this(new ReportsViewModel(new CommunityReportService(), new OsmGeocodingService()))
        {
        }

        protected override void OnDisappearing()
        {
            ViewModel.ConnectivityStatus.StopMonitoring();
            ViewModel.PauseReportWork();
            base.OnDisappearing();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            ViewModel.ConnectivityStatus.StartMonitoring();
            ViewModel.ResumeReportWork();
            if (BindingContext is ReportsViewModel vm)
            {
                _ = vm.LoadReportsIfStaleAsync();
            }
        }

        protected override bool OnBackButtonPressed()
        {
            if (ViewModel.IsMapPickerVisible)
            {
                ViewModel.CloseMapPickerCommand.Execute(null);
                return true;
            }
            if (ViewModel.IsCreateModalVisible)
            {
                ViewModel.CloseCreateModalCommand.Execute(null);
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
}
