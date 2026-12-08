using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Devices.Sensors;
using Microsoft.Maui.Storage;

using RescuAR.App.Services.Authentication;

using RescuAR.MAUI;
using RescuAR.MAUI.Services.Navigation;

namespace RescuAR.App.ViewModels.Authentication
{
    public enum PermissionStep
    {
        Camera = 0,
        Location = 1,
        MotionAndOrientation = 2,
        Notifications = 3
    }

    public partial class PermissionsViewModel : ObservableObject
    {
        private readonly IServiceProvider _serviceProvider;

        // Crisp SVG vector paths for each permission onboarding step
        private const string CameraWatermark = "M12,17.5C10.07,17.5 8.5,15.93 8.5,14C8.5,12.07 10.07,10.5 12,10.5C13.93,10.5 15.5,12.07 15.5,14C15.5,15.93 13.93,17.5 12,17.5M9,2L7.17,4H4A2,2 0 0,0 2,6V20A2,2 0 0,0 4,22H20A2,2 0 0,0 22,20V6A2,2 0 0,0 20,4H16.83L15,2H9M12,7A7,7 0 0,1 19,14A7,7 0 0,1 12,21A7,7 0 0,1 5,14A7,7 0 0,1 12,7Z";
        private const string LocationWatermark = "M12,2C8.13,2 5,5.13 5,9C5,14.25 12,22 12,22C12,22 19,14.25 19,9C19,5.13 15.87,2 12,2M12,11.5A2.5,2.5 0 0,1 9.5,9A2.5,2.5 0 0,1 12,6.5A2.5,2.5 0 0,1 14.5,9A2.5,2.5 0 0,1 12,11.5Z";
        private const string GyroscopeWatermark = "M12,2A10,10 0 1,0 22,12A10,10 0 0,0 12,2M14.19,14.19L6,18L9.81,9.81L18,6L14.19,14.19M12,10.9A1.1,1.1 0 1,0 13.1,12A1.1,1.1 0 0,0 12,10.9Z";
        private const string NotificationWatermark = "M12,22A2,2 0 0,0 14,20H10A2,2 0 0,0 12,22M18,16V11C18,7.93 16.36,5.36 13.5,4.68V4A1.5,1.5 0 0,0 12,2.5A1.5,1.5 0 0,0 10.5,4V4.68C7.63,5.36 6,7.92 6,11V16L4,18V19H20V18L18,16Z";

        private static readonly PathGeometryConverter GeometryConverter = new();

        private static Geometry? ParseGeometry(string pathData)
        {
            try
            {
                return (Geometry?)GeometryConverter.ConvertFromInvariantString(pathData);
            }
            catch
            {
                return null;
            }
        }

        [ObservableProperty]
        private PermissionStep _currentStep = PermissionStep.Camera;

        [ObservableProperty]
        private string _subHeader = "RescuAR needs access to your";

        [ObservableProperty]
        private string _title = "Camera";

        [ObservableProperty]
        private string _description = "Augmented Reality uses your camera to guide you to verified evacuation centers during emergencies.";

        [ObservableProperty]
        private string _actionButtonText = "Allow Camera Access";

        [ObservableProperty]
        private string _watermarkPath = CameraWatermark;

        [ObservableProperty]
        private Geometry? _watermarkGeometry = ParseGeometry(CameraWatermark);

        [ObservableProperty]
        private string _stepProgressText = "Step 1 of 4";

        [ObservableProperty]
        private bool _isBusy = false;

        public bool IsNotBusy => !IsBusy;

        partial void OnIsBusyChanged(bool value)
        {
            OnPropertyChanged(nameof(IsNotBusy));
        }

        public PermissionsViewModel(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            UpdateStepUI();
        }

        private void UpdateStepUI()
        {
            switch (CurrentStep)
            {
                case PermissionStep.Camera:
                    SubHeader = "RescuAR needs access to your";
                    Title = "Camera";
                    Description = "Augmented Reality uses your camera to guide you to verified evacuation centers during emergencies.";
                    ActionButtonText = "Allow Camera Access";
                    WatermarkPath = CameraWatermark;
                    WatermarkGeometry = ParseGeometry(CameraWatermark);
                    StepProgressText = "Step 1 of 4";
                    break;

                case PermissionStep.Location:
                    SubHeader = "RescuAR needs access to your";
                    Title = "Location";
                    Description = "Location is used to determine safe routes and nearby evacuation centers. Required for navigation accuracy.";
                    ActionButtonText = "Allow Location Access";
                    WatermarkPath = LocationWatermark;
                    WatermarkGeometry = ParseGeometry(LocationWatermark);
                    StepProgressText = "Step 2 of 4";
                    break;

                case PermissionStep.MotionAndOrientation:
                    SubHeader = "RescuAR needs access to your";
                    Title = "Motion & Orientation";
                    Description = "Motion sensors align AR guidance with your real-world surroundings for accurate directional instructions.";
                    ActionButtonText = "Allow Motion & Orientation Access";
                    WatermarkPath = GyroscopeWatermark;
                    WatermarkGeometry = ParseGeometry(GyroscopeWatermark);
                    StepProgressText = "Step 3 of 4";
                    break;

                case PermissionStep.Notifications:
                    SubHeader = "RescuAR needs to enable your";
                    Title = "Notifications";
                    Description = "Receive verified earthquake alerts and safety updates in real time. Internet required.";
                    ActionButtonText = "Enable Notifications";
                    WatermarkPath = NotificationWatermark;
                    WatermarkGeometry = ParseGeometry(NotificationWatermark);
                    StepProgressText = "Step 4 of 4";
                    break;
            }
        }

