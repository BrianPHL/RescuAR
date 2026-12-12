using RescuAR.App.ViewModels.Authentication;

namespace RescuAR.App.Views.Authentication;

public partial class LoginPage : ContentPage
{
    public LoginPage(LoginViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    protected override void OnDisappearing()
    {
        // Only cancel recovery if the user actually navigated to another page (not when
        // switching to Gmail to copy the 6-digit recovery code).
        if (BindingContext is LoginViewModel model &&
            (!model.IsResetPasswordModalVisible || model.ResetStep != 2))
        {
            model.CancelPasswordReset();
        }
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (BindingContext is LoginViewModel { IsResetPasswordModalVisible: true } model)
        {
            model.CancelPasswordReset();
            return true;
        }
        return base.OnBackButtonPressed();
    }
}
