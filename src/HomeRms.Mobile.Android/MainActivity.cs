using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Text.Format;
using Android.Views;
using Android.Views.InputMethods;
using Android.Webkit;
using Android.Widget;
using Android.Window;
using OperationCanceledException = System.OperationCanceledException;
using Color = Android.Graphics.Color;

namespace HomeRms.Mobile.Android;

/// <summary>
/// Home RMS for Android: a native "consoles" screen (discover / saved / manual address, language)
/// plus a locked-down WebView that shows the Controller's Central Hub web console.
/// The app never sees the hub access key or 2FA code: sign-in happens inside the console page and the
/// resulting HttpOnly session cookie stays in the WebView's cookie jar.
/// </summary>
[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    Theme = "@style/Theme.HomeRms",
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard |
                           ConfigChanges.Navigation | ConfigChanges.UiMode)]
public sealed class MainActivity : Activity, IConsoleHost
{
    private const int RequestLanPermission = 201;
    private const int RequestNotifications = 202;
    private const int RequestFileChooser = 203;
    private const string StateScreen = "screen";
    private const string StateConsole = "console";
    private const string KeyAskedNotifications = "asked_notifications";
    private const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";

    private ConsoleStore _store = null!;

    // Consoles screen
    private View _connectScreen = null!;
    private View _savedCard = null!;
    private LinearLayout _savedList = null!;
    private LinearLayout _foundList = null!;
    private ProgressBar _discoverProgress = null!;
    private TextView _discoverStatus = null!;
    private Button _discoverButton = null!;
    private EditText _manualInput = null!;
    private TextView _manualError = null!;
    private Button _manualConnect = null!;
    private TextView _languageChip = null!;

    // Console screen
    private View _consoleScreen = null!;
    private TextView _consoleHost = null!;
    private FrameLayout _webHost = null!;
    private ProgressBar _pageProgress = null!;
    private View _errorView = null!;
    private ImageView _errorIcon = null!;
    private TextView _errorTitle = null!, _errorBody = null!, _errorDetail = null!;
    private WebView _webView = null!;
    private PullRefreshLayout _pull = null!;

    private volatile HubAddress? _current;
    private HubAddress? _loaded;
    private bool _mainFrameFailed;
    private bool _clearHistoryOnFinish;
    private AlertPoller? _poller;
    private CancellationTokenSource? _scanCts;
    private readonly List<HubAddress> _found = [];
    private TaskCompletionSource<bool>? _lanPermissionTcs;
    private IValueCallback? _fileCallback;
    private BackCallback? _backCallback;
    private bool _backRegistered;
    private bool _started;

    public HubAddress? CurrentConsole => _current;