        [RelayCommand]
        private async Task RequestCurrentPermissionAsync()
        {
            if (IsBusy) return;
            IsBusy = true;

            try
            {
                switch (CurrentStep)
                {
                    case PermissionStep.Camera:
                        await RequestCameraPermissionAsync();
                        break;

                    case PermissionStep.Location:
                        await RequestLocationPermissionAsync();
                        break;

                    case PermissionStep.MotionAndOrientation:
                        await RequestMotionPermissionAsync();
                        break;

                    case PermissionStep.Notifications:
                        await RequestNotificationsPermissionAsync();
                        break;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Permissions] Error requesting permission: {ex.Message}");
            }
            finally
            {
                IsBusy = false;
                AdvanceToNextStep();
            }
        }

        [RelayCommand]
        private void SkipCurrentPermission()
        {
            AdvanceToNextStep();
        }

        private async Task RequestCameraPermissionAsync()
        {
            var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
            if (status != PermissionStatus.Granted)
            {
                await Permissions.RequestAsync<Permissions.Camera>();
            }
        }

        private async Task RequestLocationPermissionAsync()
        {
            var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            if (status != PermissionStatus.Granted)
            {
                await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            }

#if ANDROID
            try
            {
                var context = Android.App.Application.Context;
                var locationManager = (Android.Locations.LocationManager?)context.GetSystemService(Android.Content.Context.LocationService);
                bool isGpsEnabled = false;
                if (locationManager != null)
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(28))
                    {
                        isGpsEnabled = locationManager.IsLocationEnabled;
                    }
                    else
                    {
                        isGpsEnabled = locationManager.IsProviderEnabled(Android.Locations.LocationManager.GpsProvider)
                                    || locationManager.IsProviderEnabled(Android.Locations.LocationManager.NetworkProvider);
                    }
                }

                if (!isGpsEnabled)
                {
                    var intent = new Android.Content.Intent(Android.Provider.Settings.ActionLocationSourceSettings);
                    intent.AddFlags(Android.Content.ActivityFlags.NewTask);
                    context.StartActivity(intent);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Permissions] Failed to launch Location Settings: {ex.Message}");
            }
#endif

            // Warm up Geolocation service
            _ = Task.Run(async () =>
            {
                try
                {
                    await Geolocation.Default.GetLocationAsync(new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(5)));
                }
                catch { }
            });
        }

        private async Task RequestMotionPermissionAsync()
        {
            try
            {
                // Verify and initialize motion & orientation sensors (Compass, Gyroscope/Orientation)
                if (Compass.Default.IsSupported && !Compass.Default.IsMonitoring)
                {
                    Compass.Default.Start(SensorSpeed.UI);
                    await Task.Delay(100);
                    Compass.Default.Stop();
                }

                if (OrientationSensor.Default.IsSupported)
                {
                    using IDisposable orientationLease =
                        SharedMotionSensorLeaseManager.AcquireOrientation(
                            nameof(PermissionsViewModel),
                            static (_, _) => { },
                            SensorSpeed.UI);

                    await Task.Delay(100);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Permissions] Motion sensor check: {ex.Message}");
            }
        }

        private async Task RequestNotificationsPermissionAsync()
        {
            var status = await Permissions.CheckStatusAsync<Permissions.PostNotifications>();
            if (status != PermissionStatus.Granted)
            {
                await Permissions.RequestAsync<Permissions.PostNotifications>();
            }
        }

        private void AdvanceToNextStep()
        {
            if (CurrentStep < PermissionStep.Notifications)
            {
                CurrentStep++;
                UpdateStepUI();
            }
            else
            {
                CompletePermissionsFlow();
            }
        }

        private async void CompletePermissionsFlow()
        {
            Preferences.Default.Set("HasCompletedPermissions", true);
            try { await AuthenticationNavigation.CompletePermissionsAsync(_serviceProvider); }
            catch (Exception)
            {
                if (AuthenticationNavigation.RootPage is { } page)
                    await page.DisplayAlert("Sign-in incomplete", "Your account could not be loaded. Reopen the app to retry.", "OK");
            }
        }
    }
}
