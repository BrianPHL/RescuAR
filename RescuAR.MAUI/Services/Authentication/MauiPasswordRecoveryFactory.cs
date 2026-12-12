using System.Net.Http;
using System.Text;
using System.Text.Json;
using RescuAR.Services;

namespace RescuAR.App.Services.Authentication;

internal sealed class MauiPasswordRecoveryFactory : IPasswordRecoveryFactory
{
    private static readonly HttpClient RecoveryHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<IPasswordRecoveryClient> CreateAsync()
    {
        var settings = SupabaseService.Instance;
        if (settings.IsMockMode) throw new InvalidOperationException("Account services are not configured.");
        string url = settings.SupabaseUrl, key = settings.SupabaseKey;
        // No shared persistence, refresh worker, or realtime connection for recovery.
        var temporary = new Supabase.Client(url, key, new Supabase.SupabaseOptions
        { AutoRefreshToken = false, AutoConnectRealtime = false });
        try
        {
            await temporary.InitializeAsync();
            return new RecoveryClient(temporary, url, key);
        }
        catch { temporary.Auth.Shutdown(); throw; }
    }

    private sealed class RecoveryClient(Supabase.Client client, string url, string key) : IPasswordRecoveryClient
    {
        private bool disposed;
        private void RequireCurrent()
        {
            if (disposed || SupabaseService.Instance.SupabaseUrl != url || SupabaseService.Instance.SupabaseKey != key)
                throw new OperationCanceledException("Account settings changed. Restart password recovery.");
        }

        public async Task SendCodeAsync(string email)
        {
            RequireCurrent();
            string normalizedEmail = email.Trim().ToLowerInvariant();
            string endpoint = $"{url.TrimEnd('/')}/auth/v1/recover";

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("apikey", key);
            request.Headers.Add("Authorization", $"Bearer {key}");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { email = normalizedEmail }),
                Encoding.UTF8,
                "application/json");

            using var response = await RecoveryHttpClient.SendAsync(request).ConfigureAwait(false);
            RequireCurrent();

            if (!response.IsSuccessStatusCode)
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                throw new InvalidOperationException(FormatSupabaseError((int)response.StatusCode, body,
                    "Could not send recovery email. Please try again in a minute."));
            }
        }

        public async Task<string?> VerifyCodeAsync(string email, string code)
        {
            RequireCurrent();
            string normalizedEmail = email.Trim().ToLowerInvariant();
            try
            {
                var session = await client.Auth.VerifyOTP(normalizedEmail, code.Trim(), Supabase.Gotrue.Constants.EmailOtpType.Recovery);
                RequireCurrent();
                if (session is null || string.IsNullOrWhiteSpace(session.AccessToken))
                    return null;

                if (client.Auth.CurrentSession is null && !string.IsNullOrWhiteSpace(session.RefreshToken))
                {
                    await client.Auth.SetSession(session.AccessToken, session.RefreshToken);
                    RequireCurrent();
                }

                return session.User?.Id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(FormatSupabaseError(0, ex.Message,
                    "Invalid or expired 6-digit recovery code. Please check the code or request a new one."));
            }
        }

        public async Task<string?> UpdatePasswordAsync(string password)
        {
            RequireCurrent();
            try
            {
                var updated = await client.Auth.Update(new Supabase.Gotrue.UserAttributes { Password = password });
                RequireCurrent();
                return updated?.Id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(FormatSupabaseError(0, ex.Message,
                    "Could not update your password. Please try a different password or request a new code."));
            }
        }

        private static string FormatSupabaseError(int statusCode, string? rawMessage, string fallback)
        {
            string parsed = rawMessage?.Trim() ?? string.Empty;
            string errorCode = string.Empty;

            if (parsed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(parsed);
                    if (doc.RootElement.TryGetProperty("error_code", out var ec))
                        errorCode = ec.GetString() ?? string.Empty;

                    if (doc.RootElement.TryGetProperty("msg", out var msgProp) ||
                        doc.RootElement.TryGetProperty("message", out msgProp) ||
                        doc.RootElement.TryGetProperty("error_description", out msgProp))
                    {
                        parsed = msgProp.GetString() ?? parsed;
                    }
                }
                catch { }
            }

            if (statusCode == 429 ||
                errorCode.Equals("over_email_send_rate_limit", StringComparison.OrdinalIgnoreCase) ||
                parsed.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                parsed.Contains("security purposes", StringComparison.OrdinalIgnoreCase))
            {
                return "Email rate limit reached on the server. Please wait before requesting another recovery code (Supabase free SMTP allows a limited number of emails per hour).";
            }

            if (errorCode.Equals("otp_expired", StringComparison.OrdinalIgnoreCase) ||
                parsed.Contains("expired", StringComparison.OrdinalIgnoreCase))
            {
                return "This recovery code has expired or is invalid. Please request a new code.";
            }

            if (errorCode.Equals("same_password", StringComparison.OrdinalIgnoreCase) ||
                parsed.Contains("different from the old password", StringComparison.OrdinalIgnoreCase))
            {
                return "New password must be different from your current password.";
            }

            return string.IsNullOrWhiteSpace(parsed) ? fallback : parsed;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (client.Auth.CurrentSession is { } session)
                {
                    session.AccessToken = string.Empty;
                    session.RefreshToken = string.Empty;
                    session.ProviderToken = string.Empty;
                    session.ProviderRefreshToken = string.Empty;
                    session.User = null;
                }
            }
            finally { client.Auth.Shutdown(); }
        }
    }
}
