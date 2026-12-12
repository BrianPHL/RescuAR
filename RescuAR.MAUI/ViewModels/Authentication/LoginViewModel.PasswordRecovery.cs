using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RescuAR.App.Services.Authentication;

namespace RescuAR.App.ViewModels.Authentication;

public partial class LoginViewModel
{
    private readonly PasswordRecoveryFlow passwordRecovery = new(new MauiPasswordRecoveryFactory());
    private long resetOperation;
    private CancellationTokenSource? resetCooldownCts;

    [ObservableProperty] private bool isResetPasswordModalVisible;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetEmailStep), nameof(IsResetCodeStep))]
    private int resetStep = 1;
    [ObservableProperty] private string resetEmail = string.Empty;
    [ObservableProperty] private string resetOtpCode = string.Empty;
    [ObservableProperty] private string resetNewPassword = string.Empty;
    [ObservableProperty] private string resetConfirmPassword = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResetError))]
    private string resetErrorMessage = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResetStatus))]
    private string resetStatusMessage = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetNotLoading), nameof(CanResendResetCode))]
    private bool isResetLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetEmailStep), nameof(IsResetCodeStep))]
    private bool isResetSuccess;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResendResetCode), nameof(ResendResetButtonText))]
    private int resetResendCooldownSeconds;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetNewPasswordHidden))]
    private bool isResetNewPasswordVisible;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetConfirmPasswordHidden))]
    private bool isResetConfirmPasswordVisible;

    [ObservableProperty] private bool resetHasMinLength;
    [ObservableProperty] private bool resetHasUpperCase;
    [ObservableProperty] private bool resetHasDigit;
    [ObservableProperty] private bool resetHasSpecialChar;

    public bool HasResetError => !string.IsNullOrEmpty(ResetErrorMessage);
    public bool HasResetStatus => !string.IsNullOrEmpty(ResetStatusMessage);
    public bool IsResetNotLoading => !IsResetLoading;
    public bool IsResetEmailStep => ResetStep == 1 && !IsResetSuccess;
    public bool IsResetCodeStep => ResetStep == 2 && !IsResetSuccess;
    public bool IsResetNewPasswordHidden => !IsResetNewPasswordVisible;
    public bool IsResetConfirmPasswordHidden => !IsResetConfirmPasswordVisible;
    public bool CanResendResetCode => !IsResetLoading && ResetResendCooldownSeconds <= 0;
    public string ResendResetButtonText => ResetResendCooldownSeconds > 0
        ? $"Resend code in {ResetResendCooldownSeconds}s"
        : "Resend recovery code";

    partial void OnResetNewPasswordChanged(string value)
    {
        value ??= string.Empty;
        ResetHasMinLength = value.Length >= AuthenticationFormPolicy.MinimumPasswordLength;
        ResetHasUpperCase = AuthenticationFormPolicy.HasUppercase(value);
        ResetHasDigit = AuthenticationFormPolicy.HasDigit(value);
        ResetHasSpecialChar = AuthenticationFormPolicy.HasSpecialCharacter(value);
    }

    [RelayCommand]
    private void ToggleResetNewPasswordVisibility() => IsResetNewPasswordVisible = !IsResetNewPasswordVisible;

    [RelayCommand]
    private void ToggleResetConfirmPasswordVisibility() => IsResetConfirmPasswordVisible = !IsResetConfirmPasswordVisible;

    [RelayCommand]
    private void OpenResetPasswordModal()
    {
        if (IsLoading) return;
        CancelPasswordReset();
        ResetEmail = Email ?? string.Empty;
        IsResetPasswordModalVisible = true;
    }

    [RelayCommand]
    private void CloseResetPasswordModal() => CancelPasswordReset();

    [RelayCommand]
    private void BackToResetEmailStep()
    {
        if (IsResetLoading) return;
        ResetStep = 1;
        ResetOtpCode = string.Empty;
        ResetErrorMessage = string.Empty;
        ResetStatusMessage = string.Empty;
    }

    public void CancelPasswordReset()
    {
        Interlocked.Increment(ref resetOperation);
        StopResetCooldown();
        passwordRecovery.Cancel();
        IsResetPasswordModalVisible = false;
        IsResetLoading = false;
        IsResetSuccess = false;
        ResetStep = 1;
        ResetEmail = string.Empty;
        ResetOtpCode = string.Empty;
        ResetNewPassword = string.Empty;
        ResetConfirmPassword = string.Empty;
        ResetErrorMessage = string.Empty;
        ResetStatusMessage = string.Empty;
        IsResetNewPasswordVisible = false;
        IsResetConfirmPasswordVisible = false;
    }

    private void StartResetCooldown(int seconds)
    {
        StopResetCooldown();
        var cts = new CancellationTokenSource();
        resetCooldownCts = cts;
        ResetResendCooldownSeconds = seconds;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int remaining = seconds; remaining > 0; remaining--)
                {
                    MainThread.BeginInvokeOnMainThread(() => ResetResendCooldownSeconds = remaining);
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                }
                MainThread.BeginInvokeOnMainThread(() => ResetResendCooldownSeconds = 0);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void StopResetCooldown()
    {
        resetCooldownCts?.Cancel();
        resetCooldownCts?.Dispose();
        resetCooldownCts = null;
        ResetResendCooldownSeconds = 0;
    }

    [RelayCommand]
    private async Task SendResetOtp()
    {
        if (IsResetLoading || !IsResetPasswordModalVisible) return;
        long operation = Interlocked.Increment(ref resetOperation);
        IsResetLoading = true;
        ResetErrorMessage = string.Empty;
        ResetStatusMessage = string.Empty;
        try
        {
            string normalized = (ResetEmail ?? string.Empty).Trim().ToLowerInvariant();
            ResetEmail = normalized;
            await passwordRecovery.RequestAsync(normalized);
            if (operation == Volatile.Read(ref resetOperation))
            {
                ResetStep = 2;
                ResetStatusMessage = $"Recovery email requested for {normalized}. Check your Inbox and Spam folder for your 6-digit code.";
                StartResetCooldown(60);
            }
        }
        catch (Exception ex)
        {
            if (operation == Volatile.Read(ref resetOperation)) ResetErrorMessage = ex is OperationCanceledException
                ? "Recovery was cancelled. Please request a new code." : ex.Message;
        }
        finally { if (operation == Volatile.Read(ref resetOperation)) IsResetLoading = false; }
    }

    [RelayCommand]
    private async Task ResendResetOtp()
    {
        if (!CanResendResetCode || !IsResetPasswordModalVisible) return;
        await SendResetOtp();
    }

    [RelayCommand]
    private async Task ConfirmResetPassword()
    {
        if (IsResetLoading || !IsResetPasswordModalVisible) return;
        long operation = Interlocked.Increment(ref resetOperation);
        IsResetLoading = true;
        ResetErrorMessage = string.Empty;
        ResetStatusMessage = string.Empty;
        try
        {
            await passwordRecovery.ConfirmAsync(ResetOtpCode ?? string.Empty, ResetNewPassword ?? string.Empty, ResetConfirmPassword ?? string.Empty);
            if (operation == Volatile.Read(ref resetOperation))
            {
                StopResetCooldown();
                ResetOtpCode = ResetNewPassword = ResetConfirmPassword = string.Empty;
                IsResetSuccess = true;
            }
        }
        catch (Exception ex)
        {
            if (operation == Volatile.Read(ref resetOperation)) ResetErrorMessage = ex is OperationCanceledException
                ? "Recovery was cancelled. Please request a new code." : ex.Message;
        }
        finally { if (operation == Volatile.Read(ref resetOperation)) IsResetLoading = false; }
    }
}
