using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace HomeRms.Controller.Views;

/// <summary>
/// One open network device: its web admin page in an embedded WebView2 (a persistent per-user profile, so the device's
/// own sign-in is remembered by the browser, never by Home RMS) plus, for Home Assistant, the native dashboard.
/// Certificates: a self-signed or otherwise untrusted certificate on the device's own host stops at a card showing its
/// SHA-256 fingerprint; trusting it pins exactly that certificate for that device (trust on first use). Later visits
/// with the pinned certificate pass silently, a different certificate warns again, and every other host keeps the
/// browser's normal checks. TLS validation is never switched off globally.
/// </summary>
public partial class DeviceSessionView : UserControl
{
    private static readonly double[] ZoomSteps = [0.5, 0.67, 0.75, 0.8, 0.9, 1.0, 1.1, 1.25, 1.5, 1.75, 2.0, 2.5];
    private static Task<CoreWebView2Environment>? _environment;

    /// <summary>Profile folder of the built-in browser (cookies, sign-ins, cache). Screenshot runs point it at a temp folder.</summary>
    public static string UserDataFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS", "WebView");

    /// <summary>Screenshot runs: progress lines (where the built-in browser is in its start-up).</summary>
    internal static Action<string>? Trace { get; set; }

    /// <summary>Extra Chromium switches (screenshot runs: keep painting while the window is covered).</summary>
    internal static string? BrowserArguments { get; set; }

    private NetworkDeviceProfile? _profile;
    private Action? _save;
    private WebView2? _web;
    private bool _webStarting;
    private bool _webNavigated;
    private bool _dashboardMode;
    private bool _suspended;
    private bool _fullScreen;
    private string? _demoAddress;
    private PendingCertificate? _pendingCert;
    private Action? _messagePrimary;
    private Action? _messageSecondary;
    private bool _suppressModeEvent;

    private sealed record PendingCertificate(Uri RequestUri, string Origin, string Sha256, string Subject, string Issuer, DateTime? ValidTo, bool Changed);

    public event Action<string, PaletteTone>? StatusChanged;
    public event Action? CloseRequested;
    public event Action<bool>? FullScreenRequested;

    public DeviceSessionView()
    {
        InitializeComponent();
        Dashboard.WebRequested += () => SetMode(dashboard: false);
        Dashboard.StatusChanged += (text, tone) => StatusChanged?.Invoke(text, tone);
        L.LanguageChanged += () => { if (_profile is not null) UpdateChrome(); };
    }

    public NetworkDeviceProfile? Profile => _profile;
    public bool IsFullScreen => _fullScreen;

    /// <summary>True when the WebView2 runtime is installed (the page view needs it; the HA dashboard does not).</summary>
    public static bool RuntimeAvailable
    {
        get
        {
            try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch { return false; }
        }
    }

    // ==================== Open / close ====================

    public void Open(NetworkDeviceProfile profile, Action save, bool? dashboard = null) => Open(profile, save, dashboard, demoAddress: null);

    private void Open(NetworkDeviceProfile profile, Action save, bool? dashboard, string? demoAddress)
    {
        if (!ReferenceEquals(_profile, profile)) CloseSession();
        _profile = profile;
        _save = save;
        _demoAddress = demoAddress;
        UpdateChrome();
        var useDashboard = profile.IsHomeAssistant && (dashboard ?? profile.HasToken);
        SetMode(useDashboard, force: true);
    }

    /// <summary>Closes the page and the dashboard and frees the browser.</summary>
    public void CloseSession()
    {
        Dashboard.Close();
        if (_web is not null)
        {
            WebHost.Children.Clear();
            try { _web.Dispose(); } catch { /* already gone */ }
            _web = null;
        }
        _webNavigated = false;
        _webStarting = false;
        _pendingCert = null;
        _profile = null;
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        CertPanel.Visibility = Visibility.Collapsed;
        MessagePanel.Visibility = Visibility.Collapsed;
        DashboardHost.Visibility = Visibility.Collapsed;
        LoadingBar.Visibility = Visibility.Collapsed;
        if (_fullScreen) SetFullScreen(false);
    }