    protected override void AttachBaseContext(Context? @base) =>
        base.AttachBaseContext(@base is null ? null : AppLocale.Wrap(@base));

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);
        _store = new ConsoleStore(this);

        BindViews();
        SetUpEdgeToEdge();
        CreateWebView();
        AlertNotifier.EnsureChannel(this);
        WireEvents();
        RenderSaved();

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _backCallback = new BackCallback(() => HandleBack());

        var screen = savedInstanceState?.GetString(StateScreen);
        var target = savedInstanceState?.GetString(StateConsole) ?? Intent?.GetStringExtra(AlertNotifier.ExtraFromAlert);
        if (screen == "connect")
        {
            if (HubAddress.TryParse(target, out var keep)) _current = keep; // keep "back returns to console"
            ShowConnect();
        }
        else if (HubAddress.TryParse(target, out var a) && _store.All().Any(c => c.Address.Equals(a)))
            _ = OpenConsoleAsync(a!, fromManualEntry: false);
        else if (_store.Last is { } last)
            _ = OpenConsoleAsync(last, fromManualEntry: false);
        else
            ShowConnect();
    }

    // ------------------------------------------------------------------ setup

    private void BindViews()
    {
        _connectScreen = FindViewById(Resource.Id.connect_screen)!;
        _savedCard = FindViewById(Resource.Id.saved_card)!;
        _savedList = FindViewById<LinearLayout>(Resource.Id.saved_list)!;
        _foundList = FindViewById<LinearLayout>(Resource.Id.found_list)!;
        _discoverProgress = FindViewById<ProgressBar>(Resource.Id.discover_progress)!;
        _discoverStatus = FindViewById<TextView>(Resource.Id.discover_status)!;
        _discoverButton = FindViewById<Button>(Resource.Id.discover_button)!;
        _manualInput = FindViewById<EditText>(Resource.Id.manual_input)!;
        _manualError = FindViewById<TextView>(Resource.Id.manual_error)!;
        _manualConnect = FindViewById<Button>(Resource.Id.manual_connect)!;
        _languageChip = FindViewById<TextView>(Resource.Id.language_chip)!;

        _consoleScreen = FindViewById(Resource.Id.console_screen)!;
        _consoleHost = FindViewById<TextView>(Resource.Id.console_host)!;
        _webHost = FindViewById<FrameLayout>(Resource.Id.web_host)!;
        _pageProgress = FindViewById<ProgressBar>(Resource.Id.page_progress)!;
        _errorView = FindViewById(Resource.Id.error_view)!;
        _errorIcon = FindViewById<ImageView>(Resource.Id.error_icon)!;
        _errorTitle = FindViewById<TextView>(Resource.Id.error_title)!;
        _errorBody = FindViewById<TextView>(Resource.Id.error_body)!;
        _errorDetail = FindViewById<TextView>(Resource.Id.error_detail)!;
    }

    /// <summary>
    /// Android 15+ forces edge-to-edge; do it on 11+ too so insets are handled one way everywhere.
    /// The bars stay obsidian because the window background (canvas) shows through them.
    /// </summary>
    private void SetUpEdgeToEdge()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return;
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422 // 35+ is edge-to-edge already; this only opts 30-34 in
            Window!.SetDecorFitsSystemWindows(false);
