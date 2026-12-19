using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using OrbitalSIP.Services;

namespace OrbitalSIP.Views
{
    public partial class LoginView : UserControl
    {
        private static readonly HttpClient _httpClient = Services.BackendHttp.Client;

        /// <summary>
        /// One sign-in attempt at a time.
        ///
        /// Enter in either field ran AttemptLogin from an async void handler, and SetBusy
        /// only disables the button — the text boxes stay live. Key autorepeat, or simply a
        /// quick second Enter, fired two concurrent POSTs to /api/auth/login. Whichever
        /// continuation wrote settings.RefreshToken last won, so on a backend that rotates
        /// refresh tokens per login the session could be left holding a revoked one and die
        /// mid-shift; SipService.Start also ran twice, rebuilding the transport underneath
        /// itself.
        /// </summary>
        private readonly Models.SingleWindowGuard _loginInFlight = new();

        public LoginView()
        {
            InitializeComponent();
            WireButtons();
        }

        private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

        private void WireButtons()
        {
            var loginBtn = this.FindControl<Button>("LoginBtn");
            if (loginBtn != null)
                loginBtn.Click += async (_, __) => await AttemptLogin();

            var settingsBtn = this.FindControl<Button>("SettingsBtn");
            if (settingsBtn != null)
                settingsBtn.Click += (_, __) => OnSettingsRequested?.Invoke(this, EventArgs.Empty);

            var userBox = this.FindControl<TextBox>("UsernameBox");
            if (userBox != null)
                userBox.KeyDown += async (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; await AttemptLogin(); } };

