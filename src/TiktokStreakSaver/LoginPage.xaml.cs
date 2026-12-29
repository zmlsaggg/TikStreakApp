using TiktokStreakSaver.Localization;
using TiktokStreakSaver.Services;
using TiktokStreakSaver.Services.Storage;

namespace TiktokStreakSaver;

[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public partial class LoginPage : ContentPage
{
    private readonly SessionService _sessionService;
    private readonly SettingsService _settingsService;
    private bool _isLoggedIn;
    private bool _webViewTornDown;
    private bool _completionInProgress;
    private EventHandler? _webViewHandlerChanged;

    public LoginPage()
    {
        InitializeComponent();
        _sessionService = new SessionService();
        _settingsService = new SettingsService();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _webViewTornDown = false;
        _isLoggedIn = false;
        _completionInProgress = false;
        LoadTikTok();
        await TryCompleteExistingSessionAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        TearDownLoginWebView();
    }

    private void LoadTikTok()
    {
        LoadingOverlay.IsVisible = true;

#if ANDROID
        // Use a real mobile UA: TikTok's mobile login flow can hide controls or break
        // redirects when the embedded WebView pretends to be desktop Chrome.
        var loginUa = TikTokWebViewHelper.GetDefaultUserAgent();
        _sessionService.SetLoginUserAgent(loginUa);

        if (TikTokWebViewHelper.TryConfigureWebView(TikTokWebView, loginUa))
#elif IOS
        var loginUa = AppConstants.DesktopChromeUserAgent;
        _sessionService.SetLoginUserAgent(loginUa);

        if (TikTokWebViewHelper.TryConfigureWebView(TikTokWebView, loginUa))
        {
            TikTokWebView.Source = TikTokWebViewHelper.LoginUrl;
            return;
        }

        _webViewHandlerChanged = (_, _) =>
        {
            if (_webViewTornDown ||
                !TikTokWebViewHelper.TryConfigureWebView(TikTokWebView, loginUa))
                return;

            TikTokWebView.HandlerChanged -= _webViewHandlerChanged;
            _webViewHandlerChanged = null;
            TikTokWebView.Source = TikTokWebViewHelper.LoginUrl;
        };
        TikTokWebView.HandlerChanged += _webViewHandlerChanged;
#else
        TikTokWebView.Source = TikTokWebViewHelper.LoginUrl;
#endif
    }

    private async void OnWebViewNavigating(object? sender, WebNavigatingEventArgs e)
    {
        if (Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return;

        // Route app/deep links outside WebView instead of leaving it on ERR_UNKNOWN_URL_SCHEME.
        e.Cancel = true;
        if (string.IsNullOrWhiteSpace(e.Url))
            return;

#if ANDROID
        if (e.Url.StartsWith("intent://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var intent = Android.Content.Intent.ParseUri(e.Url, Android.Content.Intent.UriIntentScheme);
                intent.AddFlags(Android.Content.ActivityFlags.NewTask);
                Android.App.Application.Context.StartActivity(intent);
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not open TikTok intent: {ex.Message}");
                var fallback = GetIntentFallbackUrl(e.Url);
                if (fallback != null)
                {
                    TikTokWebView.Source = fallback;
                    return;
                }
            }
        }
        else if (e.Url.StartsWith("snssdk", StringComparison.OrdinalIgnoreCase) ||
                 e.Url.StartsWith("tiktok", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await Launcher.Default.OpenAsync(new Uri(e.Url));
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not open TikTok app link: {ex.Message}");
            }
        }
#endif

        const string key = "params_url=";
        var idx = e.Url.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var rest = e.Url.Substring(idx + key.Length);
            var amp = rest.IndexOf('&');
            if (amp >= 0) rest = rest.Substring(0, amp);
            var decoded = Uri.UnescapeDataString(rest);
            if (Uri.TryCreate(decoded, UriKind.Absolute, out var destination) &&
                (destination.Scheme == Uri.UriSchemeHttp || destination.Scheme == Uri.UriSchemeHttps))
                TikTokWebView.Source = destination.AbsoluteUri;
        }
    }

#if ANDROID
    private static string? GetIntentFallbackUrl(string intentUrl)
    {
        const string key = "S.browser_fallback_url=";
        var start = intentUrl.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return null;
        start += key.Length;
        var end = intentUrl.IndexOf(';', start);
        var value = end < 0 ? intentUrl[start..] : intentUrl[start..end];
        var decoded = Uri.UnescapeDataString(value);
        return Uri.TryCreate(decoded, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
    }
#endif

    private async Task TryCompleteExistingSessionAsync()
    {
        await Task.Delay(800);
        if (_isLoggedIn || _completionInProgress)
            return;

#if IOS
        Platforms.iOS.Services.IosWebViewConfigurator.AttachWebView(TikTokWebView);
        if (!await TikTokWebViewHelper.HasValidSessionCookieAsync(TikTokWebView))
            return;

        _isLoggedIn = true;
        await Platforms.iOS.Services.IosWebViewConfigurator.ExportCookiesFromCurrentWebViewAsync();
        await SessionRefreshHelper.RefreshAndGetRunReadyAsync(_sessionService);
        await Done(showSuccessAlert: false);
#elif ANDROID
        if (!TikTokWebViewHelper.HasValidSessionCookie())
            return;

        _isLoggedIn = true;
        await Done(showSuccessAlert: false);
#endif
    }

    private async void OnWebViewNavigated(object? sender, WebNavigatedEventArgs e)
    {
        if (_isLoggedIn || _completionInProgress) return;
        LoadingOverlay.IsVisible = false;

        bool hasSession;
#if IOS
        Platforms.iOS.Services.IosWebViewConfigurator.AttachWebView(TikTokWebView);
        hasSession = await TikTokWebViewHelper.HasValidSessionCookieAsync(TikTokWebView);
        if (!hasSession && TikTokWebViewHelper.CheckLoginStatus(e.Url).IsLoggedIn)
        {
            await Task.Delay(400);
            hasSession = await TikTokWebViewHelper.HasValidSessionCookieAsync(TikTokWebView);
        }
#else
        hasSession = TikTokWebViewHelper.HasValidSessionCookie();
#endif

        if (!hasSession)
            return;

        _isLoggedIn = true;
#if IOS
        await Platforms.iOS.Services.IosWebViewConfigurator.ExportCookiesFromCurrentWebViewAsync();
#endif
        await Done();
    }

    private async void OnBackClicked(object? sender, EventArgs e)
    {
        if (TikTokWebView.CanGoBack)
            TikTokWebView.GoBack();
        else
            await LeaveLoginPageAsync();
    }

    private void OnRefreshClicked(object? sender, EventArgs e)
    {
        LoadingOverlay.IsVisible = true;
        TikTokWebView.Reload();
    }

    private void TearDownLoginWebView()
    {
        if (_webViewTornDown)
            return;
        _webViewTornDown = true;
        if (_webViewHandlerChanged != null)
        {
            TikTokWebView.HandlerChanged -= _webViewHandlerChanged;
            _webViewHandlerChanged = null;
        }
        TikTokWebViewHelper.TearDownLoginWebView(TikTokWebView);
    }

    private async Task Done(bool showSuccessAlert = true)
    {
        if (_completionInProgress)
            return;
        _completionInProgress = true;

        if (_isLoggedIn)
        {
#if ANDROID
            TikTokWebViewHelper.FlushCookies();
#endif
            if (!_sessionService.TrySetSessionValid(true, out var persistError))
            {
                _completionInProgress = false;
                await DisplayAlert(L.T("Could_Not_Save_Session"),
                    persistError ?? L.T("Login_succeeded_but_session_state"), L.T("OK"));
                return;
            }

            AppStorageProvider.Current.SetBool(AppConstants.AuthRequiredKey, false);

            bool justEnabled = false;
            if (!_settingsService.IsScheduled())
            {
#if ANDROID
                var context = Platform.CurrentActivity ?? Android.App.Application.Context;
                TiktokStreakSaver.Platforms.Android.StreakScheduler.ScheduleNextRun(context);
#endif
                justEnabled = true;
            }

            SessionState.NotifyChanged();

            if (showSuccessAlert)
            {
                var body = justEnabled
#if IOS
                    ? L.T("You_re_logged_in_to")
#else
                    ? L.T("You_re_logged_in_to_2")
#endif
                    : L.T("You_re_logged_in_to_3");
                await DisplayAlert(L.T("Logged_In"), body, L.T("OK"));
            }

            await LeaveLoginPageAsync();
        }
        else
        {
            _sessionService.TrySetSessionValid(false, out _);
            await DisplayAlert(L.T("Not_Logged_In_2"),
                L.T("Please_login_to_TikTok_first"), L.T("OK"));
            _completionInProgress = false;
        }
    }

    private async Task LeaveLoginPageAsync()
    {
        if (Navigation.NavigationStack.Count > 1)
            await Navigation.PopAsync();
        else if (Navigation.ModalStack.Count > 0)
            await Navigation.PopModalAsync();
        else if (Shell.Current != null)
            await Shell.Current.GoToAsync("//DashboardPage");
    }
}