    private void UpdateChrome()
    {
        if (_profile is null) return;
        TitleText.Text = _profile.DisplayTitle;
        MakerText.Text = _profile.MakerLine;
        CategoryTile.Background = DeviceVisuals.CategoryBrush(_profile.Category);
        CategoryIcon.Data = DeviceVisuals.Icon(_profile.Category);
        ModeChips.Visibility = _profile.IsHomeAssistant ? Visibility.Visible : Visibility.Collapsed;
        UpdateAddress();
        UpdateNavButtons();
        UpdateZoomText();
    }

    // ==================== Mode (HA dashboard / web page) ====================

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressModeEvent || _profile is null) return;
        SetMode(DashboardModeBtn.IsChecked == true);
    }

    private void SetMode(bool dashboard, bool force = false)
    {
        if (_profile is null) return;
        if (!force && dashboard == _dashboardMode) return;
        _dashboardMode = dashboard && _profile.IsHomeAssistant;
        _suppressModeEvent = true;
        DashboardModeBtn.IsChecked = _dashboardMode;
        WebModeBtn.IsChecked = !_dashboardMode;
        _suppressModeEvent = false;

        NavRow.Visibility = _dashboardMode ? Visibility.Collapsed : Visibility.Visible;
        ZoomPanel.Visibility = _dashboardMode ? Visibility.Collapsed : Visibility.Visible;
        DashboardHost.Visibility = _dashboardMode ? Visibility.Visible : Visibility.Collapsed;
        if (_dashboardMode)
        {
            if (!Dashboard.IsConnected) _ = Dashboard.OpenAsync(_profile, () => _save?.Invoke());
        }
        else if (_demoAddress is null)
        {
            _ = EnsureWebAsync();
        }
        UpdateWebVisibility();
    }

    // ==================== WebView2 ====================

    private static Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        return _environment ??= Create();

        static async Task<CoreWebView2Environment> Create()
        {
            Directory.CreateDirectory(UserDataFolder);
            var options = BrowserArguments is null ? null : new CoreWebView2EnvironmentOptions(BrowserArguments);
            return await CoreWebView2Environment.CreateAsync(null, UserDataFolder, options);
        }
    }

    private async Task<bool> EnsureWebAsync(bool navigateHome = true)
    {
        if (_profile is null) return false;
        if (_web?.CoreWebView2 is not null)
        {
            if (navigateHome && !_webNavigated) NavigateHome();
            return true;
        }
        if (_webStarting) return false;
        if (!RuntimeAvailable)
        {
            ShowRuntimeMissing();
            return false;
        }
        _webStarting = true;
        var profile = _profile;
        SetState(L.T("Loading…"), PaletteTone.Info);
        LoadingBar.Visibility = Visibility.Visible;
        try
        {
            Trace?.Invoke("environment");
            var env = await GetEnvironmentAsync();
            Trace?.Invoke("environment ready " + env.BrowserVersionString);
            var web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
            WebHost.Children.Add(web);
            var start = web.EnsureCoreWebView2Async(env);
            if (await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(30))) != start)
                throw new TimeoutException(L.T("The built-in browser did not start in time."));
            await start;
            Trace?.Invoke("core ready");
            if (!ReferenceEquals(profile, _profile))
            {
                WebHost.Children.Remove(web);
                web.Dispose();
                return false;
            }
            _web = web;
            Wire(web.CoreWebView2);
            web.ZoomFactorChanged += (_, _) => UpdateZoomText();
            UpdateWebVisibility();
            if (navigateHome) NavigateHome();
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowRuntimeMissing();
            return false;
        }
        catch (Exception ex)
        {
            Trace?.Invoke("start failed: " + ex);
            _environment = null;
            ShowMessage(L.T("The built-in browser could not start"), ex.Message, L.T("Open in the default browser"), OpenExternal, L.T("Try again"),
                () => { HideMessage(); _ = EnsureWebAsync(); });
            return false;
        }
        finally
        {
            _webStarting = false;
            if (_web is null) LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private void Wire(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = true;
        settings.AreDefaultContextMenusEnabled = true;
        settings.IsGeneralAutofillEnabled = true;
        // Saving device passwords is left to the browser profile (the user's choice in its own prompt); Home RMS never sees them.
        settings.IsPasswordAutosaveEnabled = true;

        core.ServerCertificateErrorDetected += OnServerCertificateError;
        core.NavigationStarting += (_, e) =>
        {
            LoadingBar.Visibility = Visibility.Visible;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Scheme is not ("http" or "https" or "about" or "data"))
            {
                e.Cancel = true; // file:, javascript:, custom protocol handlers: never from a device page
            }
        };
        core.NavigationCompleted += OnNavigationCompleted;
        core.SourceChanged += (_, _) => UpdateAddress();
        core.HistoryChanged += (_, _) => UpdateNavButtons();
        core.DocumentTitleChanged += (_, _) => AddressBorder.ToolTip = core.DocumentTitle;
        core.NewWindowRequested += OnNewWindowRequested;
    }

    private void NavigateHome()
    {
        if (_profile is null || _web?.CoreWebView2 is null) return;
        _webNavigated = true;
        _demoAddress = null;
        HideMessage();
        try { _web.CoreWebView2.Navigate(_profile.Url); }
        catch (Exception ex) { ShowNavigationError(ex.Message); }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        LoadingBar.Visibility = Visibility.Collapsed;
        UpdateNavButtons();
        UpdateAddress();
        if (_profile is null) return;
        if (e.IsSuccess)
        {
            if (_pendingCert is null) HideCert();
            _profile.IsOnline = true;
            SetState(L.T("Online"), PaletteTone.Success);
            return;
        }
        if (_pendingCert is not null) return; // the certificate card explains it
        switch (e.WebErrorStatus)
        {
            case CoreWebView2WebErrorStatus.OperationCanceled:
            case CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired:
            case CoreWebView2WebErrorStatus.ValidProxyAuthenticationRequired:
                return;
            case CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect:
            case CoreWebView2WebErrorStatus.CertificateExpired:
            case CoreWebView2WebErrorStatus.ClientCertificateContainsErrors:
            case CoreWebView2WebErrorStatus.CertificateRevoked:
            case CoreWebView2WebErrorStatus.CertificateIsInvalid:
                SetState(L.T("Certificate refused"), PaletteTone.Danger);
                return;
            default:
                _profile.IsOnline = false;
                ShowNavigationError(ErrorText(e.WebErrorStatus));
                return;
        }
    }

    private static string ErrorText(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.HostNameNotResolved => L.T("The device's name could not be found on this network."),
        CoreWebView2WebErrorStatus.Timeout or CoreWebView2WebErrorStatus.ServerUnreachable or CoreWebView2WebErrorStatus.CannotConnect =>
            L.T("The device did not answer. Check that it is on and on this network."),
        CoreWebView2WebErrorStatus.Disconnected => L.T("This computer is not connected to a network."),
        CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset =>
            L.T("The device closed the connection. Try http:// instead of https:// (or the other way round)."),
        _ => L.T("The page could not be loaded ({0}).", status.ToString()),
    };

    private void ShowNavigationError(string detail)
    {
        SetState(L.T("Can't reach"), PaletteTone.Danger);
        ShowMessage(L.T("Can't reach this device"), detail, L.T("Try again"), () => { HideMessage(); NavigateHome(); },
            L.T("Open in the default browser"), OpenExternal);
        MessageIcon.Data = TryFindResource("GeoGlobe") as Geometry;
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Pop-ups of the device itself open in this tab; anything else (vendor cloud, help pages) in the default browser.
        e.Handled = true;
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")) return;
        if (_profile is not null && Uri.TryCreate(_profile.Url, UriKind.Absolute, out var home)
            && string.Equals(home.Host, target.Host, StringComparison.OrdinalIgnoreCase))
        {
            _web?.CoreWebView2?.Navigate(target.AbsoluteUri);
        }
        else
        {
            OpenUrlExternally(target.AbsoluteUri);
        }
    }

    // ==================== Certificates (trust on first use) ====================

    internal static CertificateProblem ProblemOf(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateIsInvalid => CertificateProblem.UntrustedIssuer,
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => CertificateProblem.NameMismatch,
        CoreWebView2WebErrorStatus.CertificateExpired => CertificateProblem.Expired,
        CoreWebView2WebErrorStatus.CertificateRevoked => CertificateProblem.Revoked,
        _ => CertificateProblem.Invalid,
    };

    private void OnServerCertificateError(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        if (_profile is null || !Uri.TryCreate(_profile.Url, UriKind.Absolute, out var home) || !Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var request))
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.Default;
            return;
        }
        var cert = e.ServerCertificate;
        string? sha = null;
        try { sha = CertificatePinning.Sha256FromPem(cert.ToPemEncoding()); } catch { /* unreadable certificate */ }
        if (sha is null)
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.Default;
            return;
        }
        var problem = ProblemOf(e.ErrorStatus);
        var decision = CertificatePinning.Decide(home, request, problem, sha, _profile.PinnedCertificates);
        switch (decision)
        {
            case PinDecision.AllowPinned:
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                return;
            case PinDecision.AskFirstUse:
            case PinDecision.WarnChanged:
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                DateTime? validTo = null;
                try { validTo = cert.ValidTo.ToUniversalTime(); } catch { /* not given */ }
                var origin = CertificatePinning.OriginOf(request) ?? request.Authority;
                ShowCertificate(new PendingCertificate(request, origin, sha, cert.Subject, cert.Issuer, validTo, decision == PinDecision.WarnChanged), problem);
                return;
            case PinDecision.Block:
                e.Action = CoreWebView2ServerCertificateErrorAction.Default;
                StatusChanged?.Invoke(L.T("The device's certificate is revoked or broken, so the page was blocked."), PaletteTone.Danger);
                return;
            default:
                e.Action = CoreWebView2ServerCertificateErrorAction.Default; // another host: the browser's normal checks
                return;
        }
    }

    private void ShowCertificate(PendingCertificate pending, CertificateProblem problem)
    {
        _pendingCert = pending;
        LoadingBar.Visibility = Visibility.Collapsed;
        var changed = pending.Changed;
        CertTitle.Text = changed ? L.T("This device's certificate has changed") : L.T("This device uses a self-signed certificate");
        CertOrigin.Text = pending.Origin;
        CertBody.Text = changed
            ? L.T("The certificate is not the one you trusted before. That is expected after a firmware update or a reset; otherwise someone may be intercepting the connection. Compare the fingerprint with the one in the device's settings before you continue.")
            : problem switch
            {
                CertificateProblem.NameMismatch => L.T("The certificate was issued for another name. Home devices often do this. Check the fingerprint below, then trust it to open the page."),
                CertificateProblem.Expired => L.T("The certificate has expired. Home devices often ship one like this. Check the fingerprint below, then trust it to open the page."),
                _ => L.T("Most routers, NAS and cameras ship with their own certificate that no browser knows. Check the fingerprint below (it is usually shown in the device's settings), then trust it to open the page."),
            };
        CertSubject.Text = Clean(pending.Subject);
        CertIssuer.Text = Clean(pending.Issuer);
        CertValid.Text = pending.ValidTo is { } v ? v.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) : "—";
        CertFingerprint.Text = CertificatePinning.Display(pending.Sha256);
        var old = changed ? _profile?.PinnedCertificates.LastOrDefault(p => p.Origin == pending.Origin) ?? _profile?.PinnedCertificates.LastOrDefault() : null;
        CertPinnedLabel.Visibility = CertPinned.Visibility = old is null ? Visibility.Collapsed : Visibility.Visible;
        CertPinned.Text = old is null ? "" : CertificatePinning.Display(old.Sha256);
        CertIconTile.Background = changed ? Palette.DangerSoft : Palette.WarningSoft;
        CertIcon.Stroke = changed ? Palette.Danger : Palette.Warning;
        TrustText.Text = changed ? L.T("Trust the new certificate") : L.T("Trust this certificate and continue");
        TrustBtn.Style = (Style)FindResource(changed ? "DangerButton" : "PrimaryButton");
        CertPanel.Visibility = Visibility.Visible;
        SetState(changed ? L.T("Certificate changed") : L.T("Check certificate"), changed ? PaletteTone.Danger : PaletteTone.Warning);
        UpdateWebVisibility();
    }

    private static string Clean(string? dn) => string.IsNullOrWhiteSpace(dn) ? "—" : dn.Trim();

    private void OnTrustClick(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _pendingCert is not { } pending) return;
        _profile.PinnedCertificates = CertificatePinning.Pin(_profile.PinnedCertificates, pending.Origin, pending.Sha256, pending.Subject, pending.ValidTo, DateTime.UtcNow);
        _save?.Invoke();
        StatusChanged?.Invoke(L.T("Certificate trusted for {0}", pending.Origin), PaletteTone.Success);
        HideCert();
        if (_demoAddress is not null) return;
        _web?.CoreWebView2?.Navigate(pending.RequestUri.AbsoluteUri);
    }

    private void OnCertCancelClick(object sender, RoutedEventArgs e)
    {
        HideCert();
        SetState(L.T("Not opened"), PaletteTone.Neutral);
        if (_web?.CoreWebView2 is { } core && core.Source is { Length: > 0 } src && !src.StartsWith("about:", StringComparison.Ordinal)) return;
        ShowMessage(L.T("The page was not opened"), L.T("The certificate was not trusted. You can open the device in your default browser instead, or try again."),
            L.T("Try again"), () => { HideMessage(); NavigateHome(); }, L.T("Open in the default browser"), OpenExternal);
        MessageIcon.Data = TryFindResource("GeoShield") as Geometry;
    }

    private void HideCert()
    {
        _pendingCert = null;
        CertPanel.Visibility = Visibility.Collapsed;
        UpdateWebVisibility();
    }

    // ==================== Messages (runtime missing, errors) ====================

    private void ShowRuntimeMissing()
    {
        SetState(L.T("Browser missing"), PaletteTone.Warning);
        ShowMessage(L.T("The built-in browser is not installed"),
            L.T("Device pages open inside Home RMS with Microsoft Edge WebView2, which is not installed on this PC. Open the device in your default browser, or install the WebView2 runtime from Microsoft and try again."),
            L.T("Open in the default browser"), OpenExternal, L.T("Get WebView2"),
            () => OpenUrlExternally("https://developer.microsoft.com/microsoft-edge/webview2/"));
        MessageIcon.Data = TryFindResource("GeoGlobe") as Geometry;
    }

    private void ShowMessage(string title, string body, string primary, Action primaryAction, string? secondary = null, Action? secondaryAction = null)
    {
        LoadingBar.Visibility = Visibility.Collapsed;
        MessageTitle.Text = title;
        MessageBody.Text = body;
        MessagePrimaryBtn.Content = primary;
        _messagePrimary = primaryAction;
        _messageSecondary = secondaryAction;
        MessageSecondaryBtn.Content = secondary ?? "";
        MessageSecondaryBtn.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        MessagePanel.Visibility = Visibility.Visible;
        UpdateWebVisibility();
    }

    private void HideMessage()
    {
        MessagePanel.Visibility = Visibility.Collapsed;
        UpdateWebVisibility();
    }

    private void OnMessagePrimaryClick(object sender, RoutedEventArgs e) => _messagePrimary?.Invoke();
    private void OnMessageSecondaryClick(object sender, RoutedEventArgs e) => _messageSecondary?.Invoke();

    // ==================== Airspace ====================

    /// <summary>
    /// WebView2 is a native child window drawn above all WPF content. Hide it while a card of this view, the HA
    /// dashboard, or a window-level overlay (drawer, dialog) is shown; a still image of the page stands in for it.
    /// </summary>
    public async void SetSuspended(bool suspended)
    {
        if (_suspended == suspended) return;
        _suspended = suspended;
        if (suspended && _web?.CoreWebView2 is not null && _web.Visibility == Visibility.Visible)
        {
            _web.Visibility = Visibility.Hidden; // hide at once so the overlay is never covered
            await FreezeAsync(show: _suspended);
        }
        UpdateWebVisibility();
    }

    private void UpdateWebVisibility()
    {
        var covered = _dashboardMode || CertPanel.Visibility == Visibility.Visible || MessagePanel.Visibility == Visibility.Visible;
        var show = !covered && !_suspended && _demoAddress is null;
        if (_web is not null) _web.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        if (show) PreviewImage.Visibility = Visibility.Collapsed;
        else if (covered) PreviewImage.Visibility = Visibility.Collapsed;
    }

    /// <summary>Puts a still image of the page in place of the live view (screenshots, overlays).</summary>
    private async Task<bool> FreezeAsync(bool show = true)
    {
        if (_web?.CoreWebView2 is not { } core) return false;
        try
        {
            byte[]? png = null;
            using (var stream = new MemoryStream())
            {
                var capture = core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                if (await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(4))) == capture)
                {
                    await capture;
                    png = stream.ToArray();
                }
            }
            if (png is not { Length: > 0 })
            {
                // Some machines never deliver a preview frame (no composition while covered): ask the renderer instead.
                Trace?.Invoke("preview timeout, trying the renderer");
                var call = core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", "{\"format\":\"png\"}");
                if (await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(8))) != call) { Trace?.Invoke("capture timeout"); return false; }
                using var json = System.Text.Json.JsonDocument.Parse(await call);
                png = Convert.FromBase64String(json.RootElement.GetProperty("data").GetString() ?? "");
            }
            Trace?.Invoke("captured " + png.Length);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            PreviewImage.Source = image;
            if (show) PreviewImage.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception ex)
        {
            Trace?.Invoke("capture failed: " + ex.Message);
            return false;
        }
    }

    // ==================== Toolbar ====================

    private void UpdateAddress()
    {
        if (_profile is null) return;
        var source = _demoAddress ?? (_web?.CoreWebView2?.Source is { Length: > 0 } s && !s.StartsWith("about:", StringComparison.Ordinal) ? s : _profile.Url);
        AddressText.Text = source;
        Uri.TryCreate(source, UriKind.Absolute, out var uri);
        var https = uri?.Scheme == Uri.UriSchemeHttps;
        var pinned = https && uri is not null && _profile.PinnedCertificates.Any(p => p.Origin == CertificatePinning.OriginOf(uri)
                                                                                      || p.Origin.StartsWith(uri.Host + ":", StringComparison.OrdinalIgnoreCase));
        SecurityIcon.Data = TryFindResource(https ? "GeoLock" : "GeoInfo") as Geometry ?? TryFindResource("GeoLock") as Geometry;
        SecurityIcon.Stroke = !https ? Palette.Warning : pinned ? Palette.Info : Palette.Success;
        SecurityText.Visibility = !https || pinned ? Visibility.Visible : Visibility.Collapsed;
        SecurityText.Text = !https ? L.T("Not secure") : pinned ? L.T("Pinned certificate") : "";
        SecurityText.Foreground = !https ? Palette.Warning : Palette.Info;
        SecurityIcon.ToolTip = !https
            ? L.T("Plain HTTP: anyone on this network can read this page. Most home devices only offer this.")
            : pinned ? L.T("A certificate you trusted for this device") : L.T("Secure connection");
    }

    private void UpdateNavButtons()
    {
        var core = _web?.CoreWebView2;
        BackBtn.IsEnabled = core?.CanGoBack == true;
        ForwardBtn.IsEnabled = core?.CanGoForward == true;
    }

    private void UpdateZoomText() => ZoomText.Text = Math.Round((_web?.ZoomFactor ?? 1.0) * 100).ToString(CultureInfo.InvariantCulture) + "%";

    private void SetState(string text, PaletteTone tone)
    {
        StateText.Text = text;
        StateText.Foreground = Palette.Fg(tone);
        StateDot.Fill = tone == PaletteTone.Neutral ? Palette.Neutral : Palette.Fg(tone);
        StatePill.Background = Palette.Soft(tone);
    }

    private void Zoom(int direction)
    {
        if (_web is null) return;
        var current = _web.ZoomFactor;
        var next = direction == 0 ? 1.0
            : direction > 0 ? ZoomSteps.FirstOrDefault(z => z > current + 0.001, ZoomSteps[^1])
            : ZoomSteps.LastOrDefault(z => z < current - 0.001, ZoomSteps[0]);
        _web.ZoomFactor = next;
        UpdateZoomText();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => Zoom(+1);
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => Zoom(-1);
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => Zoom(0);
    private void OnBackClick(object sender, RoutedEventArgs e) => _web?.CoreWebView2?.GoBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => _web?.CoreWebView2?.GoForward();

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (_web?.CoreWebView2 is null) { _ = EnsureWebAsync(); return; }
        HideMessage();
        if (_webNavigated) _web.CoreWebView2.Reload(); else NavigateHome();
    }

    private void OnHomeClick(object sender, RoutedEventArgs e)
    {
        if (_web?.CoreWebView2 is null) { _ = EnsureWebAsync(); return; }
        NavigateHome();
    }

    private void OnExternalClick(object sender, RoutedEventArgs e) => OpenExternal();

    private void OpenExternal()
    {
        if (_profile is null) return;
        var current = _web?.CoreWebView2?.Source;
        var url = _demoAddress is null && current is { Length: > 0 } && current.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? current : _profile.Url;
        OpenUrlExternally(url);
    }

    internal static void OpenUrlExternally(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { /* no default browser */ }
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => SetFullScreen(FullScreenToggle.IsChecked == true);

    public void SetFullScreen(bool on)
    {
        _fullScreen = on;
        FullScreenToggle.IsChecked = on;
        ToolbarBorder.Margin = on ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 0, 12);
        PageBorder.CornerRadius = on ? new CornerRadius(0) : (CornerRadius)FindResource("RadiusCard");
        PageBorder.BorderThickness = on ? new Thickness(0) : new Thickness(1);
        FullScreenRequested?.Invoke(on);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.F11:
                SetFullScreen(!_fullScreen);
                e.Handled = true;
                break;
            case Key.Escape when _fullScreen:
                SetFullScreen(false);
                e.Handled = true;
                break;
            case Key.F5 when !_dashboardMode:
                OnReloadClick(this, e);
                e.Handled = true;
                break;
            case Key.Left when alt && !_dashboardMode:
                _web?.CoreWebView2?.GoBack();
                e.Handled = true;
                break;
            case Key.Right when alt && !_dashboardMode:
                _web?.CoreWebView2?.GoForward();
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add when ctrl && !_dashboardMode:
                Zoom(+1);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract when ctrl && !_dashboardMode:
                Zoom(-1);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0 when ctrl && !_dashboardMode:
                Zoom(0);
                e.Handled = true;
                break;
        }
    }

    // ==================== Sample data (screenshots) ====================

    /// <summary>Shows a local sample page as if it were the device's page (screenshot mode: no network).</summary>
    public async Task<bool> ShowDemoPageAsync(NetworkDeviceProfile profile, string html, string address, double zoom = 1.0)
    {
        Open(profile, () => { }, dashboard: false, demoAddress: address);
        if (!await EnsureWebAsync(navigateHome: false) || _web?.CoreWebView2 is null) return false;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? s, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult(e.IsSuccess);
        _web.CoreWebView2.NavigationCompleted += Completed;
        _web.ZoomFactor = zoom;
        _web.Visibility = Visibility.Visible;
        _web.CoreWebView2.NavigateToString(html);
        var loaded = await Task.WhenAny(done.Task, Task.Delay(8000)) == done.Task && done.Task.Result;
        Trace?.Invoke("sample page loaded: " + loaded);
        _web.CoreWebView2.NavigationCompleted -= Completed;
        await Task.Delay(500);
        _demoAddress = address;
        UpdateAddress();
        UpdateZoomText();
        SetState(L.T("Online"), PaletteTone.Success);
        BackBtn.IsEnabled = true;
        var ok = await FreezeAsync();
        _web.Visibility = Visibility.Hidden;
        return ok;
    }

    /// <summary>Screenshot runs: the page area in device pixels.</summary>
    internal (int Width, int Height) PageSizePixels()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return ((int)(WebHost.ActualWidth * dpi.DpiScaleX), (int)(WebHost.ActualHeight * dpi.DpiScaleY));
    }

    /// <summary>Screenshot runs: a still picture of the sample page in place of the live view.</summary>
    internal void ShowDemoImage(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        PreviewImage.Source = image;
        PreviewImage.Visibility = Visibility.Visible;
        if (_web is not null) _web.Visibility = Visibility.Hidden;
        LoadingBar.Visibility = Visibility.Collapsed;
        HideMessage();
        SetState(L.T("Online"), PaletteTone.Success);
    }

    public void ShowDemoCertificate(NetworkDeviceProfile profile, string origin, string sha256, string subject, string issuer, DateTime validTo, string? previousSha256 = null)
    {
        Open(profile, () => { }, dashboard: false, demoAddress: "https://" + origin + "/");
        if (previousSha256 is not null)
            profile.PinnedCertificates = [new PinnedCertificate(origin, previousSha256, subject, DateTime.UtcNow.AddMonths(-3), validTo.AddYears(-1))];
        ShowCertificate(new PendingCertificate(new Uri(_demoAddress!), origin, sha256, subject, issuer, validTo, previousSha256 is not null),
            CertificateProblem.UntrustedIssuer);
    }

    public void ShowDemoDashboard(NetworkDeviceProfile profile, IReadOnlyList<HaEntity> entities, IReadOnlyList<HaArea> areas, string? area = null)
    {
        Open(profile, () => { }, dashboard: false, demoAddress: profile.Url);
        _suppressModeEvent = true;
        _dashboardMode = true;
        DashboardModeBtn.IsChecked = true;
        WebModeBtn.IsChecked = false;
        _suppressModeEvent = false;
        NavRow.Visibility = Visibility.Collapsed;
        ZoomPanel.Visibility = Visibility.Collapsed;
        DashboardHost.Visibility = Visibility.Visible;
        Dashboard.ShowDemo(profile, entities, areas, area);
        SetState(L.T("Online"), PaletteTone.Success);
        UpdateWebVisibility();
    }

    public void ShowDemoRuntimeMissing(NetworkDeviceProfile profile)
    {
        Open(profile, () => { }, dashboard: false, demoAddress: profile.Url);
        ShowRuntimeMissing();
    }
}