            var passBox = this.FindControl<TextBox>("PasswordBox");
            if (passBox != null)
                passBox.KeyDown += async (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; await AttemptLogin(); } };
        }

        private async Task AttemptLogin()
        {
            // Claimed before anything else and released in the finally at the bottom.
            if (!_loginInFlight.TryBegin()) return;
            try
            {
                await AttemptLoginOnceAsync();
            }
            finally
            {
                _loginInFlight.Complete();
            }
        }

        private async Task AttemptLoginOnceAsync()
        {
            var username = this.FindControl<TextBox>("UsernameBox")?.Text?.Trim();
            // Deliberately not trimmed: leading and trailing whitespace are legal password
            // characters, and trimming them silently turned a correct password into a
            // wrong one with nothing on screen to explain the rejection.
            var password = this.FindControl<TextBox>("PasswordBox")?.Text;

            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                ShowError("Please enter both username and password.");
                return;
            }

            var settings = SipSettings.Load();
            if (string.IsNullOrEmpty(settings.BackendUrl))
            {
                ShowError("Backend URL not configured in settings.");
                return;
            }
            if (string.IsNullOrEmpty(settings.Server))
            {
                ShowError("SIP Server not configured in settings.");
                return;
            }

            SetBusy(true);
            try
            {
                var baseUrl = settings.BackendUrl.TrimEnd('/');

                // The moment the credentials leave this machine is the moment worth
                // recording that they are leaving it in the clear.
                BackendHttp.WarnIfInsecure(baseUrl);

                using var response = await _httpClient.PostAsJsonAsync($"{baseUrl}/api/auth/login", new
                {
                    username = username,
                    password = password
                });

                if (response.IsSuccessStatusCode)
                {
                    var result = await response.Content.ReadFromJsonAsync<LoginResponse>();
                    if (result == null || string.IsNullOrEmpty(result.AccessToken))
                    {
                        ShowError("Invalid response from server.");
                        return;
                    }

                    settings.AccessToken = result.AccessToken;
                    // Kept, not discarded: it is what BackendAuth spends to keep the
                    // session alive past the access token's two days.
                    settings.RefreshToken = result.RefreshToken;
                    settings.DecodedToken = JwtDecoder.Decode(result.AccessToken);
                    BackendAuth.BeginSession();

                    // Fetch SIP credentials from the dedicated endpoint
                    using var sipRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/auth/sip-credentials");
                    sipRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", result.AccessToken);
                    using var sipResponse = await _httpClient.SendAsync(sipRequest);

                    if (!sipResponse.IsSuccessStatusCode)
                    {
                        // The body is NOT logged. This endpoint answers with the SIP password
                        // on the success path, and its error shapes have been known to echo the
                        // request back; app.log is world-readable under %APPDATA%.
                        AppLogger.Log("LoginView", $"SIP credentials fetch failed. Status: {(int)sipResponse.StatusCode} {sipResponse.StatusCode}.");
                        HttpErrorNotifier.NotifyHttpError("LoginView", $"{baseUrl}/api/auth/sip-credentials", sipResponse.StatusCode);
                        ShowError($"{Services.I18nService.Instance.Get("ErrorFailed")}: could not fetch SIP credentials.");
                        return;
                    }

                    var sipCreds = await sipResponse.Content.ReadFromJsonAsync<SipCredentialsResponse>();
                    if (sipCreds == null || string.IsNullOrEmpty(sipCreds.Username) || string.IsNullOrEmpty(sipCreds.Password))
                    {
                        ShowError("Invalid SIP credentials response from server.");
                        return;
                    }

                    settings.Username = sipCreds.Username;
                    settings.Password = sipCreds.Password;

                    App.SipService.Start(settings);
                    BackendAuth.NotifySessionReady();
                    _ = App.StatusService.SetStateAsync("offline", null);
                    App.StatusService.StartPolling();
                    OnLoginSuccess?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? "Unknown error" : response.ReasonPhrase;
                    ShowError($"{Services.I18nService.Instance.Get("ErrorFailed")}: {reason}");
                    // Same rule as above: the login endpoint's request and response bodies
                    // carry the operator's credentials, so only the status reaches the log.
                    AppLogger.Log("LoginView", $"Login failed. Status: {(int)response.StatusCode} {response.StatusCode}.");
                    HttpErrorNotifier.NotifyHttpError("LoginView", $"{baseUrl}/api/auth/login", response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                var details = $"Error connecting to backend: {ex.GetType().Name}: {ex.Message}";
                if (ex.InnerException != null)
                    details += $" | Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
                details += $" | StackTrace: {ex.StackTrace}";
                AppLogger.Log("LoginView", details);
                ShowError($"Error connecting to backend: {ex.Message}");
                HttpErrorNotifier.NotifyException("LoginView", ex);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void ShowError(string message)
        {
            var errorLabel = this.FindControl<TextBlock>("ErrorLabel");
            if (errorLabel != null) { errorLabel.Text = message; errorLabel.IsVisible = true; }
        }

        private void SetBusy(bool busy)
        {
            var loginBtn = this.FindControl<Button>("LoginBtn");
            if (loginBtn != null)
            {
                loginBtn.IsEnabled = !busy;
                loginBtn.Content = busy ? Services.I18nService.Instance.Get("SigningIn") : Services.I18nService.Instance.Get("SignIn");
            }
        }

        public event EventHandler? OnLoginSuccess;
        public event EventHandler? OnSettingsRequested;

        private class LoginResponse
        {
            [JsonPropertyName("access_token")]
            public string AccessToken { get; set; } = "";

            [JsonPropertyName("refresh_token")]
            public string RefreshToken { get; set; } = "";

            [JsonPropertyName("sip")]
            public LoginSipInfo? Sip { get; set; }
        }

        private class LoginSipInfo
        {
            [JsonPropertyName("username")]
            public string Username { get; set; } = "";

            [JsonPropertyName("transport")]
            public string Transport { get; set; } = "";
        }

        private class SipCredentialsResponse
        {
            [JsonPropertyName("username")]
            public string Username { get; set; } = "";

            [JsonPropertyName("password")]
            public string Password { get; set; } = "";

            [JsonPropertyName("transport")]
            public string Transport { get; set; } = "";
        }
    }
}