#pragma warning restore CA1422
        }
        FindViewById(Resource.Id.root)!.SetOnApplyWindowInsetsListener(new InsetsListener());
    }

    private void CreateWebView()
    {
        _webView = new WebView(this);
        AppLocale.ReapplyAfterWebView(this);
        _webView.SetBackgroundColor(Color.ParseColor("#0B1020")); // Aurora canvas: no white flash before the page paints
        _webView.OverScrollMode = OverScrollMode.Never;

        var s = _webView.Settings;
        s.JavaScriptEnabled = true;          // the console is a JS single-page app
        s.DomStorageEnabled = true;
        s.AllowFileAccess = false;           // no file:// access at all
        s.AllowContentAccess = false;        // no content:// access
#pragma warning disable CA1422
        s.AllowFileAccessFromFileURLs = false;
        s.AllowUniversalAccessFromFileURLs = false;
#pragma warning restore CA1422
        s.MixedContentMode = MixedContentHandling.NeverAllow;
        s.SetGeolocationEnabled(false);
        s.JavaScriptCanOpenWindowsAutomatically = false;
        s.SetSupportMultipleWindows(false);
        s.MediaPlaybackRequiresUserGesture = true;
        s.BuiltInZoomControls = true;
        s.DisplayZoomControls = false;
        s.UserAgentString = $"{s.UserAgentString} HomeRmsAndroid/{AppVersion}";
        // Deliberately no AddJavascriptInterface: pages get no bridge into the app.

        _webView.SetWebViewClient(new ConsoleWebViewClient(this));
        _webView.SetWebChromeClient(new ConsoleChromeClient(this));
        var cookies = CookieManager.Instance!;
        cookies.SetAcceptCookie(true);
        cookies.SetAcceptThirdPartyCookies(_webView, false);
#if DEBUG
        WebView.SetWebContentsDebuggingEnabled(true);
#else
        WebView.SetWebContentsDebuggingEnabled(false);
#endif

        _pull = new PullRefreshLayout(this) { CanChildScrollUp = () => _webView.CanScrollVertically(-1) };
        _pull.SetContent(_webView);
        _pull.Refresh += (_, _) => ReloadConsole();
        _webHost.RemoveAllViews();
        _webHost.AddView(_pull, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void WireEvents()
    {
        _discoverButton.Click += async (_, _) => await ToggleScanAsync();
        _manualConnect.Click += async (_, _) => await ConnectManualAsync();
        _manualInput.EditorAction += async (_, e) =>
        {
            e.Handled = e.ActionId == ImeAction.Go || e.ActionId == ImeAction.Done;
            if (e.Handled) await ConnectManualAsync();
        };
        _manualInput.TextChanged += (_, _) => _manualError.Visibility = ViewStates.Gone;
        _languageChip.Click += (_, _) => ShowLanguageDialog();
        _languageChip.ContentDescription = $"{GetString(Resource.String.language)}: {CurrentLanguageName()}";

        FindViewById(Resource.Id.console_reload)!.Click += (_, _) => ReloadConsole();
        FindViewById(Resource.Id.console_switch)!.Click += (_, _) => ShowConnect();
        var more = FindViewById(Resource.Id.console_more)!;
        more.Click += (_, _) => ShowConsoleMenu(more);
        FindViewById(Resource.Id.error_retry)!.Click += (_, _) => ReloadConsole();
        FindViewById(Resource.Id.error_choose)!.Click += (_, _) => ShowConnect();
    }

    // ------------------------------------------------------------------ screens

    private void ShowConnect()
    {
        _consoleScreen.Visibility = ViewStates.Gone;
        _connectScreen.Visibility = ViewStates.Visible;
        _poller?.Stop();
        RenderSaved();
        UpdateBackCallback();
    }

    private void ShowConsoleScreen(HubAddress address)
    {
        _current = address;
        _consoleHost.Text = address.Display;
        _connectScreen.Visibility = ViewStates.Gone;
        _consoleScreen.Visibility = ViewStates.Visible;
        HideKeyboard();
        UpdateBackCallback();
        StartPoller();
    }

    private bool IsConsoleVisible => _consoleScreen.Visibility == ViewStates.Visible;

    private async Task OpenConsoleAsync(HubAddress address, bool fromManualEntry)
    {
        if (!await EnsureLanPermissionAsync())
        {
            ShowConnect();
            ShowManualError(GetString(Resource.String.err_lan_permission));
            return;
        }

        LanVerdict verdict;
        try { verdict = await LanPolicy.CheckAsync(address, CancellationToken.None); }
        catch { verdict = LanVerdict.Unresolvable; }

        if (verdict == LanVerdict.NotPrivate)
        {
            ShowConnect();
            ShowManualError(Fmt(Resource.String.err_public_http, Ltr(address.Display)));
            return;
        }
        if (verdict == LanVerdict.Unresolvable && fromManualEntry)
        {
            ShowManualError(Fmt(Resource.String.err_dns, Ltr(address.Display)));
            return;
        }

        _store.Touch(address);
        var alreadyShowing = address.Equals(_loaded) && !_mainFrameFailed && !string.IsNullOrEmpty(_webView.Url);
        ShowConsoleScreen(address);
        if (verdict == LanVerdict.Unresolvable)
        {
            _loaded = null;
            ShowError(ConsoleErrorKind.Unreachable, "DNS");
            return;
        }
        if (!alreadyShowing) LoadConsole(address);
    }

    private void LoadConsole(HubAddress address)
    {
        HideError();
        _mainFrameFailed = false;
        _clearHistoryOnFinish = true;
        _loaded = address;

        // Language hint for the web console: query string on the first load + a cookie for later pages.
        var lang = AppLocale.Effective(this);
        var cookies = CookieManager.Instance!;
        cookies.SetCookie(address.BaseUrl, $"hrms_lang={lang}; Path=/; SameSite=Strict; Max-Age=31536000");
        cookies.Flush();
        var headers = new Dictionary<string, string>
        {
            ["Accept-Language"] = lang == "he" ? "he-IL,he;q=0.9,en;q=0.6" : "en-US,en;q=0.9",
        };
        _webView.LoadUrl($"{address.BaseUrl}/?lang={lang}", headers);
    }

    private void ReloadConsole()
    {
        if (_current is null) { _pull.Refreshing = false; return; }
        if (_mainFrameFailed || _loaded is null || !_current.Equals(_loaded) || string.IsNullOrEmpty(_webView.Url) || _webView.Url == "about:blank")
            LoadConsole(_current);
        else
        {
            HideError();
            _webView.Reload();
        }
    }

    // ------------------------------------------------------------------ saved consoles

    private void RenderSaved()
    {
        _savedList.RemoveAllViews();
        var all = _store.All();
        _savedCard.Visibility = all.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
        var now = Java.Lang.JavaSystem.CurrentTimeMillis();
        foreach (var c in all)
        {
            var when = c.LastUsedMs > 0
                ? DateUtils.GetRelativeTimeSpanString(c.LastUsedMs, now, DateUtils.MinuteInMillis)?.ToString() ?? ""
                : "";
            var subtitle = c.LastUsedMs <= 0 ? ""
                : now - c.LastUsedMs < 60_000 ? GetString(Resource.String.saved_just_now)
                : Fmt(Resource.String.saved_last_used, when);
            var row = InflateRow(_savedList, c.Address.Display, subtitle, showForget: true);
            row.Click += async (_, _) => await OpenConsoleAsync(c.Address, fromManualEntry: false);
            var forget = row.FindViewById(Resource.Id.item_action)!;
            forget.ContentDescription = $"{GetString(Resource.String.saved_forget)} {c.Address.Display}";
            forget.Click += (_, _) => ConfirmForget(c.Address);
        }
    }

    private View InflateRow(LinearLayout parent, string title, string subtitle, bool showForget)
    {
        var row = LayoutInflater.Inflate(Resource.Layout.item_console, parent, false)!;
        row.FindViewById<TextView>(Resource.Id.item_title)!.Text = title;
        var sub = row.FindViewById<TextView>(Resource.Id.item_subtitle)!;
        sub.Text = subtitle;
        sub.Visibility = subtitle.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        row.FindViewById(Resource.Id.item_action)!.Visibility = showForget ? ViewStates.Visible : ViewStates.Gone;
        row.FindViewById(Resource.Id.item_chevron)!.Visibility = showForget ? ViewStates.Gone : ViewStates.Visible;
        row.ContentDescription = subtitle.Length > 0 ? $"{title}, {subtitle}" : title;
        parent.AddView(row);
        return row;
    }

    private void ConfirmForget(HubAddress address)
    {
        new AlertDialog.Builder(this)
            .SetTitle(Resource.String.saved_forget_title)!
            .SetMessage(Fmt(Resource.String.saved_forget_message, Ltr(address.Display)))!
            .SetNegativeButton(Resource.String.action_cancel, (IDialogInterfaceOnClickListener?)null)!
            .SetPositiveButton(Resource.String.saved_forget_confirm, (_, _) =>
            {
                if (address.Equals(_current))
                {
                    _poller?.Stop();
                    _poller = null;
                    _current = null;
                    _loaded = null;
                    _webView.LoadUrl("about:blank");
                    _webView.ClearHistory();
                }
                _store.Forget(address);
                RenderSaved();
                UpdateBackCallback();
            })!
            .Show();
    }

    // ------------------------------------------------------------------ discovery + manual entry

    private async Task ToggleScanAsync()
    {
        if (_scanCts is not null)
        {
            _scanCts.Cancel();
            return;
        }

        _foundList.RemoveAllViews();
        _found.Clear();
        _discoverStatus.Visibility = ViewStates.Visible;

        if (!await EnsureLanPermissionAsync())
        {
            _discoverStatus.Text = GetString(Resource.String.err_lan_permission);
            return;
        }

        var range = HubDiscovery.GetLocalRange(this);
        if (range is null || range.Hosts.Count == 0)
        {
            _discoverStatus.Text = GetString(Resource.String.discover_no_network);
            return;
        }

        var cts = _scanCts = new CancellationTokenSource();
        var total = range.Hosts.Count;
        var label = Ltr(range.Label);
        _discoverButton.Text = GetString(Resource.String.discover_stop);
        _discoverButton.SetBackgroundResource(Resource.Drawable.bg_button_ghost);
        _discoverButton.SetTextColor(new Color(GetColor(Resource.Color.text)));
        _discoverProgress.Max = total;
        _discoverProgress.Progress = 0;
        _discoverProgress.Visibility = ViewStates.Visible;
        _discoverStatus.Text = Fmt(Resource.String.discover_progress, label, 0, total);

        try
        {
            await HubDiscovery.ScanAsync(range,
                done => RunOnUiThread(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    _discoverProgress.Progress = done;
                    _discoverStatus.Text = Fmt(Resource.String.discover_progress, label, done, total);
                }),
                (address, authRequired) => RunOnUiThread(() => AddFound(address, authRequired)),
                cts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _scanCts = null;
            cts.Dispose();
        }

        if (IsFinishing || IsDestroyed) return;
        _discoverProgress.Visibility = ViewStates.Gone;
        _discoverButton.Text = GetString(Resource.String.discover_again);
        _discoverButton.SetBackgroundResource(Resource.Drawable.bg_button_primary);
        _discoverButton.SetTextColor(new Color(GetColor(Resource.Color.on_accent)));
        _discoverStatus.Text = _found.Count == 0
            ? Fmt(Resource.String.discover_none, label)
            : Resources!.GetQuantityString(Resource.Plurals.discover_found, _found.Count, _found.Count);
    }

    private void AddFound(HubAddress address, bool authRequired)
    {
        if (_found.Contains(address)) return;
        _found.Add(address);
        var row = InflateRow(_foundList, address.Display,
            GetString(authRequired ? Resource.String.console_signin_required : Resource.String.console_open_access), showForget: false);
        row.Click += async (_, _) =>
        {
            _scanCts?.Cancel();
            await OpenConsoleAsync(address, fromManualEntry: false);
        };
    }

    private async Task ConnectManualAsync()
    {
        _manualError.Visibility = ViewStates.Gone;
        if (!HubAddress.TryParse(_manualInput.Text, out var address))
        {
            ShowManualError(GetString(Resource.String.err_invalid_address));
            return;
        }
        if (!_manualConnect.Enabled) return;

        if (!await EnsureLanPermissionAsync())
        {
            ShowManualError(GetString(Resource.String.err_lan_permission));
            return;
        }

        HideKeyboard();
        _manualConnect.Enabled = false;
        _manualConnect.Text = Fmt(Resource.String.manual_checking, Ltr(address!.Display));
        try
        {
            var verdict = await LanPolicy.CheckAsync(address, CancellationToken.None);
            if (verdict == LanVerdict.NotPrivate) { ShowManualError(Fmt(Resource.String.err_public_http, Ltr(address.Display))); return; }
            if (verdict == LanVerdict.Unresolvable) { ShowManualError(Fmt(Resource.String.err_dns, Ltr(address.Display))); return; }

            var probe = await HubDiscovery.ProbeAsync(address, TimeSpan.FromSeconds(5), CancellationToken.None);
            switch (probe.Status)
            {
                case ProbeStatus.Console:
                    _manualInput.Text = "";
                    await OpenConsoleAsync(address, fromManualEntry: true);
                    break;
                case ProbeStatus.NotConsole:
                    ShowManualError(Fmt(Resource.String.err_not_console, Ltr(address.Display)));
                    break;
                default:
                    ShowManualError(Fmt(Resource.String.err_unreachable, Ltr(address.Display)));
                    break;
            }
        }
        catch (Exception)
        {
            ShowManualError(Fmt(Resource.String.err_unreachable, Ltr(address!.Display)));
        }
        finally
        {
            _manualConnect.Enabled = true;
            _manualConnect.Text = GetString(Resource.String.manual_connect);
        }
    }

    private void ShowManualError(string message)
    {
        _manualError.Text = message;
        _manualError.Visibility = ViewStates.Visible;
        _manualError.Parent?.RequestChildFocus(_manualError, _manualError);
    }

    // ------------------------------------------------------------------ console chrome

    private void ShowConsoleMenu(View anchor)
    {
        var menu = new PopupMenu(this, anchor);
        menu.MenuInflater!.Inflate(Resource.Menu.console_menu, menu.Menu);
        menu.MenuItemClick += (_, e) =>
        {
            switch (e.Item?.ItemId)
            {
                case Resource.Id.menu_reload: ReloadConsole(); break;
                case Resource.Id.menu_consoles: ShowConnect(); break;
                case Resource.Id.menu_language: ShowLanguageDialog(); break;
                case Resource.Id.menu_browser:
                    if (_current is not null) OpenExternal(global::Android.Net.Uri.Parse(_current.BaseUrl + "/")!);
                    break;
            }
        };
        menu.Show();
    }

    private void ShowLanguageDialog()
    {
        var current = AppLocale.GetOverride(this);
        var labels = new[]
        {
            GetString(Resource.String.language_system),
            GetString(Resource.String.language_en),
            GetString(Resource.String.language_he),
        };
        var selected = Math.Max(0, Array.IndexOf(AppLocale.Choices, current));
        AlertDialog? dialog = null;
        dialog = new AlertDialog.Builder(this)
            .SetTitle(Resource.String.language)!
            .SetSingleChoiceItems(labels, selected, (_, e) =>
            {
                dialog?.Dismiss();
                var tag = AppLocale.Choices[e.Which];
                if (tag != current) AppLocale.SetOverride(this, tag);
            })!
            .SetNegativeButton(Resource.String.action_cancel, (IDialogInterfaceOnClickListener?)null)!
            .Show();
    }

    private string CurrentLanguageName() =>
        AppLocale.Effective(this) == "he" ? GetString(Resource.String.language_he) : GetString(Resource.String.language_en);

    private void ShowError(ConsoleErrorKind kind, string detail)
    {
        _mainFrameFailed = true;
        _pull.Refreshing = false;
        _pageProgress.Visibility = ViewStates.Gone;
        var display = Ltr(_current?.Display ?? "");

        var (icon, tint, title, body) = kind switch
        {
            ConsoleErrorKind.Offline => (Resource.Drawable.ic_wifi_off, Resource.Color.accent,
                GetString(Resource.String.error_offline_title), GetString(Resource.String.error_offline_body)),
            ConsoleErrorKind.Certificate => (Resource.Drawable.ic_lock, Resource.Color.danger,
                GetString(Resource.String.error_ssl_title), Fmt(Resource.String.error_ssl_body, display)),
            _ => (Resource.Drawable.ic_monitor, Resource.Color.accent,
                GetString(Resource.String.error_title), Fmt(Resource.String.error_body, display)),
        };
        _errorIcon.SetImageResource(icon);
        _errorIcon.ImageTintList = global::Android.Content.Res.ColorStateList.ValueOf(new Color(GetColor(tint)));
        _errorTitle.Text = title;
        _errorBody.Text = body;
        _errorDetail.Text = detail.Length > 0 ? Fmt(Resource.String.error_detail, detail) : "";
        _errorDetail.Visibility = detail.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        _errorView.Visibility = ViewStates.Visible;
        UpdateBackCallback();
    }

    private void HideError()
    {
        _errorView.Visibility = ViewStates.Gone;
    }

    // ------------------------------------------------------------------ IConsoleHost (WebView callbacks, UI thread)

    void IConsoleHost.OnPageStarted(string url)
    {
        if (url == "about:blank") return;
        _pageProgress.Progress = 5;
        _pageProgress.Visibility = ViewStates.Visible;
    }

    void IConsoleHost.OnPageFinished(string url)
    {
        _pageProgress.Visibility = ViewStates.Gone;
        _pull.Refreshing = false;
        if (url == "about:blank" || _mainFrameFailed) return;
        HideError();
        if (_clearHistoryOnFinish)
        {
            _clearHistoryOnFinish = false;
            _webView.ClearHistory(); // back from the first console page returns to the app, not a previous console
        }
        MaybeAskForNotifications();
    }

    void IConsoleHost.OnProgress(int percent)
    {
        _pageProgress.Progress = Math.Max(5, percent);
        if (percent >= 100) _pageProgress.Visibility = ViewStates.Gone;
    }

    void IConsoleHost.OnMainFrameError(ConsoleErrorKind kind, string detail) => ShowError(kind, detail);

    public void OpenExternal(global::Android.Net.Uri uri)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, uri).AddCategory(Intent.CategoryBrowsable).AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, Resource.String.no_browser, ToastLength.Short)!.Show();
        }
    }

    void IConsoleHost.ShowBlockedLink() =>
        Toast.MakeText(this, Resource.String.external_blocked, ToastLength.Short)!.Show();

    bool IConsoleHost.ShowFileChooser(IValueCallback callback, WebChromeClient.FileChooserParams? parameters)
    {
        _fileCallback?.OnReceiveValue(null);
        _fileCallback = callback;
        try
        {
            var intent = parameters?.CreateIntent() ?? new Intent(Intent.ActionGetContent).SetType("*/*").AddCategory(Intent.CategoryOpenable);
            StartActivityForResult(intent, RequestFileChooser);
            return true;
        }
        catch (ActivityNotFoundException)
        {
            _fileCallback = null;
            return false;
        }
    }

    void IConsoleHost.OnRendererGone()
    {
        var reload = _current;
        _webHost.RemoveAllViews();
        _webView.Destroy();
        CreateWebView();
        _loaded = null;
        if (reload is not null && IsConsoleVisible) LoadConsole(reload);
    }

    protected override void OnActivityResult(int requestCode, [GeneratedEnum] Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != RequestFileChooser || _fileCallback is null) return;
        var uris = WebChromeClient.FileChooserParams.ParseResult((int)resultCode, data);
        _fileCallback.OnReceiveValue(uris is null ? null : new Java.Lang.Object(JNIEnv.NewArray(uris), JniHandleOwnership.TransferLocalRef));
        _fileCallback = null;
    }

    // ------------------------------------------------------------------ alerts

    private void StartPoller()
    {
        var hub = _current;
        if (hub is null || !_started || !IsConsoleVisible) return;
        if (_poller is not null && !_poller.Hub.Equals(hub)) { _poller.Stop(); _poller = null; }
        _poller ??= new AlertPoller(this, hub);
        _poller.Start();
    }

    private void MaybeAskForNotifications()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted) return;
        if (_store.Prefs.GetBoolean(KeyAskedNotifications, false)) return;
        _store.Prefs.Edit()!.PutBoolean(KeyAskedNotifications, true)!.Apply();
        RequestPermissions([global::Android.Manifest.Permission.PostNotifications], RequestNotifications);
    }

    // ------------------------------------------------------------------ permissions

    /// <summary>Android 17 (API 37) requires ACCESS_LOCAL_NETWORK for LAN traffic; earlier versions need nothing.</summary>
    private Task<bool> EnsureLanPermissionAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37) || CheckSelfPermission(LocalNetworkPermission) == Permission.Granted)
            return Task.FromResult(true);
        _lanPermissionTcs?.TrySetResult(false);
        _lanPermissionTcs = new TaskCompletionSource<bool>();
        RequestPermissions([LocalNetworkPermission], RequestLanPermission);
        return _lanPermissionTcs.Task;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == RequestLanPermission)
        {
            var ok = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            _lanPermissionTcs?.TrySetResult(ok);
            _lanPermissionTcs = null;
        }
    }

    // ------------------------------------------------------------------ back navigation

    /// <summary>Returns false when the system should handle back (leave the app).</summary>
    private bool HandleBack()
    {
        if (IsConsoleVisible)
        {
            if (_errorView.Visibility != ViewStates.Visible && _webView.CanGoBack())
            {
                _webView.GoBack();
                return true;
            }
            ShowConnect();
            return true;
        }
        if (_current is not null && _loaded is not null && _current.Equals(_loaded))
        {
            ShowConsoleScreen(_current);
            return true;
        }
        return false;
    }

    private void UpdateBackCallback()
    {
        if (_backCallback is null || !OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        var intercept = IsConsoleVisible || (_current is not null && _loaded is not null && _current.Equals(_loaded));
        if (intercept == _backRegistered) return;
        if (intercept) OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, _backCallback);
        else OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_backCallback);
        _backRegistered = intercept;
    }

