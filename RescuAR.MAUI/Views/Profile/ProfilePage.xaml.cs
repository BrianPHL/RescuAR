using Microsoft.Maui.Controls;
using Microsoft.Extensions.DependencyInjection;
using RescuAR.App.Views.Authentication;
using RescuAR.App.ViewModels.Profile;
using System;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace RescuAR.App.Views.Profile
{
    public partial class ProfilePage : ContentPage
    {
        public ProfilePage()
        {
            InitializeComponent();
            BindingContext = new ProfileViewModel();
        }

        private bool appeared;
        private bool _isNavigating;

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            if (!appeared) { appeared = true; return; }
            if (BindingContext is ProfileViewModel model) await model.RefreshProfileAsync();
        }

        private async Task NavigateSubpageAsync(string route)
        {
            if (_isNavigating || Shell.Current == null) return;
            _isNavigating = true;
            try
            {
                await Shell.Current.GoToAsync(route);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Profile navigation error ({route}): {ex.Message}");
            }
            finally
            {
                await System.Threading.Tasks.Task.Delay(180);
                _isNavigating = false;
            }
        }

        private async void OnPersonalInformationTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(PersonalInformationPage));
        }

        private async void OnHealthInformationTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(HealthInformationPage));
        }

        private async void OnSafetyCircleTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(SafetyCircleSettingsPage));
        }

        private async void OnEmergencyContactsTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(EmergencyContactsPage));
        }

        private async void OnAppSettingsTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(AppSettingsPage));
        }

        private async void OnHelpCenterTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(HelpCenterPage));
        }

        private async void OnPrivacyPolicyTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(PrivacyPolicyPage));
        }

        private async void OnTermsConditionsTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(TermsConditionsPage));
        }

        private async void OnSystemInformationTapped(object sender, EventArgs e)
        {
            await NavigateSubpageAsync(nameof(SystemInformationPage));
        }

        private async void OnSignOutClicked(object? sender, EventArgs e)
        {
            bool confirm = await DisplayAlert("Sign Out", "Are you sure you want to sign out?", "Yes", "No");
            if (confirm)
            {
                Preferences.Default.Set("IsLoggedIn", false);

                try
                {
                    var authService = Application.Current?.Handler?.MauiContext?.Services.GetService<RescuAR.App.Services.Authentication.AuthenticationService>();
                    if (authService != null)
                    {
                        await authService.SignOutAsync();
                    }
                }
                catch { }

                var loginPage = Application.Current?.Handler?.MauiContext?.Services.GetRequiredService<LoginPage>();
                if (loginPage != null && Application.Current?.Windows.Count > 0)
                {
                    Application.Current.Windows[0].Page = new NavigationPage(loginPage);
                }
            }
        }
    }
}
