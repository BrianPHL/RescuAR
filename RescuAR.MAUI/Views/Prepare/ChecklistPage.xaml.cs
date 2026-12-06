using Microsoft.Maui.Controls;
using RescuAR.App.ViewModels.Prepare;

namespace RescuAR.App.Views.Prepare
{
    public partial class ChecklistPage : ContentPage
    {
        public ChecklistViewModel ViewModel { get; }

        public ChecklistPage()
        {
            ViewModel = new ChecklistViewModel();
            InitializeComponent();
            BindingContext = ViewModel;
        }

        protected override bool OnBackButtonPressed()
        {
            if (ViewModel.IsAddModalVisible)
            {
                ViewModel.CloseAddModalCommand.Execute(null);
                return true;
            }
            return base.OnBackButtonPressed();
        }
    }
}