#pragma warning disable CA1422 // used on Android 12 and older only; 13+ goes through OnBackInvokedCallback
    public override void OnBackPressed()
    {
        if (!HandleBack()) base.OnBackPressed();
    }
#pragma warning restore CA1422

    private sealed class BackCallback(Action onBack) : Java.Lang.Object, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => onBack();
    }

    // ------------------------------------------------------------------ lifecycle

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (HubAddress.TryParse(intent?.GetStringExtra(AlertNotifier.ExtraFromAlert), out var a) &&
            _store.All().Any(c => c.Address.Equals(a)) && !(IsConsoleVisible && a!.Equals(_current)))
            _ = OpenConsoleAsync(a!, fromManualEntry: false);
    }

    protected override void OnStart()
    {
        base.OnStart();
        _started = true;
        StartPoller();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _webView.OnResume();
    }

    protected override void OnPause()
    {
        _webView.OnPause();
        CookieManager.Instance?.Flush();
        base.OnPause();
    }

    protected override void OnStop()
    {
        _started = false;
        _poller?.Stop();
        base.OnStop();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutString(StateScreen, IsConsoleVisible ? "console" : "connect");
        if (_current is not null) outState.PutString(StateConsole, _current.BaseUrl);
    }

    protected override void OnDestroy()
    {
        _scanCts?.Cancel();
        _poller?.Dispose();
        _fileCallback?.OnReceiveValue(null);
        _webHost.RemoveAllViews();
        _webView.Destroy();
        base.OnDestroy();
    }

    // ------------------------------------------------------------------ helpers

    private void HideKeyboard()
    {
        var imm = (InputMethodManager?)GetSystemService(InputMethodService);
        imm?.HideSoftInputFromWindow(_manualInput.WindowToken, HideSoftInputFlags.None);
    }

    private string Fmt(int id, params object[] args) => Res.Fmt(this, id, args);

    /// <summary>Isolates an address/port as left-to-right inside Hebrew sentences (LRI ... PDI).</summary>
    private static string Ltr(string s) => "⁦" + s + "⁩";

    private static string AppVersion =>
        typeof(MainActivity).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";

    private sealed class InsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return insets;
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            var ime = insets.GetInsets(WindowInsets.Type.Ime());
            v.SetPadding(bars.Left, bars.Top, bars.Right, Math.Max(bars.Bottom, ime.Bottom));
            return WindowInsets.Consumed!;
        }
    }
}
