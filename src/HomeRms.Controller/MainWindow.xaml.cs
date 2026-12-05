using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Grpc.Core;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Shared;
using HomeRms.Shared.Network;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<MachineProfile> _machines = new();
    private System.Windows.Data.ListCollectionView? _fleetView;
    private readonly ObservableCollection<FleetActivityEvent> _activityEvents = new();
    // Overview trend: one sample per probe cycle (average RTT / CPU of the online endpoints). Starts
    // empty: the chart shows an empty state instead of made-up numbers until real samples exist.
    private const int TrendSamples = 30;
    private readonly List<int> _latencyHistory = new();
    private readonly List<double> _cpuHistory = new();
    private readonly CentralHubService _centralHub;
    private bool _sidebarCollapsed;
    private MachineProfile? _connectedProfile;
    private RmsConnection? _conn;
    private AgentInfo? _agentInfo;

    // Cached inventory for instant client-side filtering
    private List<AppRow> _allApps = new();
    private List<ProcRow> _allProcs = new();

    // Shell state & history
    private AsyncDuplexStreamingCall<ShellInput, ShellOutput>? _shellCall;
    private readonly SemaphoreSlim _shellWriteLock = new(1, 1);
    private readonly List<string> _shellHistory = new();
    private int _historyIndex = -1;

    // Screen + input state
    private CancellationTokenSource? _streamCts;
    private AsyncClientStreamingCall<InputEvent, InputAck>? _inputCall;
    private Channel<InputEvent>? _inputChannel;
    private int _frameWidth = 1920;
    private int _frameHeight = 1080;
    private bool _controlWanted;
    private bool _isFullScreen;
    private WindowState _prevWindowState = WindowState.Normal;

    private sealed record AppRow(string Name, string Version, string Publisher);
    private sealed record ProcRow(int Pid, string Name, long MemoryMb);

    public MainWindow()
    {
        InitializeComponent();
        InitStreamPresets();

        // Ensure certs exist so probing/connecting works out of the box in dev/home setups
        try { DevCertificates.EnsureDeploymentCertificates(RmsPaths.CertDir, RmsPaths.CertPassword); }
        catch { /* surfaced on connect if missing */ }

        // Screenshot runs decorate the list with sample data: never write it back to machines.json.
        if (IsScreenshotRun) { MachineStore.ReadOnly = true; UiSettings.ReadOnly = true; }
        // Screenshot runs show sample endpoints only: never the real address book.
        foreach (var m in IsScreenshotRun ? new List<MachineProfile>() : MachineStore.Load())
            _machines.Add(m);

        // Endpoint cards get their own view so the fleet filter never touches the Overview list.
        _fleetView = new System.Windows.Data.ListCollectionView(_machines);
        MachinesList.ItemsSource = _fleetView;
        OverviewFleetList.ItemsSource = _machines;
        OverviewEventsList.ItemsSource = _activityEvents;
        FleetActivityList.ItemsSource = _activityEvents;
        if (_machines.Count > 0)
            MachinesList.SelectedIndex = 0;

        _centralHub = new CentralHubService(() => _machines, ProbeAllMachinesAsync, AddActivity, _agentless, _ssh, _alerts);
        _centralHub.Start();
        UpdateHubRelayChip(); // MainWindow.Aurora.cs (re-run after the language is applied)

        InitializeOverhaulServices();
        InitializeFeatureViews();
        InitializeEndpointLocator(); // MainWindow.Locator.cs: follow endpoints whose IP changes
        InitializeShell(); // MainWindow.Shell.cs: live console, sidebar state, nav badges, transitions
        InitializeAurora(); // MainWindow.Aurora.cs: command palette, theme toggle, rail hover, fleet sections
        InitializeHome();   // MainWindow.Home.cs: Home tab, session tab, Manage rail, floating session toolbar
        InitializeRemoteInput(); // MainWindow.RemoteInput.cs: release held keys on focus loss, "Keys" menu
        UpdateDynamicTabVisibility(SelectedMachine);

        AddActivity("mTLS", "Central Hub & Operations Console initialized. Mutual-TLS X.509 PKI ready.");
        UpdateOverviewMetrics();
        StartInactivityTimer();

        ShellOutput.Text =
            "Home RMS Interactive PowerShell Console\r\n" +
            "Connected over Mutual TLS (HTTP/2). Every command executed here is recorded in the remote agent's visible activity log.\r\n" +
            "------------------------------------------------------------\r\n";

        DeployOutputBox.Text = FilesV.LogBox.Text =
            "Home RMS Silent Software Deployment Console\r\n" +
            "Drop .exe, .msi, .msp, .ps1, .cmd or .bat files on this page to stream them over mTLS and run them silently on the remote computer.\r\n" +
            "------------------------------------------------------------\r\n";

        Loaded += OnWindowLoaded;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            var shotDir = GetArg(args, "--screenshot-dir");
            var portArg = GetArg(args, "--port");
            if (!string.IsNullOrWhiteSpace(shotDir))
            {
                var port = int.TryParse(portArg, out var p) ? p : RmsPaths.DefaultPort;
                // --screenshot-set deploy: only the Deploy sub-views (no agent connection needed).
                if (string.Equals(GetArg(args, "--screenshot-set"), "deploy", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(shotDir);
                    LockOverlay.Visibility = Visibility.Collapsed;
                    AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
                    await CaptureDeployScreenshotsAsync(shotDir);
                    Application.Current.Shutdown(0);
                    Environment.Exit(0);
                    return;
                }
                // --screenshot-set tv: only the Smart TV pages (sample TVs, nothing sent on the network).
                if (string.Equals(GetArg(args, "--screenshot-set"), "tv", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(shotDir);
                    LockOverlay.Visibility = Visibility.Collapsed;
                    AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
                    await CaptureTvScreenshotsAsync(shotDir);
                    Application.Current.Shutdown(0);
                    Environment.Exit(0);
                    return;
                }
                // --screenshot-set devices: only the Smart home & devices pages (sample devices and a local sample page, no network).
                if (string.Equals(GetArg(args, "--screenshot-set"), "devices", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(shotDir);
                    LockOverlay.Visibility = Visibility.Collapsed;
                    AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
                    await CaptureDeviceScreenshotsAsync(shotDir);
                    Application.Current.Shutdown(0);
                    Environment.Exit(0);
                    return;
                }
                // --screenshot-set printers: the printer tab, Print dialog and Quick actions (sample data, no network).
                if (string.Equals(GetArg(args, "--screenshot-set"), "printers", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(shotDir);
                    LockOverlay.Visibility = Visibility.Collapsed;
                    AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
                    await CapturePrinterScreenshotsAsync(shotDir);
                    Application.Current.Shutdown(0);
                    Environment.Exit(0);
                    return;
                }
                await RunAutomatedScreenshotsAsync(shotDir, port);
                return;
            }

            ApplyStartupLock();

            await ProbeAllMachinesAsync();
            _ = CheckGitHubUpdateInBackgroundAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = Short(ex);
        }
    }

    private AvailableUpdate? _pendingUpdate;
    private string? _lastNotifiedUpdateTag;
    private System.Windows.Threading.DispatcherTimer? _controllerUpdateTimer;

    private void StyleUpdateAvailable()
    {
        UpdateBtn.Background = Palette.Success;
        UpdateBtn.BorderBrush = Palette.SuccessLine;
        UpdateBtn.Foreground = Palette.TextOnAccent;
    }

    private async Task CheckGitHubUpdateInBackgroundAsync()
    {
        await CheckGitHubUpdateOnceAsync(initialDelayMs: 2500);
        if (_controllerUpdateTimer is null && !IsScreenshotRun)
        {
            _controllerUpdateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
            _controllerUpdateTimer.Tick += async (_, _) => await CheckGitHubUpdateOnceAsync(initialDelayMs: 0);
            _controllerUpdateTimer.Start();
            Closed += (_, _) => _controllerUpdateTimer?.Stop();
        }
    }

    private async Task CheckGitHubUpdateOnceAsync(int initialDelayMs)
    {
        try
        {
            if (initialDelayMs > 0) await Task.Delay(initialDelayMs);
            var update = await ControllerUpdater.CheckForUpdateAsync();
            if (update is not null)
            {
                _pendingUpdate = update;
                UpdateBtn.Content = L.T("Update {0}", update.Tag);
                StyleUpdateAvailable();
                UpdateBtn.ToolTip = L.T("New version {0} available on GitHub. Click to update & restart.", update.Tag);

                if (!string.Equals(_lastNotifiedUpdateTag, update.Tag, StringComparison.OrdinalIgnoreCase))
                {
                    _lastNotifiedUpdateTag = update.Tag;
                    AddActivity("UPDATE", $"Controller update {update.Tag} is available on GitHub.");
                    if (_alerts.Thresholds.AlertOnControllerUpdate)
                    {
                        _alerts.Raise(
                            L.T("Central Console"),
                            L.T("GitHub Releases"),
                            AlertSeverity.Info,
                            L.T("Console update available: {0}", update.Tag),
                            L.T("Home RMS Console {0} is ready (running v{1}.{2}.{3}). Click Updates in the top bar to install.", update.Tag, ControllerUpdater.CurrentVersion.Major, ControllerUpdater.CurrentVersion.Minor, ControllerUpdater.CurrentVersion.Build),
                            cooldownMinutes: 60,
                            category: AlertCategory.ControllerUpdate);
                    }
                }
            }
            else
            {
                UpdateBtn.Content = $"v{ControllerUpdater.CurrentVersion.Major}.{ControllerUpdater.CurrentVersion.Minor}.{ControllerUpdater.CurrentVersion.Build}";
            }
        }
        catch { /* offline or rate-limited; ignore silently */ }
    }

    private async void OnCheckOrApplyUpdateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            UpdateBtn.IsEnabled = false;
            if (_pendingUpdate is null)
            {
                UpdateBtn.Content = L.T("Checking…");
                _pendingUpdate = await ControllerUpdater.CheckForUpdateAsync();
                if (_pendingUpdate is null)
                {
                    UpdateBtn.Content = $"v{ControllerUpdater.CurrentVersion.Major}.{ControllerUpdater.CurrentVersion.Minor}.{ControllerUpdater.CurrentVersion.Build}";
                    RtlMessageBox.Show(L.T("You are running the latest version (v{0}).", ControllerUpdater.CurrentVersion),
                        L.T("Home RMS — Up to Date"), MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                UpdateBtn.Content = L.T("Update {0}", _pendingUpdate.Tag);
                StyleUpdateAvailable();
                return;
            }

            if (RtlMessageBox.Show(L.T("Download and install Home RMS Controller {0} from GitHub now?\n\nThe app will restart automatically.", _pendingUpdate.Tag),
                    L.T("Home RMS — Update Available"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            await ControllerUpdater.DownloadAndApplyAsync(_pendingUpdate, msg => UpdateBtn.Content = msg);
            Application.Current.Shutdown(0);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            RtlMessageBox.Show(L.T("Update failed:\n\n{0}", ex.Message), L.T("Home RMS — Update Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            UpdateBtn.IsEnabled = true;
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    // ---------------- Navigation & Sidebar ----------------
    private void OnNavTabChanged(object sender, RoutedEventArgs e)
    {
        if (OverviewPanel is null || FleetPanel is null || InventoryPanel is null || DesktopPanel is null || ShellPanel is null || DeployPanel is null || SystemPanel is null) return;
        EnforceSingleNav(sender as RadioButton); // MainWindow.Home.cs: tabs (header) and rail items form one group

        if (_isFullScreen && NavDesktop.IsChecked != true)
            SetFullScreen(false);
        if (_deviceFullScreen && NavDevice.IsChecked != true)
            SetDeviceFullScreen(false); // MainWindow.Devices.cs

        OverviewPanel.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FleetPanel.Visibility = NavFleet.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        InventoryPanel.Visibility = NavInventory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DesktopPanel.Visibility = NavDesktop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TvPanel.Visibility = NavTv.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DevicePanel.Visibility = NavDevice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ShellPanel.Visibility = NavShell.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DeployPanel.Visibility = NavDeploy.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        WebUiPanel.Visibility = NavWebUi.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        var showSettings = NavUpdates.IsChecked == true || NavSystem.IsChecked == true;
        SystemPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;

        if (showSettings)
        {
            if (_win11Page is null) InitWin11Settings();
            if (NavUpdates.IsChecked == true)
                SelectWin11Page(SystemCatalog.Win11Pages.FirstOrDefault(p => p.Id == "updates") ?? SystemCatalog.Win11Pages[0]);
            else if (NavSystem.IsChecked == true && _win11Page?.Id == "updates")
                SelectWin11Page(SystemCatalog.Win11Pages[0]);
        }

        UpdateFeatureViewVisibility();
        UpdateShellMode();    // MainWindow.Home.cs: Home / Manage / session tab states and the rail
        AnimateActivePanel(); // MainWindow.Shell.cs
    }

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        ApplySidebarState(animate: true); // MainWindow.Shell.cs
        _ui.SidebarCollapsed = _sidebarCollapsed;
        _ui.Save();
    }

    private void OnGoToFleetClick(object sender, RoutedEventArgs e) => NavFleet.IsChecked = true;

    private void OnOpenAboutClick(object sender, RoutedEventArgs e)
    {
        var v = ControllerUpdater.CurrentVersion;
        AboutVersionText.Text = $"v{v.Major}.{v.Minor}.{v.Build}";
        var cert = ControllerIdentity.GetOrCreateUniqueControllerCert();
        AboutFingerprintBox.Text = ControllerIdentity.GetSha256Fingerprint(cert);
        var cfg = TwoFactorStore.LoadController();
        Require2FaStartupCheck.IsChecked = cfg.RequireOnStartupOrPair;
        AllowPasskeyCheck.IsChecked = cfg.AllowPasskey;
        AboutTotpSecretBox.Text = cfg.TotpSecret;
        RememberDaysBox.Text = (cfg.RememberDays <= 0 ? 30 : cfg.RememberDays).ToString();
        AboutBackupCodesBox.Text = string.Join("   ", cfg.BackupCodes ?? []);
        var uri = TotpHelper.BuildOtpAuthUri("HomeRMS-Controller", Environment.MachineName, cfg.TotpSecret);
        var qrBytes = TotpHelper.GenerateQrPng(uri, 5);
        using (var ms = new MemoryStream(qrBytes))
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            AboutQrImage.Source = bmp;
        }
        AboutHubKeyBox.Text = _centralHub.AccessKey ?? "(unavailable)";
        AboutHubKeyLabel.Text = L.T("Hub relay access key (mobile web app on http://{0}:{1}/)", Environment.MachineName, _centralHub.Port);
        HubRequireAuthCheck.IsChecked = _centralHub.Settings.RequireAuth;
        AboutOverlay.Visibility = Visibility.Visible;
        _ = RefreshSecuritySectionAsync();
    }

    private void OnCopyHubKeyClick(object sender, RoutedEventArgs e)
    {
        if (_centralHub.AccessKey is not { } key) return;
        try
        {
            Clipboard.SetText(key);
            StatusText.Text = L.T("Copied the hub relay access key to the clipboard.");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Could not copy to the clipboard: {0}", ex.Message);
        }
    }

    private void OnRegenerateHubKeyClick(object sender, RoutedEventArgs e)
    {
        if (RtlMessageBox.Show(this, L.T("Generate a new hub access key? Every phone or browser signed in to the hub relay is signed out."),
                L.T("Home RMS - Hub relay"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        AboutHubKeyBox.Text = _centralHub.RegenerateAccessKey();
    }

    private void OnToggleHubAuth(object sender, RoutedEventArgs e)
    {
        if (AboutOverlay.Visibility != Visibility.Visible) return;
        var required = HubRequireAuthCheck.IsChecked == true;
        if (!required && RtlMessageBox.Show(this,
                L.T("Turn off sign-in for the hub relay?\n\nAnyone who can reach this PC on the network could then list endpoints, run commands and view screens through the relay without a password."),
                L.T("Home RMS - Hub relay"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            HubRequireAuthCheck.IsChecked = true;
            return;
        }
        _centralHub.SetRequireAuth(required);
    }

    private void OnToggleStartup2Fa(object sender, RoutedEventArgs e)
    {
        if (AboutOverlay.Visibility != Visibility.Visible) return;
        var cfg = TwoFactorStore.LoadController() with { RequireOnStartupOrPair = Require2FaStartupCheck.IsChecked == true };
        TwoFactorStore.SaveController(cfg);
    }

    private void OnCopyController2FaUriClick(object sender, RoutedEventArgs e)
    {
        var cfg = TwoFactorStore.LoadController();
        Clipboard.SetText(TotpHelper.BuildOtpAuthUri("HomeRMS-Controller", Environment.MachineName, cfg.TotpSecret));
        StatusText.Text = L.T("Copied Controller 2FA Authenticator URI to clipboard.");
    }

    private void OnCopyPinCommandClick(object sender, RoutedEventArgs e)
    {
        var fp = ControllerIdentity.NormalizeFingerprint(AboutFingerprintBox.Text);
        Clipboard.SetText($"HomeRmsAgent.exe --install --silent --pin {fp}");
        StatusText.Text = L.T("Copied Agent --pin command to clipboard.");
    }

    private void OnCloseAboutClick(object sender, RoutedEventArgs e)
    {
        ClearAboutSecretInputs();
        AboutOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnOpenProjectLinkClick(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }
        catch { }
    }

    // ---------------- System & Settings Operations ----------------
    private SystemCatalog.Win11SettingsPage? _win11Page;
    private string _win11LastArea = "system";
    private SystemCatalog.Table _sysTable = SystemCatalog.Table.Empty;
    private List<Dictionary<string, string>> _sysVisible = new();

    private void InitWin11Settings()
    {
        Win11SidebarPanel.Children.Clear();
        foreach (var page in SystemCatalog.Win11Pages)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = page.Icon,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Width = 34,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = page.Title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var item = new Button
            {
                Content = row,
                Tag = page,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(10, 7, 10, 7),
                Style = (Style)FindResource("SubtleButton"),
                BorderThickness = new Thickness(0),
                MinHeight = 32
            };
            item.Click += (_, _) => { if (!ReferenceEquals(_win11Page, page)) SelectWin11Page(page); };
            Win11SidebarPanel.Children.Add(item);
        }
        SelectWin11Page(SystemCatalog.Win11Pages[0]);
    }

    private void SelectWin11Page(SystemCatalog.Win11SettingsPage page)
    {
        _win11Page = page;
        foreach (Button item in Win11SidebarPanel.Children)
        {
            var active = ReferenceEquals(item.Tag, page);
            item.Background = active ? Palette.AccentSoft : Brushes.Transparent;
            item.Foreground = active ? Palette.TextPrimary : Palette.TextSecondary;
            item.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        if (!string.IsNullOrEmpty(SettingsSearchBox.Text))
            SettingsSearchBox.Text = "";

        Win11PageTitle.Text = L.T(page.Title);
        Win11PageSubtitle.Text = L.T(page.Subtitle);
        SystemTargetLabel.Text = L.T("Target — {0}", L.T(page.TargetHint));
        SystemExtraLabel.Text = L.T("Extra — {0}", L.T(page.Items.FirstOrDefault(i => i.ExtraHint is not null)?.ExtraHint ?? "(optional)"));
        RenderWin11Cards(page.Items);
    }

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_win11Page is null) return;
        var q = SettingsSearchBox.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            Win11PageTitle.Text = L.T(_win11Page.Title);
            Win11PageSubtitle.Text = L.T(_win11Page.Subtitle);
            RenderWin11Cards(_win11Page.Items);
            return;
        }

        var matches = SystemCatalog.Win11Pages
            .SelectMany(p => p.Items)
            .Where(i => i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Win11PageTitle.Text = L.T("Search: \u201c{0}\u201d", q);
        Win11PageSubtitle.Text = matches.Count == 1 ? L.T("1 matching operation") : L.T("{0} matching operations", matches.Count);
        RenderWin11Cards(matches);
    }

    private void RenderWin11Cards(IReadOnlyList<SystemCatalog.Win11SettingItem> items)
    {
        Win11CardsPanel.Children.Clear();
        foreach (var item in items)
        {
            var card = new Border
            {
                Style = (Style)FindResource("CardStyle"),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var dock = new DockPanel();
            var btn = new Button
            {
                Content = item.ButtonLabel,
                Style = (Style)FindResource(item.Dangerous ? "DangerButton" : "GhostButton"),
                MinWidth = 104,
                Padding = new Thickness(12, 4, 12, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (item.Dangerous) btn.ToolTip = L.T("Modifies remote endpoint configuration — confirmation required");
            DockPanel.SetDock(btn, Dock.Right);
            btn.Click += async (_, _) => await RunWin11ItemAsync(item);

            var tagBorder = new Border
            {
                Background = Palette.AccentSoft,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Area,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AccentBrush")
                }
            };
            DockPanel.SetDock(tagBorder, Dock.Left);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            textStack.Children.Add(new TextBlock { Text = item.Title, FontSize = 13, FontWeight = FontWeights.SemiBold });
            var sub = new TextBlock
            {
                Text = item.Subtitle,
                FontSize = 12,
                Foreground = (Brush)FindResource("MutedBrush"),
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            textStack.Children.Add(sub);

            dock.Children.Add(btn);
            dock.Children.Add(tagBorder);
            dock.Children.Add(textStack);
            card.Child = dock;
            Win11CardsPanel.Children.Add(card);
        }
    }

    private async Task RunWin11ItemAsync(SystemCatalog.Win11SettingItem item)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;

        var target = string.IsNullOrWhiteSpace(SystemTargetBox.Text) && !string.IsNullOrWhiteSpace(item.DefaultTarget)
            ? item.DefaultTarget!
            : SystemTargetBox.Text.Trim();
        var extra = string.IsNullOrWhiteSpace(SystemExtraBox.Text) && !string.IsNullOrWhiteSpace(item.DefaultExtra)
            ? item.DefaultExtra!
            : SystemExtraBox.Text.Trim();

        if (item.NeedsTarget && target.Length == 0)
        {
            SystemMessageText.Text = L.T("[WARN] '{0}' requires a Target ({1}).", L.T(item.Title), L.T(_win11Page?.TargetHint ?? ""));
            SystemMessageText.Foreground = ConsoleWarnBrush;
            return;
        }

        if (item.Dangerous && RtlMessageBox.Show(
                L.T("{0}\nTarget: {1}\n\nApply this on {2}?", item.Title, (target.Length == 0 ? L.T("(none)") : target), _agentInfo?.MachineName ?? L.T("the remote PC")),
                L.T("Home RMS — Confirm Operation"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _win11LastArea = item.Area;
        try
        {
            SystemMessageText.Text = L.T("Executing {0}/{1}…", item.Area, item.Action);
            SystemMessageText.Foreground = ConsoleMutedBrush;
            var res = await _conn!.Client.SystemOpAsync(
                new SystemOpRequest { Area = item.Area, Action = item.Action, Target = target, Extra = extra },
                deadline: DateTime.UtcNow.AddMinutes(item.LongRunning ? 50 : 2.2));

            SystemAdminText.Text = res.IsElevated ? "AGENT: ADMINISTRATOR" : "AGENT: STANDARD USER";
            SetPill(SystemAdminBadge, SystemAdminText, res.IsElevated ? Tone.Success : Tone.Caution);

            SetSystemTable(SystemCatalog.ParseTable(res.JsonData));
            SystemMessageText.Text = (res.Success ? "[OK] " : "[ERR] ") + res.Message;
            SystemMessageText.Foreground = res.Success ? ConsoleOkBrush : ConsoleErrorBrush;
        }
        catch (Exception ex)
        {
            SystemMessageText.Text = "[ERR] " + Short(ex);
            SystemMessageText.Foreground = ConsoleErrorBrush;
        }
    }

    private void SetSystemTable(SystemCatalog.Table table)
    {
        _sysTable = table;
        ApplySystemFilter();
    }

    private void ApplySystemFilter()
    {
        if (SystemRowsList is null) return;
        var q = SystemFilterBox?.Text?.Trim() ?? "";
        _sysVisible = _sysTable.Rows
            .Where(r => q.Length == 0 || r.Values.Any(v => v.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        SystemHeaderText.Text = _sysTable.Columns.Count == 0 ? "" : _sysTable.FormatHeader();
        SystemRowsList.ItemsSource = _sysVisible.Select(_sysTable.FormatRow).ToList();
    }

    private void OnSystemFilterChanged(object sender, TextChangedEventArgs e) => ApplySystemFilter();

    private void OnSystemRowSelected(object sender, SelectionChangedEventArgs e)
    {
        var i = SystemRowsList.SelectedIndex;
        if (i < 0 || i >= _sysVisible.Count) return;
        var target = SystemCatalog.TargetFromRow(_win11LastArea, _sysVisible[i]);
        if (target.Length > 0) SystemTargetBox.Text = target;
    }

    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private System.Windows.Threading.DispatcherTimer? _inactivityTimer;

    private int _autoLockMinutes = Util.AutoLockSetting.DefaultMinutes; // 0 = off
    private long _lastActivityTick;

    private void StartInactivityTimer()
    {
        _autoLockMinutes = Util.AutoLockSetting.Load();
        BuildAutoLockSettingRow();

        // Mouse presses arrive through the XAML PreviewMouseDown hook; keys through OnWindowPreviewKeyDown.
        PreviewMouseMove += (_, _) => { if (IsActive) MarkActivity(); };
        PreviewMouseWheel += (_, _) => MarkActivity();
        PreviewTouchDown += (_, _) => MarkActivity();

        _inactivityTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _inactivityTimer.Tick += (_, _) =>
        {
            var minutes = _autoLockMinutes;
            // Idle = no input anywhere on this PC: activity in other apps, on the remote screen or in full screen
            // (keyboard hook) also counts, so the console never locks while the user is actively at the computer.
            var appIdle = DateTime.UtcNow - _lastActivityUtc;
            var idle = Util.SystemIdle.GetIdleTime() is { } systemIdle && systemIdle < appIdle ? systemIdle : appIdle;
            if (minutes > 0 && !IsConsoleLocked && idle >= TimeSpan.FromMinutes(minutes))
            {
                ShowLockOverlay(L.T("Locked after {0} of inactivity.", Util.AutoLockSetting.Label(minutes)));
            }
        };
        _inactivityTimer.Start();
    }

    /// <summary>Records operator activity, at most once a second (mouse moves fire very often).</summary>
    private void MarkActivity()
    {
        var now = Environment.TickCount64;
        if (now - _lastActivityTick < 1000) return;
        _lastActivityTick = now;
        _lastActivityUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Adds an "Auto-lock after inactivity" choice below "Remember device (days)" in the security settings,
    /// built in code (no XAML change). Saved to %AppData%\HomeRMS\auto-lock.json.
    /// </summary>
    private void BuildAutoLockSettingRow()
    {
        if (RememberDaysBox?.Parent is not Panel row || row.Parent is not Panel column) return;

        var combo = new ComboBox { Width = 120, ToolTip = L.T("Lock the console after this long without mouse or keyboard activity") };
        foreach (var m in Util.AutoLockSetting.Choices)
            combo.Items.Add(new ComboBoxItem { Content = Util.AutoLockSetting.Label(m), Tag = m });
        combo.SelectedIndex = Math.Max(0, Util.AutoLockSetting.Choices.ToList().IndexOf(_autoLockMinutes));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not ComboBoxItem { Tag: int minutes } || minutes == _autoLockMinutes) return;
            _autoLockMinutes = minutes;
            _lastActivityUtc = DateTime.UtcNow;
            Util.AutoLockSetting.Save(minutes);
            AddActivity("SECURITY", minutes == 0
                ? L.T("Console auto-lock turned off.")
                : L.T("Console auto-lock set to {0} of inactivity.", Util.AutoLockSetting.Label(minutes)));
        };

        var label = new TextBlock { Text = L.T("Auto-lock after inactivity"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        if (TryFindResource("MetaText") is Style meta) label.Style = meta;
        var newRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        newRow.Children.Add(label);
        newRow.Children.Add(combo);
        column.Children.Insert(column.Children.IndexOf(row) + 1, newRow);
    }

    private void OnDashboardActivity(object sender, MouseButtonEventArgs e) => _lastActivityUtc = DateTime.UtcNow;

    private void OnLockDashboardClick(object sender, RoutedEventArgs e) => ShowLockOverlay(null);

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        _lastActivityUtc = DateTime.UtcNow;
        // While locked, keyboard input may only reach the lock overlay (no shortcuts, no remote input).
        if (IsConsoleLocked)
        {
            var isAltF4 = e.Key == Key.System && e.SystemKey == Key.F4;
            if (!isAltF4 && !IsInsideLockOverlay(Keyboard.FocusedElement))
            {
                e.Handled = true;
                FocusLockInput();
            }
            return;
        }
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && !_isFullScreen && !ScreenImage.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            FocusCommandPalette(); // MainWindow.Aurora.cs
            return;
        }
        if (e.Key == Key.Oem3 && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SetConsoleOpen(ConsoleDrawer.Visibility != Visibility.Visible, persist: true);
            return;
        }
        // Device tab: F11 / Esc toggle its own full screen (every other key belongs to the device's page)
        if (NavDevice.IsChecked == true && DeviceAddOverlay.Visibility != Visibility.Visible &&
            (e.Key == Key.F11 || (e.Key == Key.Escape && _deviceFullScreen)))
        {
            e.Handled = true;
            SetDeviceFullScreen(e.Key == Key.F11 && !_deviceFullScreen);
            return;
        }
        if (e.Key == Key.F11 || IsCtrlAltBreak(e))
        {
            e.Handled = true;
            if (NavDesktop.IsChecked != true)
                NavDesktop.IsChecked = true;
            SetFullScreen(!_isFullScreen);
            return;
        }
        // Like mstsc, Esc belongs to the remote PC in full screen (leave with Ctrl+Alt+Break, F11 or the bar);
        // without input control there is nothing to send it to, so it leaves full screen.
        if (e.Key == Key.Escape && _isFullScreen && _inputCall is null)
        {
            e.Handled = true;
            SetFullScreen(false);
            return;
        }

        // Smart TV remote: arrows, Enter, Backspace / Esc (Back), + / - (volume), M (mute), H (Home), digits
        if (NavTv.IsChecked == true && TvAddOverlay.Visibility != Visibility.Visible &&
            Keyboard.FocusedElement is not (TextBox or PasswordBox or ComboBox or ComboBoxItem) && TvView.HandleKey(e))
        {
            e.Handled = true;
            return;
        }

        // Forward all keyboard input to the remote PC when Remote Desktop control is active
        // and the user is not typing into a toolbar TextBox (FPS / Quality).
        if (NavDesktop.IsChecked == true && _inputCall is not null &&
            Keyboard.FocusedElement is not (TextBox or PasswordBox))
        {
            OnScreenKeyDown(sender, e);
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsConsoleLocked) return;
        if (NavDesktop.IsChecked == true && _inputCall is not null &&
            Keyboard.FocusedElement is not (TextBox or PasswordBox))
        {
            OnScreenKeyUp(sender, e);
        }
    }

    private void OnToggleFullScreenClick(object sender, RoutedEventArgs e) => SetFullScreen(!_isFullScreen);

    private void SetFullScreen(bool fullScreen)
    {
        if (_isFullScreen == fullScreen) return;
        _isFullScreen = fullScreen;

        if (fullScreen)
        {
            RailColumn.Width = new GridLength(0);
            RailBorder.Visibility = Visibility.Collapsed;
            TopBarBorder.Visibility = Visibility.Collapsed;
            StatusBarBorder.Visibility = Visibility.Collapsed;
            DesktopToolbarBorder.Visibility = Visibility.Collapsed;
            SessionToolbarHandle.Visibility = Visibility.Collapsed;
            SetConsoleChromeHidden(true); // MainWindow.Shell.cs
            WorkspaceGrid.Margin = new Thickness(0);
            ScreenCanvasBorder.CornerRadius = new CornerRadius(0);
            ScreenCanvasBorder.BorderThickness = new Thickness(0);
            EnterNativeFullScreen(); // MainWindow.FullScreen.cs: borderless on this monitor, bar, keyboard capture
            ScreenImage.Focus();
        }
        else
        {
            ReleaseHeldRemoteInput(); // leaving full screen: nothing may stay pressed remotely
            ExitNativeFullScreen();   // MainWindow.FullScreen.cs

            RailColumn.Width = GridLength.Auto;
            RailBorder.Visibility = Visibility.Visible;
            TopBarBorder.Visibility = Visibility.Visible;
            StatusBarBorder.Visibility = Visibility.Visible;
            DesktopToolbarBorder.Visibility = Visibility.Visible;
            SessionToolbarHandle.Visibility = Visibility.Visible;
            SetConsoleChromeHidden(false);
            WorkspaceGrid.Margin = (Thickness)FindResource("PageMargin");
            ScreenCanvasBorder.CornerRadius = (CornerRadius)FindResource("RadiusCard");
            ScreenCanvasBorder.BorderThickness = new Thickness(1);
            FullscreenHud.Visibility = Visibility.Collapsed;
            UpdateShellMode(); // MainWindow.Home.cs: the rail and margins follow the active tab
        }
    }

    // ---------------- Machine List, Drawer & Probing ----------------
    private void OnOpenAddEndpointDrawerClick(object sender, RoutedEventArgs e)
    {
        DrawerTitleText.Text = L.T("Add Managed Endpoint");
        NameBox.Text = "";
        HostBox.Text = "";
        PortBox.Text = "7443";
        MacBox.Text = "";
        SetupConnectUsing(null); // MainWindow.Locator.cs
        EndpointDrawerOverlay.Visibility = Visibility.Visible;
        NameBox.Focus();
    }

    private void OnCloseEndpointDrawerClick(object sender, RoutedEventArgs e)
        => EndpointDrawerOverlay.Visibility = Visibility.Collapsed;

    private void OnCardEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineProfile m }) return;
        MachinesList.SelectedItem = m;
        DrawerTitleText.Text = L.T("Edit {0}", m.DisplayTitle);
        NameBox.Text = m.Name;
        HostBox.Text = m.Host;
        PortBox.Text = m.Port.ToString();
        MacBox.Text = m.MacAddress;
        SetupConnectUsing(m); // MainWindow.Locator.cs
        EndpointDrawerOverlay.Visibility = Visibility.Visible;
    }

    private void OnFleetFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_fleetView is null) return;
        var q = FleetFilterBox?.Text?.Trim() ?? "";
        _fleetView.Filter = q.Length == 0
            ? null
            : o => o is MachineProfile m &&
                   (m.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    m.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    m.OsTag.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void OnClearActivityLogClick(object sender, RoutedEventArgs e) => _activityEvents.Clear();

    private void OnMachineSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile m) return;
        NameBox.Text = m.Name;
        HostBox.Text = m.Host;
        PortBox.Text = m.Port.ToString();
        MacBox.Text = m.MacAddress;
        EndpointKindCombo.SelectedIndex = (int)m.Kind;
        UsernameBox.Text = m.Username;
        EndpointPasswordBox.Password = "";
        SshPortBox.Text = m.SshPort.ToString();
        SshKeyBox.Text = m.SshKeyPath;
        WebUrlBox.Text = m.WebUrl;
        UseMultimonCheck.IsChecked = m.UseRdpMultimon;
        UpdateDynamicTabVisibility(m);

        if (_conn is null)
        {
            TargetTitleText.Text = m.DisplayTitle;
            StatusText.Text = $"{m.Address}  ·  {m.ModeBadge}";
        }
    }

    private async void OnMachineDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile m) return;
        await ConnectToProfileAsync(m);
    }

    private void OnSaveMachineClick(object sender, RoutedEventArgs e)
    {
        var draft = BuildProfileFromDrawer();
        if (!ValidateDrawerAddress(draft)) return; // MainWindow.Locator.cs
        if (string.IsNullOrWhiteSpace(draft.Name)) draft.Name = draft.Host;

        // Editing keeps the same profile even when its address changes (e.g. switched to the computer name).
        var existing = _editingProfile is not null && _machines.Contains(_editingProfile)
            ? _editingProfile
            : _machines.FirstOrDefault(m => string.Equals(m.Host, draft.Host, StringComparison.OrdinalIgnoreCase) && m.Port == draft.Port);

        if (existing is not null)
        {
            if (!string.Equals(existing.Host, draft.Host, StringComparison.OrdinalIgnoreCase) || existing.Port != draft.Port)
            {
                _pool.Evict(existing.DialHost, existing.Port);
                _centralHub.EvictConnection(existing.DialHost, existing.Port);
                existing.Host = draft.Host;
                existing.Port = draft.Port;
            }
            existing.Name = draft.Name;
            existing.MacAddress = draft.MacAddress;
            existing.Kind = draft.Kind;
            existing.Username = draft.Username;
            if (!string.IsNullOrEmpty(draft.EncryptedPassword))
                existing.EncryptedPassword = draft.EncryptedPassword;
            existing.SshPort = draft.SshPort;
            existing.SshKeyPath = draft.SshKeyPath;
            existing.WebUrl = draft.WebUrl;
            existing.UseRdpMultimon = draft.UseRdpMultimon;
            MachinesList.SelectedItem = existing;
            UpdateDynamicTabVisibility(existing);
            AddActivity("FLEET", $"Updated endpoint '{existing.Name}' ({existing.ModeBadge}).");
        }
        else
        {
            draft.StatusLabel = L.T("Saved");
            _machines.Add(draft);
            MachinesList.SelectedItem = draft;
            UpdateDynamicTabVisibility(draft);
            AddActivity("FLEET", $"Added new endpoint '{draft.Name}' ({draft.ModeBadge}).");
        }

        MachineStore.Save(_machines);
        EndpointDrawerOverlay.Visibility = Visibility.Collapsed;
        UpdateOverviewMetrics();
        _ = ProbeAllMachinesAsync();
    }

    private void OnRemoveMachineClick(object sender, RoutedEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile selected) return;
        if (_connectedProfile == selected) Disconnect();
        var title = selected.DisplayTitle;
        _machines.Remove(selected);
        MachineStore.Save(_machines);
        if (_machines.Count > 0) MachinesList.SelectedIndex = 0;
        EndpointDrawerOverlay.Visibility = Visibility.Collapsed;
        AddActivity("FLEET", $"Removed endpoint '{title}'.");
        UpdateOverviewMetrics();
    }

    private async void OnProbeMachinesClick(object sender, RoutedEventArgs e) => await ProbeAllMachinesAsync();

    private async Task ProbeAllMachinesAsync()
    {
        if (_scanRunning) return;
        _scanRunning = true;
        if (ProbeBtn is not null) ProbeBtn.IsEnabled = false;
        try
        {
            // Find agents on the LAN first so endpoints whose IP changed are probed at the new address.
            await RunHealAsync(addNew: true);

            var tasks = _machines.ToList().Select(ProbeOneAsync);
            await Task.WhenAll(tasks);
            MachineStore.Save(_machines); // computer names, addresses and "last seen" learned by the probes

            var onlineCount = _machines.Count(x => x.IsOnline || x.IsConnected);
            AddActivity("LAN SCAN", $"Probed {_machines.Count} endpoint(s): {onlineCount} online, {_machines.Count - onlineCount} offline.");
            RecordTrendSample();
            UpdateOverviewMetrics();
        }
        finally
        {
            _scanRunning = false;
            if (ProbeBtn is not null) ProbeBtn.IsEnabled = true;
        }
    }

    /// <summary>Probes one endpoint and updates its card state (agents: a GetAgentInfo round trip).</summary>
    private async Task ProbeOneAsync(MachineProfile m)
    {
        if (m == _connectedProfile && _conn is not null)
        {
            m.IsOnline = true;
            m.IsConnected = true;
            m.StatusLabel = L.T("Connected");
            return;
        }

        // Agentless (WinRM) and SSH appliances have no telemetry stream: their probe is the only source of
        // CPU / RAM, so it evaluates the load alerts too.
        if (m.IsAgentless)
        {
            var res = await _agentless.ProbeAsync(m);
            m.IsOnline = res.Ok;
            m.IsConnected = false;
            m.StatusLabel = res.Ok ? L.T("WinRM Ready") : L.T("Offline");
            m.LatencyMs = res.LatencyMs;
            m.CpuPercent = res.Cpu;
            m.RamPercent = res.Ram;
            m.OsName = res.Os;
            m.UserAndOs = $"{res.User} • Agentless";
            _alerts.EvaluateSample(m.DisplayTitle, m.Host, res.Ok, res.Cpu, res.Ram);
            return;
        }

        if (m.IsAppliance)
        {
            var res = await _ssh.ProbeAsync(m);
            m.IsOnline = res.Online;
            m.IsConnected = false;
            m.StatusLabel = res.StatusText;
            m.LatencyMs = res.LatencyMs;
            m.CpuPercent = res.CpuPercent;
            m.RamPercent = res.RamPercent;
            m.UserAndOs = res.ServicesSummary;
            _alerts.EvaluateSample(m.DisplayTitle, m.Host, res.Online, res.CpuPercent, res.RamPercent);
            return;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            // The shared pool's channel (same one TelemetryHub / feature views use): no new TLS channel per probe.
            if (string.IsNullOrWhiteSpace(m.AgentCertThumbprint))
            {
                // Never paired: a GetAgentInfo probe would open (and, on older agents, immediately close as
                // "declined") the pairing prompt on that computer. A plain TCP check is enough here.
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(m.DialHost, m.Port).WaitAsync(TimeSpan.FromSeconds(2.5));
                sw.Stop();
                m.IsOnline = true;
                m.IsConnected = false;
                m.StatusLabel = L.T("Not paired — click Connect");
                m.LatencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
                ReportReachability(m, online: true);
                return;
            }
            var conn = _pool.Get(m);
            AgentInfo info;
            try
            {
                // Probe header: an unpaired agent answers NOT_PAIRED instead of opening a pairing prompt
                // that this 2.5 s call would close again as "declined".
                info = await conn.Client.GetAgentInfoAsync(new Empty(), PairingProtocol.ProbeHeaders(),
                    deadline: DateTime.UtcNow.AddSeconds(2.5));
            }
            catch (Exception ex) when (PairingProtocol.IsNotPaired(ex))
            {
                m.IsOnline = true;
                m.IsConnected = false;
                m.StatusLabel = L.T("Not paired — click Connect");
                m.LatencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
                ReportReachability(m, online: true);
                return;
            }
            sw.Stop();
            m.IsOnline = true;
            m.IsConnected = false;
            m.StatusLabel = L.T("Online");
            m.LatencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            m.OsName = info.OsVersion;
            m.UserAndOs = $"{info.LoggedInUser} • {info.PrimaryScreenWidth}×{info.PrimaryScreenHeight}";
            RecordAgentContact(m, conn, info); // computer name, IP reached, certificate, last seen (MainWindow.Locator.cs)
            ReportReachability(m, online: true);
        }
        catch (Exception ex)
        {
            // Offline is the expected outcome for a powered-off endpoint; the reason goes to the card tooltip only.
            Debug.WriteLine($"Probe of {m.DisplayTitle} ({m.DialHost}:{m.Port}) failed: {Short(ex)}");
            m.IsOnline = false;
            m.IsConnected = false;
            m.StatusLabel = L.T("Offline");
            m.LatencyMs = 0;
            ReportReachability(m, online: false);
        }
    }

    /// <summary>
    /// Agent probes only report reachability (the offline alert). CPU / RAM / disk alerts for agents come from
    /// the live telemetry stream (TelemetryHub); re-evaluating the card's last values here would raise
    /// duplicate alerts from stale numbers, so the load figures passed are 0 (below every threshold).
    /// </summary>
    private void ReportReachability(MachineProfile m, bool online) =>
        _alerts.EvaluateSample(m.DisplayTitle, m.Host, online, cpuPercent: 0, ramPercent: 0);

    // ---------------- Connection & Card Quick Actions ----------------
    private async void OnCardConnectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineProfile m }) return;
        await ConnectToProfileAsync(m);
    }

    private async void OnCardTerminalClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineProfile m }) return;
        if (_connectedProfile != m || _conn is null)
        {
            if (!await ConnectToProfileAsync(m)) return;
        }
        NavShell.IsChecked = true;
        ShellInputBox.Focus();
    }

    private async void OnCardWakeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineProfile m }) return;
        if (PowerActions.NormalizeMac(m.MacAddress) is null)
        {
            var mac = Views.InputDialog.Prompt(this, "Wake-on-LAN",
                $"No MAC address saved for '{m.DisplayTitle}'. Enter it (e.g. 00-11-22-33-44-55):", m.MacAddress,
                v => PowerActions.NormalizeMac(v) is null ? "Enter 12 hex digits (separators optional)." : null);
            if (mac is null) return;
            m.MacAddress = PowerActions.NormalizeMac(mac)!;
            MachineStore.Save(_machines);
        }
        try
        {
            await WakeOnLan.SendAsync(m.MacAddress);
            AddActivity("WAKE", $"Sent Wake-on-LAN magic packet to {m.DisplayTitle} ({m.MacAddress}).");
            StatusText.Text = L.T("Sent Wake-on-LAN packet to {0}.", m.DisplayTitle);
        }
        catch (Exception ex)
        {
            RtlMessageBox.Show(L.T("Wake-on-LAN failed:\n\n{0}", ex.Message), L.T("Home RMS — Wake-on-LAN"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnMassRunClick(object sender, RoutedEventArgs e)
    {
        var cmd = MassCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(cmd)) return;

        // Reuses the Script Library executor: pairs each agent via GetAgentInfo first and reports
        // PERMISSION_DENIED / 2FA_REQUIRED clearly instead of failing with a raw RPC error.
        await MassRunAsync(cmd);
    }

    private async void OnCardRestartClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineProfile m }) return;
        if (RtlMessageBox.Show(L.T("Restart remote endpoint '{0}' ({1})?", m.DisplayTitle, m.Address),
                L.T("Home RMS — Confirm Restart"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        if (_connectedProfile != m || _conn is null)
        {
            if (!await ConnectToProfileAsync(m)) return;
        }

        try
        {
            var res = await _conn!.Client.SystemOpAsync(
                new SystemOpRequest { Area = "power", Action = "restart", Target = "", Extra = "" },
                deadline: DateTime.UtcNow.AddSeconds(15));
            AddActivity("ALERT", $"Restart issued to {m.DisplayTitle}: {res.Message}");
        }
        catch (Exception ex)
        {
            AddActivity("ALERT", $"Restart failed for {m.DisplayTitle}: {Short(ex)}");
        }
    }

    private async Task<bool> ConnectToProfileAsync(MachineProfile m)
    {
        if (_connectedProfile == m && _conn is not null)
        {
            Disconnect();
            return false;
        }
        if (_conn is not null) Disconnect();
        MachinesList.SelectedItem = m;
        NameBox.Text = m.Name;
        HostBox.Text = m.Host;
        PortBox.Text = m.Port.ToString();
        MacBox.Text = m.MacAddress;
        return await ConnectToCurrentFieldsAsync(m);
    }

    private TaskCompletionSource<string?>? _agent2FaTcs;

    /// <summary>
    /// GetAgentInfo for an explicit connect. A quick probe-marked call first (fast failure for offline hosts);
    /// when the agent is online but not paired yet, it is called again with a deadline long enough for the
    /// person at that computer to answer the pairing prompt.
    /// </summary>
    private async Task<AgentInfo> GetAgentInfoPairingAwareAsync(RmsConnection conn, string host, MachineProfile? target)
    {
        if (target is not null && string.IsNullOrWhiteSpace(target.AgentCertThumbprint))
        {
            // First connection to this endpoint: expect the pairing prompt (older agents do not know the
            // probe header, so a short first call would close their prompt as "declined").
            StatusText.Text = L.T("Waiting for approval: click Allow in the pairing request on {0} (up to 60 s)…", host);
            return await conn.Client.GetAgentInfoAsync(new Empty(), deadline: DateTime.UtcNow + PairingProtocol.PromptWait);
        }
        try
        {
            return await conn.Client.GetAgentInfoAsync(new Empty(), PairingProtocol.ProbeHeaders(),
                deadline: DateTime.UtcNow.AddSeconds(8));
        }
        catch (Exception ex) when (PairingProtocol.IsNotPaired(ex))
        {
            StatusText.Text = L.T("Waiting for approval: click Allow in the pairing request on {0} (up to 60 s)…", host);
            SetBadge(L.T("Awaiting approval…"), Tone.Caution);
            AddActivity("PAIRING", $"Pairing request sent to {host}; waiting for the person at that computer to approve it.");
            return await conn.Client.GetAgentInfoAsync(new Empty(), deadline: DateTime.UtcNow + PairingProtocol.PromptWait);
        }
    }

    private void OnSubmitAgent2FaClick(object sender, RoutedEventArgs e)
    {
        var code = Agent2FaCodeBox.Text.Trim();
        AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
        _agent2FaTcs?.TrySetResult(code);
    }

    private void OnCancelAgent2FaClick(object sender, RoutedEventArgs e)
    {
        AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
        _agent2FaTcs?.TrySetResult(null);
    }

    /// <summary>
    /// Connects to <paramref name="target"/> (or, without a profile, to the Host / Port fields). When the
    /// endpoint does not answer (transport error), it is looked up again once — name resolution, its other
    /// known addresses, LAN discovery by computer name — and the connection is retried at the new address.
    /// </summary>
    private async Task<bool> ConnectToCurrentFieldsAsync(MachineProfile? target = null)
    {
        var host = target?.DialHost ?? HostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(host)) host = "localhost";
        var port = target?.Port ?? (int.TryParse(PortBox.Text, out var p) ? p : 7443);

        RmsConnection? conn = null;
        MachineProfile? markedProfile = null; // profile this attempt marked as connected (rolled back on failure)
        try
        {
            StatusText.Text = L.T("Establishing Mutual-TLS handshake with {0}:{1}…", host, port);
            SetBadge(L.T("Connecting…"), Tone.Caution);

            var sw = Stopwatch.StartNew();
            conn = new RmsConnection(host, port);
            try
            {
                try
                {
                    _agentInfo = await GetAgentInfoPairingAwareAsync(conn, host, target);
                }
                catch (Exception ex) when (target is not null && EndpointLocator.IsTransportError(ex))
                {
                    conn.Dispose();
                    StatusText.Text = L.T("{0} is not answering at {1}:{2} — looking for it on the network…", target.DisplayTitle, host, port);
                    if (!await RelocateProfileAsync(target, CancellationToken.None)) throw;

                    host = target.DialHost;
                    port = target.Port;
                    StatusText.Text = target.ConnectsByIp
                        ? $"{target.DisplayTitle} changed IP to {host} — reconnecting…"
                        : $"{target.DisplayTitle} found at {host} — reconnecting…";
                    sw.Restart();
                    conn = new RmsConnection(host, port);
                    _agentInfo = await GetAgentInfoPairingAwareAsync(conn, host, target);
                }
            }
            catch (RpcException rpcEx) when (rpcEx.StatusCode == StatusCode.Unauthenticated)
            {
                _agent2FaTcs?.TrySetResult(null); // a superseded prompt must not hang its caller
                _agent2FaTcs = new TaskCompletionSource<string?>();
                Agent2FaCodeBox.Text = "";
                AgentPairPromptText.Text = L.T("Enter the 6-digit 2FA code shown on {0}:{1} to pair and pin this Controller:", host, port);
                AgentPair2FaOverlay.Visibility = Visibility.Visible;
                Agent2FaCodeBox.Focus();

                var code = await _agent2FaTcs.Task;
                if (string.IsNullOrWhiteSpace(code))
                    throw new OperationCanceledException("2FA pairing cancelled.");

                var pairRes = await conn.Client.PairWith2FaAsync(
                    new PairRequest { TotpCode = code, ControllerName = Environment.MachineName },
                    deadline: DateTime.UtcNow.AddSeconds(8));
                if (!pairRes.Success)
                    throw new UnauthorizedAccessException(pairRes.Message);

                _agentInfo = await conn.Client.GetAgentInfoAsync(new Empty(),
                    deadline: DateTime.UtcNow.AddSeconds(8));
            }
            sw.Stop();
            _conn = conn;
            _selectedMonitorIndex = 0; // a new endpoint starts on its first display, not "All-in-One"
            // Headless agents may report 0x0: keep a usable size until the first frame arrives.
            if (_agentInfo.PrimaryScreenWidth > 0 && _agentInfo.PrimaryScreenHeight > 0)
            {
                _frameWidth = _agentInfo.PrimaryScreenWidth;
                _frameHeight = _agentInfo.PrimaryScreenHeight;
            }

            var rtt = (int)Math.Max(1, sw.ElapsedMilliseconds);

            var profile = target ?? _machines.FirstOrDefault(m =>
                string.Equals(m.DialHost, host, StringComparison.OrdinalIgnoreCase) && m.Port == port);
            if (profile is not null)
            {
                if (RecordAgentContact(profile, conn, _agentInfo)) MachineStore.Save(_machines);
                _connectedProfile = profile;
                markedProfile = profile;
                profile.IsOnline = true;
                profile.IsConnected = true;
                profile.StatusLabel = L.T("Connected");
                profile.LatencyMs = rtt;
                profile.OsName = _agentInfo.OsVersion;
                profile.UserAndOs = $"{_agentInfo.LoggedInUser} • {_agentInfo.PrimaryScreenWidth}×{_agentInfo.PrimaryScreenHeight}";
            }

            TargetTitleText.Text = _agentInfo.MachineName;
            StatusText.Text =
                $"{host}:{port}  ·  {_agentInfo.LoggedInUser}  ·  {_agentInfo.PrimaryScreenWidth}×{_agentInfo.PrimaryScreenHeight}  ·  {_agentInfo.OsVersion}";
            SetBadge(L.T("Connected · {0} ms", rtt), Tone.Success);
            AddActivity("CONNECT", $"mTLS session established with {_agentInfo.MachineName} ({host}:{port}) in {rtt} ms.");

            var monCount = Math.Max(1, _agentInfo.MonitorCount);
            MonitorCombo.Items.Clear();
            for (var i = 1; i <= monCount; i++)
                MonitorCombo.Items.Add(new ComboBoxItem { Content = L.T("Display {0}", i) });
            MonitorCombo.SelectedIndex = 0;
            ApplyStreamPresetForConnection();

            OnSessionOpened(profile); // MainWindow.Home.cs: recent sessions + session tab
            await RefreshInventoryCoreAsync();
            UpdateOverviewMetrics();
            return true;
        }
        catch (Exception ex)
        {
            // Roll back whatever this attempt set up: the channel (GrpcChannel) is disposed, and a profile it
            // already marked as connected goes back to a plain state, so the UI never shows "Connected"
            // without a connection. A connection that is not ours (_conn set elsewhere) is left alone.
            if (conn is not null && ReferenceEquals(_conn, conn)) _conn = null;
            if (_conn is null) _agentInfo = null; // may already hold this attempt's GetAgentInfo answer
            if (markedProfile is not null)
            {
                markedProfile.IsConnected = false;
                markedProfile.StatusLabel = markedProfile.IsOnline ? L.T("Online") : L.T("Offline");
                if (ReferenceEquals(_connectedProfile, markedProfile)) _connectedProfile = null;
            }
            try { conn?.Dispose(); } catch { /* already disposed (relocation path) */ }
            SetBadge(L.T("Connection failed"), Tone.Critical);
            StatusText.Text = L.T("Could not connect: {0}", Short(ex));
            AddActivity("ALERT", $"mTLS connection to {host}:{port} failed: {Short(ex)}");
            UpdateOverviewMetrics();
            if (!IsScreenshotRun) // a modal box would block the automated screenshot run
                RtlMessageBox.Show(L.T("Could not connect to {0}:{1}\n\n{2}", host, port, ex.Message),
                    L.T("Home RMS — Connection Failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void Disconnect()
    {
        var prevName = _agentInfo?.MachineName ?? _connectedProfile?.DisplayTitle ?? "endpoint";
        OnSessionClosing(); // MainWindow.Home.cs: keep the last frame as the tile thumbnail
        StopStream();
        CloseDetachedMonitor(); // its stream runs on the connection disposed below
        try { _shellCall?.Dispose(); } catch { }
        _shellCall = null;
        _conn?.Dispose();
        _conn = null;
        _agentInfo = null;
        _selectedMonitorIndex = 0; // "All-in-One" does not carry over to the next endpoint

        if (_connectedProfile is not null)
        {
            _connectedProfile.IsConnected = false;
            _connectedProfile.StatusLabel = _connectedProfile.IsOnline ? L.T("Online") : L.T("Ready");
            _connectedProfile = null;
        }

        TargetTitleText.Text = L.T("Fleet Operations Center");
        SetBadge(L.T("Disconnected"), Tone.Neutral);
        StatusText.Text = L.T("Session closed. Select an endpoint in Fleet to connect.");
        AddActivity("DISCONNECT", $"Closed mTLS session with {prevName}.");
        UpdateOverviewMetrics();
        OnSessionClosed(); // MainWindow.Home.cs
    }

    private void AddActivity(string category, string message)
    {
        // Badge tone comes from the semantic palette; every line is mirrored to the Live Console.
        var (source, tone) = LogBus.Classify(category);
        if (tone == PaletteTone.Neutral) tone = PaletteTone.Accent;
        var bg = Palette.Soft(tone);
        var fg = Palette.Fg(tone);
        LogBus.Publish(source, category, message, tone);

        void Append()
        {
            _activityEvents.Insert(0, new FleetActivityEvent
            {
                Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                Category = category,
                Message = message,
                BadgeBackground = bg,
                BadgeForeground = fg
            });
            while (_activityEvents.Count > 60)
                _activityEvents.RemoveAt(_activityEvents.Count - 1);
        }

        if (Dispatcher.CheckAccess()) Append();
        else Dispatcher.Invoke(Append);
    }

    private void UpdateOverviewMetrics()
    {
        var total = _machines.Count;
        var online = _machines.Count(m => m.IsOnline || m.IsConnected);
        var offline = Math.Max(0, total - online);

        if (KpiOnlineCount is not null) KpiOnlineCount.Text = $"{online} / {total}";
        if (KpiOfflineSub is not null) KpiOfflineSub.Text = L.T("{0} offline", offline);
        if (FleetSummaryText is not null) FleetSummaryText.Text = L.T("{0} endpoint(s) · {1} online · {2} offline · Hover any card for quick actions", total, online, offline);

        if (_conn is not null && _agentInfo is not null)
        {
            if (KpiActiveSession is not null) KpiActiveSession.Text = _agentInfo.MachineName;
            if (KpiActiveLatency is not null) KpiActiveLatency.Text = L.T("mTLS active · {0} ms RTT", _connectedProfile?.LatencyMs ?? 1);
        }
        else
        {
            if (KpiActiveSession is not null) KpiActiveSession.Text = L.T("Standby");
            if (KpiActiveLatency is not null) KpiActiveLatency.Text = L.T("{0} host(s) ready for mTLS", online);
        }

        var onlineHosts = _machines.Where(m => m.IsOnline || m.IsConnected).ToList();
        var avgCpu = onlineHosts.Count > 0 ? onlineHosts.Average(m => m.CpuPercent) : 0;
        var avgRam = onlineHosts.Count > 0 ? onlineHosts.Average(m => m.RamPercent) : 0;
        var avgRtt = onlineHosts.Count > 0 ? (int)onlineHosts.Average(m => m.LatencyMs) : 0;

        if (KpiFleetLoad is not null) KpiFleetLoad.Text = onlineHosts.Count > 0 ? $"{avgCpu:0}% CPU · {avgRam:0}% RAM" : "--% CPU · --% RAM";
        if (KpiLoadBar is not null) KpiLoadBar.Value = avgCpu;
        if (KpiAvgLatency is not null) KpiAvgLatency.Text = onlineHosts.Count > 0 ? $"{avgRtt} ms" : "-- ms";
        if (TrafficPeakText is not null) TrafficPeakText.Text = _latencyHistory.Count > 0 ? $"Peak: {_latencyHistory.Max()} ms" : "Peak: -- ms";

        var hasTrend = _latencyHistory.Count > 1;
        if (TrafficEmptyText is not null) TrafficEmptyText.Visibility = hasTrend ? Visibility.Collapsed : Visibility.Visible;
        if (!hasTrend)
        {
            if (OverviewSparkline is not null) OverviewSparkline.Points = new PointCollection();
            if (TrafficSparkline is not null) TrafficSparkline.Points = new PointCollection();
            if (CpuSparkline is not null) CpuSparkline.Points = new PointCollection();
        }

        // Update mini & large sparkline polylines from latency history
        if (OverviewSparkline is not null && _latencyHistory.Count > 1)
        {
            var max = Math.Max(20, _latencyHistory.Max());
            var pts = new PointCollection();
            for (var i = 0; i < _latencyHistory.Count; i++)
            {
                var x = i * (100.0 / (_latencyHistory.Count - 1));
                var y = 24 - (_latencyHistory[i] / (double)max * 20);
                pts.Add(new Point(x, y));
            }
            OverviewSparkline.Points = pts;
        }
        if (TrafficSparkline is not null && _latencyHistory.Count > 1)
        {
            var max = Math.Max(20, _latencyHistory.Max());
            var pts = new PointCollection();
            for (var i = 0; i < _latencyHistory.Count; i++)
            {
                var x = i * (400.0 / (_latencyHistory.Count - 1));
                var y = 100 - (_latencyHistory[i] / (double)max * 80);
                pts.Add(new Point(x, y));
            }
            TrafficSparkline.Points = pts;
        }
        if (CpuSparkline is not null && _cpuHistory.Count > 1)
        {
            var pts = new PointCollection();
            for (var i = 0; i < _cpuHistory.Count; i++)
                pts.Add(new Point(i * (400.0 / (_cpuHistory.Count - 1)), 100 - Math.Clamp(_cpuHistory[i], 0, 100) * 0.8));
            CpuSparkline.Points = pts;
        }

        UpdateNavBadges(); // MainWindow.Shell.cs
    }

    private DateTime _lastTrendSampleUtc;

    /// <summary>
    /// Adds one trend sample (average last-measured RTT / live CPU of the online endpoints); nothing when
    /// all are offline. Called after every probe and, at most every 10 s, from live telemetry.
    /// </summary>
    private void RecordTrendSample(bool throttled = false)
    {
        if (throttled && DateTime.UtcNow - _lastTrendSampleUtc < TimeSpan.FromSeconds(10)) return;
        _lastTrendSampleUtc = DateTime.UtcNow;
        var online = _machines.Where(m => (m.IsOnline || m.IsConnected) && m.LatencyMs > 0).ToList();
        if (online.Count == 0) return;
        _latencyHistory.Add((int)Math.Round(online.Average(m => m.LatencyMs)));
        _cpuHistory.Add(online.Average(m => m.CpuPercent));
        if (_latencyHistory.Count > TrendSamples) _latencyHistory.RemoveAt(0);
        if (_cpuHistory.Count > TrendSamples) _cpuHistory.RemoveAt(0);
    }

    private enum Tone { Neutral, Success, Caution, Critical }

    // Status text colours on the sunken console surfaces (semantic tokens, see Themes\Palette.cs)
    private static Brush ConsoleMutedBrush => Palette.TextSecondary;
    private static Brush ConsoleOkBrush => Palette.Success;
    private static Brush ConsoleWarnBrush => Palette.Warning;
    private static Brush ConsoleErrorBrush => Palette.Danger;

    private static void SetPill(Border pill, TextBlock text, Tone tone)
    {
        var t = tone switch
        {
            Tone.Success => PaletteTone.Success,
            Tone.Caution => PaletteTone.Warning,
            Tone.Critical => PaletteTone.Danger,
            _ => PaletteTone.Neutral
        };
        pill.Background = Palette.Soft(t);
        pill.BorderBrush = Palette.Line(t);
        text.Foreground = Palette.Fg(t);
    }

    private void SetBadge(string text, Tone tone)
    {
        ConnBadgeText.Text = text;
        SetPill(ConnBadgeBorder, ConnBadgeText, tone);
    }

    // ---------------- Inventory ----------------
    private async void OnRefreshInventory(object sender, RoutedEventArgs e)
    {
        if (_conn is null)
        {
            await ConnectToCurrentFieldsAsync();
            return;
        }
        await RefreshInventoryCoreAsync();
    }

    private async Task RefreshInventoryCoreAsync()
    {
        if (_conn is null) return;
        try
        {
            RefreshInvBtn.IsEnabled = false;
            var inv = await _conn.Client.GetInventoryAsync(new Empty(), deadline: DateTime.UtcNow.AddSeconds(30));
            var hw = inv.Hardware;

            CpuValueText.Text = string.IsNullOrWhiteSpace(hw.Cpu) ? "Unknown Processor" : hw.Cpu;
            CpuSubText.Text = L.T("{0} logical cores active", hw.LogicalCores);

            RamValueText.Text = L.T("{0} GB RAM", Gb(hw.TotalRamBytes));
            RamSubText.Text = L.T("{0} running processes", inv.Processes.Count);

            GpuValueText.Text = string.IsNullOrWhiteSpace(hw.Gpu) ? "Standard Display Adapter" : hw.Gpu;
            GpuSubText.Text = _agentInfo is not null
                ? L.T("Primary display: {0}×{1}", _agentInfo.PrimaryScreenWidth, _agentInfo.PrimaryScreenHeight)
                : L.T("Primary display ready");

            if (hw.Disks.Count > 0)
            {
                var first = hw.Disks[0];
                DiskValueText.Text = L.T("{0}  {1} GB free / {2} GB", first.Name, Gb(first.FreeBytes), Gb(first.TotalBytes));
                DiskSubText.Text = hw.Disks.Count > 1
                    ? string.Join("  •  ", hw.Disks.Skip(1).Select(d => $"{d.Name} {Gb(d.FreeBytes)}/{Gb(d.TotalBytes)} GB"))
                    : "1 local storage volume";
            }
            else
            {
                DiskValueText.Text = L.T("No fixed disks");
                DiskSubText.Text = "";
            }

            InventoryTimestampText.Text = L.T("Updated {0:HH:mm:ss}", DateTime.Now);

            _allApps = inv.Apps
                .OrderBy(a => a.Name)
                .Select(a => new AppRow(a.Name, a.Version, a.Publisher))
                .ToList();

            _allProcs = inv.Processes
                .OrderByDescending(p => p.WorkingSetBytes)
                .Select(p => new ProcRow(p.Pid, p.Name, p.WorkingSetBytes / (1024 * 1024)))
                .ToList();

            ApplyInventoryFilter();
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Inventory refresh failed: {0}", Short(ex));
        }
        finally
        {
            RefreshInvBtn.IsEnabled = true;
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyInventoryFilter();

    private void ApplyInventoryFilter()
    {
        // ICollectionView filtering: the user's column sort survives both filtering and refreshes.
        var q = SearchBox?.Text?.Trim() ?? "";
        var apps = BindPreservingSort(AppsGrid, _allApps, q.Length == 0 ? null : o => o is AppRow a &&
            (a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             a.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase)));
        var procs = BindPreservingSort(ProcGrid, _allProcs, q.Length == 0 ? null : o => o is ProcRow p &&
            (p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             p.Pid.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)));

        AppsCountText.Text = q.Length == 0 ? $"{_allApps.Count} apps" : $"{apps} / {_allApps.Count} apps";
        ProcsCountText.Text = q.Length == 0 ? $"{_allProcs.Count} processes" : $"{procs} / {_allProcs.Count} procs";
    }

    private async void OnKillSelectedProcessClick(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not ProcRow selected)
        {
            RtlMessageBox.Show(L.T("Select a process in the Running Processes table first."),
                L.T("Home RMS"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_conn is null && !await ConnectToCurrentFieldsAsync())
            return;

        if (RtlMessageBox.Show(L.T("Terminate process '{0}' (PID {1}) on {2}?", selected.Name, selected.Pid, _agentInfo?.MachineName ?? L.T("remote PC")),
                L.T("Home RMS — Confirm Process Termination"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            var res = await _conn!.Client.KillProcessAsync(new KillProcessRequest { Pid = selected.Pid },
                deadline: DateTime.UtcNow.AddSeconds(10));
            StatusText.Text = res.Message;
            if (res.Success)
                await RefreshInventoryCoreAsync();
            else
                RtlMessageBox.Show(res.Message, L.T("Home RMS — Could Not Terminate Process"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Process termination failed: {0}", Short(ex));
        }
    }

    // ---------------- Shell ----------------
    private async Task EnsureShellAsync()
    {
        if (_shellCall is not null || _conn is null) return;
        _shellCall = _conn.Client.Shell();
        _ = PumpShellOutputAsync(_shellCall);
        await Task.CompletedTask;
    }

    private async Task PumpShellOutputAsync(AsyncDuplexStreamingCall<ShellInput, ShellOutput> call)
    {
        string? reason = null;
        try
        {
            await foreach (var msg in call.ResponseStream.ReadAllAsync())
            {
                var text = msg.Data;
                Dispatcher.Invoke(() =>
                {
                    ShellOutput.AppendText(text);
                    ShellOutput.ScrollToEnd();
                });
            }
        }
        catch (Exception ex)
        {
            // Every failure is observed here (this task is never awaited).
            reason = Short(ex);
        }
        finally
        {
            try
            {
                // When the stream ends (remote shell exited, agent restarted, network drop) forget the call so the
                // next command opens a new shell instead of writing into a dead stream. Disconnect() may already
                // have replaced / disposed it: then there is nothing to do or report.
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_shellCall, call)) return;
                    _shellCall = null;
                    try { call.Dispose(); } catch { /* already torn down */ }
                    ShellOutput.AppendText(reason is null
                        ? "\r\n[session ended]\r\n"
                        : $"\r\n[shell stream closed: {reason}]\r\n[session ended]\r\n");
                    ShellOutput.ScrollToEnd();
                });
            }
            catch { /* window closing: the dispatcher is gone */ }
        }
    }

    private async void OnShellSend(object sender, RoutedEventArgs e) => await SendShellLineAsync();

    private async void OnQuickCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd })
        {
            ShellInputBox.Text = cmd;
            await SendShellLineAsync();
        }
    }

    private void OnClearShellClick(object sender, RoutedEventArgs e) => ShellOutput.Clear();

    private async void OnShellInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendShellLineAsync();
        }
        else if (e.Key == Key.Up && _shellHistory.Count > 0)
        {
            e.Handled = true;
            _historyIndex = Math.Max(0, _historyIndex <= 0 ? _shellHistory.Count - 1 : _historyIndex - 1);
            ShellInputBox.Text = _shellHistory[_historyIndex];
            ShellInputBox.CaretIndex = ShellInputBox.Text.Length;
        }
        else if (e.Key == Key.Down && _shellHistory.Count > 0)
        {
            e.Handled = true;
            _historyIndex = Math.Min(_shellHistory.Count - 1, _historyIndex + 1);
            ShellInputBox.Text = _shellHistory[_historyIndex];
            ShellInputBox.CaretIndex = ShellInputBox.Text.Length;
        }
    }

    private async Task SendShellLineAsync()
    {
        var line = ShellInputBox.Text.Trim();
        if (string.IsNullOrEmpty(line)) return;

        if (SelectedMachine is { IsAgentless: true } agentlessHost)
        {
            _shellHistory.Add(line);
            _historyIndex = _shellHistory.Count;
            ShellInputBox.Clear();
            ShellOutput.AppendText($"\r\n[WinRM] {agentlessHost.Host}> {line}\r\n");
            var (_, outText) = await _agentless.RunShellAsync(agentlessHost, line);
            ShellOutput.AppendText(outText + "\r\n");
            ShellOutput.ScrollToEnd();
            return;
        }

        if (SelectedMachine is { IsAppliance: true } sshHost)
        {
            _shellHistory.Add(line);
            _historyIndex = _shellHistory.Count;
            ShellInputBox.Clear();
            ShellOutput.AppendText($"\r\n[SSH] {sshHost.Username}@{sshHost.Host}> {line}\r\n");
            var (_, outText) = await _ssh.ExecuteSshAsync(sshHost, line);
            ShellOutput.AppendText(outText + "\r\n");
            ShellOutput.ScrollToEnd();
            return;
        }

        if (_conn is null)
        {
            if (!await ConnectToCurrentFieldsAsync()) return;
        }

        _shellHistory.Add(line);
        _historyIndex = _shellHistory.Count;
        ShellInputBox.Clear();

        await EnsureShellAsync();
        if (_shellCall is null) return;

        ShellOutput.AppendText($"\r\nPS {_agentInfo?.MachineName}> {line}\r\n");
        ShellOutput.ScrollToEnd();

        var shellCall = _shellCall;
        await _shellWriteLock.WaitAsync();
        try { await shellCall.RequestStream.WriteAsync(new ShellInput { Data = line }); }
        catch (Exception ex) { ShellOutput.AppendText($"[send failed: {Short(ex)}]\r\n"); }
        finally { _shellWriteLock.Release(); }
    }

    // ---------------- Remote Desktop ----------------
    private async void OnToggleStream(object sender, RoutedEventArgs e)
    {
        if (_streamCts is not null) { StopStream(); return; }
        if (_conn is null)
        {
            if (!await ConnectToCurrentFieldsAsync()) return;
        }
        await StartStreamCoreAsync();
    }

    private async Task StartStreamCoreAsync()
    {
        if (_conn is null || _streamCts is not null) return;

        var cts = new CancellationTokenSource();
        _streamCts = cts;
        var token = cts.Token;
        var generation = ++_streamGeneration; // updates of earlier streams are dropped unpainted
        StreamBtn.Content = L.T("Stop viewing");
        StreamBtn.Style = (Style)FindResource("DangerButton");
        StreamStatus.Text = L.T("Awaiting on-machine consent…");

        var preset = _streamPreset;
        var monitorIndex = _selectedMonitorIndex == -1 ? -1 : Math.Max(0, MonitorCombo?.SelectedIndex ?? 0);
        var request = StreamPresets.ToRequest(CurrentStreamSettings(), Environment.UserName, monitorIndex);

        var stats = new StreamStats { PresetLabel = StreamPresets.ShortLabel(preset) };
        var statsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        statsTimer.Tick += (_, _) => UpdateStreamStatus(stats);
        statsTimer.Start();

        _controlWanted = ControlCheck.IsChecked == true;
        var client = _conn.Client;
        AddActivity("SCREEN", $"Streaming {_agentInfo?.MachineName} with {StreamPresets.Label(preset)} " +
                              $"({request.Fps} fps, JPEG {request.Quality}{(request.LosslessRefine ? ", lossless refine" : "")}).");

        try
        {
            // Read + decode on a worker thread; only painting happens on the UI thread
            await Task.Run(async () =>
            {
            using var call = client.StreamScreen(request, cancellationToken: token);

            await foreach (var frame in call.ResponseStream.ReadAllAsync(token))
            {
                if (_inputCall is null && Volatile.Read(ref _controlWanted))
                    Dispatcher.Invoke(StartInputStream);

                // Decode off the UI thread (tiles in parallel), then hand over to the painter
                var update = ScreenUpdate.Decode(frame, generation);
                stats.Add(frame.CalculateSize(), update.Regions.Count > 0, frame.Width, frame.Height);
                QueuePaint(update);

                // The painter coalesces whatever piled up (latest frame wins). If it is still far behind,
                // slow the network read down: HTTP/2 back-pressure then reaches the agent.
                while (PendingPaintCount > 6 && !token.IsCancellationRequested)
                    await Task.Delay(1, token);
            }
            }, token);
        }
        catch (OperationCanceledException) { }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled) { }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied)
        {
            Dispatcher.Invoke(() => { StreamStatus.Text = L.T("Access declined on the remote computer."); });
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Dispatcher.Invoke(() => { StreamStatus.Text = L.T("Stream ended: {0}", Short(ex)); });
        }
        finally
        {
            Dispatcher.Invoke(() =>
            {
                statsTimer.Stop();
                // A preset / monitor switch may already have started the next stream: leave that one alone
                if (ReferenceEquals(_streamCts, cts)) StopStream();
            });
            cts.Dispose();
        }
    }

    private async void OnMonitorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Picking a display in the combo leaves "All-in-One" (-1); the quick buttons set the index themselves.
        if (MonitorCombo is null || MonitorCombo.SelectedIndex < 0) return; // list being refilled
        _selectedMonitorIndex = MonitorCombo.SelectedIndex;
        if (_suppressMonitorRestart) return;
        if (_streamCts is not null && _conn is not null)
            await RestartStreamAsync(L.T("Switching display…"));
    }

    private async void OnPrivacyModeChanged(object sender, RoutedEventArgs e)
    {
        if (_conn is null) return;
        try
        {
            var enabled = PrivacyCheck.IsChecked == true;
            await _conn.Client.SetPrivacyModeAsync(
                new PrivacyModeRequest { Enabled = enabled, BannerText = "System under maintenance — Home RMS" },
                deadline: DateTime.UtcNow.AddSeconds(5));
            AddActivity("PRIVACY", $"Privacy Mode {(enabled ? "ENABLED" : "DISABLED")} on {_agentInfo?.MachineName}.");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Privacy mode failed: {0}", Short(ex));
        }
    }

    private void OnControlCheckChanged(object sender, RoutedEventArgs e)
    {
        _controlWanted = ControlCheck.IsChecked == true;
        if (_streamCts is null) return;
        if (ControlCheck.IsChecked == true) StartInputStream();
        else StopInputStream();
    }

    private void StopStream()
    {
        _streamCts?.Cancel();
        _streamCts = null;
        StopInputStream();
        ResetRemoteCursor();
        if (StreamBtn is not null)
        {
            StreamBtn.Content = L.T("Start viewing");
            StreamBtn.Style = (Style)FindResource("PrimaryButton");
        }
        if (StreamStatus is not null && StreamStatus.Text != L.T("Access declined on the remote computer.") &&
            !StreamStatus.Text.StartsWith(L.T("Stream ended: {0}", "").TrimEnd()))
            StreamStatus.Text = L.T("Idle — not streaming");
    }


    // ---------------- Input Injection ----------------
    private void StartInputStream()
    {
        if (_conn is null || _inputCall is not null) return;
        _inputCall = _conn.Client.SendInput();
        _inputChannel = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions { SingleReader = true });
        _ = PumpInputAsync(_inputCall, _inputChannel);
        ScreenImage.Focus();
        UpdateRemoteCursor();
        StartClipboardSync();
    }

    private static async Task PumpInputAsync(
        AsyncClientStreamingCall<InputEvent, InputAck> call, Channel<InputEvent> channel)
    {
        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync())
                await call.RequestStream.WriteAsync(ev);
        }
        catch { /* stream ended */ }
    }

    private void StopInputStream()
    {
        ReleaseHeldRemoteInput(immediate: true); // no key / button may stay pressed on the remote PC
        _inputGate = Task.CompletedTask;          // steps still queued for this stream are dropped
        _inputChannel?.Writer.TryComplete();
        _inputChannel = null;
        var call = _inputCall;
        _inputCall = null;
        if (call is not null)
            _ = Task.Run(async () => { try { await call.RequestStream.CompleteAsync(); await call; } catch { } });
        StopClipboardSync();
        UpdateRemoteCursor();
    }

    // QueueInput (ordered behind a pending clipboard sync) lives in MainWindow.RemoteInput.cs.

    private bool TryMapToScreen(Point p, out int nx, out int ny) =>
        Util.RemoteScreenMath.TryMap(p.X, p.Y, ScreenImage.ActualWidth, ScreenImage.ActualHeight, _frameWidth, _frameHeight, out nx, out ny,
            stretch: ScreenImage.Stretch == Stretch.Fill);

    private long _lastMoveTicks;

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        if (_inputCall is null) return;
        var now = Environment.TickCount64;
        if (now - _lastMoveTicks < 16) return; // Cap mouse-move rate to ~60Hz for low latency
        _lastMoveTicks = now;
        if (TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y))
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseMove, X = x, Y = y });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private uint _lastSyncedClipSeq;

    private static ClipboardData BuildLocalClipboardData()
    {
        var data = new ClipboardData();
        if (Clipboard.ContainsFileDropList())
        {
            long total = 0;
            foreach (string? path in Clipboard.GetFileDropList())
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                var fi = new FileInfo(path);
                if (total + fi.Length > 25 * 1024 * 1024) break;
                total += fi.Length;
                data.Files.Add(new ClipboardFile
                {
                    FileName = fi.Name,
                    Data = Google.Protobuf.ByteString.CopyFrom(File.ReadAllBytes(path))
                });
            }
        }
        if (data.Files.Count == 0 && Clipboard.ContainsText())
            data.Text = Clipboard.GetText();
        return data;
    }

    private async Task SyncLocalClipboardIfChangedAsync()
    {
        if (_conn is null) return;
        var seq = GetClipboardSequenceNumber();
        if (seq == _lastSyncedClipSeq) return;
        _lastSyncedClipSeq = seq;

        var data = BuildLocalClipboardData();
        if (data.Files.Count == 0 && string.IsNullOrEmpty(data.Text)) return;

        await _conn.Client.SetClipboardAsync(data, deadline: DateTime.UtcNow.AddSeconds(15));
    }

    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_inputCall is null) return;
        Keyboard.Focus(ScreenImage);
        ScreenImage.Focus();

        if (!TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y)) return;
        ScreenImage.CaptureMouse(); // the matching MouseUp arrives even when released outside the view
        var down = new InputEvent { Kind = InputEvent.Types.Kind.MouseDown, X = x, Y = y, Button = ButtonCode(e.ChangedButton) };

        // Sync local files/text to the remote clipboard BEFORE the right-click lands so Windows "Paste / הדבק"
        // appears immediately. The Down waits for the sync; every later event (the Up) queues behind it.
        if (e.ChangedButton == MouseButton.Right) QueueInputAfterClipboardSync(down);
        else QueueInput(down);
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_inputCall is null) return;
        var button = ButtonCode(e.ChangedButton);
        if (!TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y))
            (x, y) = _heldInput.LastPosition; // released outside the picture: still release the remote button
        QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseUp, X = x, Y = y, Button = button });
        if (Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released &&
            Mouse.MiddleButton == MouseButtonState.Released)
            ScreenImage.ReleaseMouseCapture();
    }

    private void OnScreenTouchDown(object sender, TouchEventArgs e)
    {
        if (_inputCall is null) return;
        e.Handled = true;
        ScreenImage.CaptureTouch(e.TouchDevice);
        Keyboard.Focus(ScreenImage);
        ScreenImage.Focus();
        var pos = e.GetTouchPoint(ScreenImage).Position;
        if (TryMapToScreen(pos, out var x, out var y))
        {
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseMove, X = x, Y = y });
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseDown, X = x, Y = y, Button = 0 });
        }
    }

    private void OnScreenTouchMove(object sender, TouchEventArgs e)
    {
        if (_inputCall is null) return;
        e.Handled = true;
        var pos = e.GetTouchPoint(ScreenImage).Position;
        if (TryMapToScreen(pos, out var x, out var y))
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseMove, X = x, Y = y });
    }

    private void OnScreenTouchUp(object sender, TouchEventArgs e)
    {
        if (_inputCall is null) return;
        e.Handled = true;
        ScreenImage.ReleaseTouchCapture(e.TouchDevice);
        var pos = e.GetTouchPoint(ScreenImage).Position;
        if (!TryMapToScreen(pos, out var x, out var y))
            (x, y) = _heldInput.LastPosition; // lifted outside the picture: still release the remote button
        QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseUp, X = x, Y = y, Button = 0 });
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_inputCall is null) return;
        QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseWheel, Wheel = e.Delta });
    }

    private static int ResolveVirtualKey(KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };
        return KeyInterop.VirtualKeyFromKey(key);
    }

    private void OnScreenKeyDown(object sender, KeyEventArgs e)
    {
        if (_inputCall is null) return;
        e.Handled = true;
        var vk = ResolveVirtualKey(e);
        if (vk == 0) return;
        ForwardKeyDown(vk, (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control);
    }

    /// <summary>Sends a key down (from WPF, or from the full-screen keyboard hook with its own Ctrl state).</summary>
    private void ForwardKeyDown(int vk, bool ctrlDown)
    {
        if (_inputCall is null || vk == 0) return;

        // Auto-sync clipboard (files or text) on Ctrl+V before injecting V into the remote desktop. The V down
        // waits for the sync; the V / Ctrl ups that follow are queued behind it, so they can never overtake it.
        var down = new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = vk };
        if (ctrlDown && vk == 0x56 && _conn is not null)
            QueueInputAfterClipboardSync(down);
        else
            QueueInput(down);

        // Auto-sync clipboard on Ctrl+C after remote app copies selection
        if (ctrlDown && vk == 0x43 && _conn is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(200);
                    if (_conn is null) return;
                    var remoteClip = await _conn.Client.GetClipboardAsync(new Empty(),
                        deadline: DateTime.UtcNow.AddSeconds(3));
                    if (!string.IsNullOrEmpty(remoteClip.Text))
                        Dispatcher.Invoke(() => SetLocalClipboardFromRemote(remoteClip.Text));
                }
                catch { }
            });
        }
    }

    private async void OnSendClipboardClick(object sender, RoutedEventArgs e)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;
        try
        {
            var data = BuildLocalClipboardData();
            await _conn!.Client.SetClipboardAsync(data, deadline: DateTime.UtcNow.AddSeconds(15));
            _lastSyncedClipSeq = GetClipboardSequenceNumber();

            // If live input control is active, also synthesize Ctrl+V so it pastes immediately
            if (_inputCall is not null)
            {
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x11 }); // VK_CONTROL
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x56 }); // VK_V
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x56 });
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x11 });
            }

            StatusText.Text = data.Files.Count > 0
                ? $"Sent {data.Files.Count} file(s) to {_agentInfo?.MachineName} clipboard."
                : L.T("Sent clipboard to {0} ({1} chars).", _agentInfo?.MachineName, data.Text.Length);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Clipboard send failed: {0}", Short(ex));
        }
    }

    private async void OnGetClipboardClick(object sender, RoutedEventArgs e)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;
        try
        {
            var res = await _conn!.Client.GetClipboardAsync(new Empty(),
                deadline: DateTime.UtcNow.AddSeconds(15));
            if (res.Files.Count > 0)
            {
                var stageDir = Path.Combine(Path.GetTempPath(), "HomeRmsClipboard", Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(stageDir);
                var paths = new System.Collections.Specialized.StringCollection();
                foreach (var f in res.Files)
                {
                    var safeName = Path.GetFileName(f.FileName);
                    if (string.IsNullOrWhiteSpace(safeName)) continue;
                    var dest = Path.Combine(stageDir, safeName);
                    await File.WriteAllBytesAsync(dest, f.Data.ToByteArray());
                    paths.Add(dest);
                }
                if (paths.Count > 0) Clipboard.SetFileDropList(paths);
                _lastSyncedClipSeq = GetClipboardSequenceNumber();
                StatusText.Text = L.T("Copied {0} file(s) from {1} clipboard.", paths.Count, _agentInfo?.MachineName);
                return;
            }
            if (!string.IsNullOrEmpty(res.Text))
                SetLocalClipboardFromRemote(res.Text);
            StatusText.Text = L.T("Copied clipboard from {0} ({1} chars).", _agentInfo?.MachineName, res.Text.Length);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Clipboard fetch failed: {0}", Short(ex));
        }
    }

    private void OnScreenKeyUp(object sender, KeyEventArgs e)
    {
        if (_inputCall is null) return;
        e.Handled = true;
        ForwardKeyUp(ResolveVirtualKey(e));
    }

    private void ForwardKeyUp(int vk)
    {
        if (_inputCall is not null && vk != 0)
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = vk });
    }

    private static int ButtonCode(MouseButton b) => b switch
    {
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        _ => 0
    };

    // ---------------- Silent Software Deployment ----------------
    private void OnBrowseDeployFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Select Installers or Scripts (.exe, .msi, .msp, .ps1, .cmd, .bat)"),
            Filter = "Packages & Scripts (*.exe;*.msi;*.msp;*.ps1;*.cmd;*.bat)|*.exe;*.msi;*.msp;*.ps1;*.cmd;*.bat|Scripts (*.ps1;*.cmd;*.bat)|*.ps1;*.cmd;*.bat|Installers (*.exe;*.msi;*.msp)|*.exe;*.msi;*.msp|All Files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) == true)
        {
            foreach (var file in dlg.FileNames)
                AddDeployFile(file);
            DeployFilePathBox.Text = dlg.FileNames.LastOrDefault() ?? "";
        }
    }

    private async void OnUploadAndRunScriptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L.T("Upload & Run Silent Script (.cmd, .bat, .ps1)"),
                Filter = "Scripts (*.ps1;*.cmd;*.bat)|*.ps1;*.cmd;*.bat|CMD / Batch (*.cmd;*.bat)|*.cmd;*.bat|PowerShell (*.ps1)|*.ps1|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;

            DeployFilePathBox.Text = dlg.FileName;
            if (AddDeployFile(dlg.FileName) is { IsBusy: false } item)
                await DeployLocalFileCoreAsync(item, DeployArgsBox.Text.Trim());
        }
        catch (Exception ex)
        {
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
        }
    }

    private void OnDeployDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDeployFileDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        e.Handled = true;
        var added = 0;
        foreach (var file in files)
        {
            if (System.IO.Directory.Exists(file))
            {
                AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] [file] Skipped folder '{file}': drop the installer files themselves.");
                continue;
            }
            if (AddDeployFile(file) is not null) added++;
        }
        if (added > 0)
        {
            DeployShell.Show(Views.Deploy.DeployView.Files);
            DeployFilePathBox.Text = files[^1];
            StatusText.Text = L.T("Added {0} file(s) to the deploy list. Click Run Files to upload and run them on the connected agent.", added);
        }
    }

    private void OnDeployPresetFlagClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string flags })
            DeployArgsBox.Text = flags;
    }

    private void OnClearDeployLogClick(object sender, RoutedEventArgs e)
    {
        DeployOutputBox.Clear();
        FilesV.LogBox.Clear();
    }

    private async void OnStartDeployClick(object sender, RoutedEventArgs e)
    {
        var path = DeployFilePathBox.Text.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            AddDeployFile(path);

        if (!_deployFiles.Any(f => f.DeployStatus == DeployItemStatus.Pending))
        {
            RtlMessageBox.Show(L.T("Drop or browse to one or more local installers or scripts (.exe, .msi, .msp, .ps1, .cmd, or .bat) to upload."),
                L.T("Home RMS — Software Deploy"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunPendingDeployFilesAsync();
    }

    /// <summary>Streams one file to the connected agent via DeployPackage and reports upload %, exit code and output.</summary>
    private async Task<bool> DeployLocalFileCoreAsync(DeployFileItem item, string args)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync())
        {
            item.Detail = L.T("Not connected to an agent.");
            return false;
        }

        var filePath = item.FullPath;
        var fileName = item.FileName;
        var target = _agentInfo?.MachineName ?? _conn!.Host;
        var prefix = $"[{target}] [{fileName}]";

        try
        {
            var fileInfo = new FileInfo(filePath);
            var totalBytes = fileInfo.Length;

            DeployRunBtn.IsEnabled = false;
            item.Percent = 0;
            item.DeployStatus = DeployItemStatus.Downloading;
            item.Detail = "Uploading...";
            DeployStatusBadge.Text = L.T("Uploading…");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} Uploading {totalBytes / 1024.0 / 1024.0:F2} MB…");

            using var call = _conn!.Client.DeployPackage(deadline: DateTime.UtcNow.AddMinutes(10));
            var buffer = new byte[256 * 1024]; // 256 KB chunks
            long sent = 0;
            var first = true;
            var lastLoggedPct = -1;

            await using (var fs = File.OpenRead(filePath))
            {
                int read;
                while ((read = await fs.ReadAsync(buffer)) > 0)
                {
                    var chunk = new PackageChunk
                    {
                        Data = Google.Protobuf.ByteString.CopyFrom(buffer, 0, read)
                    };
                    if (first)
                    {
                        chunk.FileName = fileName;
                        chunk.Arguments = string.IsNullOrWhiteSpace(args) ? "AUTO" : args;
                        chunk.TimeoutSeconds = 300;
                        first = false;
                    }

                    await call.RequestStream.WriteAsync(chunk);
                    sent += read;
                    var pct = totalBytes > 0 ? (int)(sent * 100 / totalBytes) : 100;
                    item.Percent = pct;
                    DeployStatusBadge.Text = L.T("Uploading {0}%", pct);
                    if (pct / 25 != lastLoggedPct / 25 && pct < 100)
                    {
                        lastLoggedPct = pct;
                        AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} Upload {pct}%");
                    }
                }
            }

            var ext = fileInfo.Extension;
            var isScript = ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);

            await call.RequestStream.CompleteAsync();
            item.Percent = -1;
            item.DeployStatus = DeployItemStatus.Installing;
            item.Detail = isScript ? L.T("Running script...") : L.T("Running installer...");
            DeployStatusBadge.Text = isScript ? "Running Script Silently…" : "Installing Silently…";
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} Upload complete (100%). {(isScript ? "Running silent script" : "Running silent installer")}…");

            var result = await call.ResponseAsync;
            DeployStatusBadge.Text = result.Success
                ? (isScript ? $"Script Done (Exit {result.ExitCode})" : $"Installed (Exit {result.ExitCode})")
                : $"Failed (Exit {result.ExitCode})";
            item.DeployStatus = result.Success ? DeployItemStatus.Success : DeployItemStatus.Failed;
            item.Detail = L.T("Exit code {0} (0x{1:X8})", result.ExitCode, unchecked((uint)result.ExitCode));
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} Command: {result.CommandLine}");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} Result : {(result.Success ? "SUCCESS" : "FAILED")} (exit code {result.ExitCode})");
            if (!string.IsNullOrWhiteSpace(result.Output))
            {
                foreach (var line in result.Output.Split('\n'))
                    if (line.Trim().Length > 0)
                        AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} {line.TrimEnd('\r')}");
            }

            if (result.Success)
                await RefreshInventoryCoreAsync();
            return result.Success;
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Unauthenticated)
        {
            var msg = L.T("Endpoint refused the upload: pair this endpoint first (connect from Fleet and enter the agent's 2FA code).");
            item.DeployStatus = DeployItemStatus.Failed;
            item.Detail = msg;
            DeployStatusBadge.Text = L.T("Deploy Failed");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} ERROR: {msg}");
            return false;
        }
        catch (Exception ex)
        {
            item.DeployStatus = DeployItemStatus.Failed;
            item.Detail = ex is RpcException rpc ? $"{rpc.StatusCode}: {rpc.Status.Detail}" : ex.Message;
            DeployStatusBadge.Text = L.T("Deploy Failed");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] {prefix} ERROR: {item.Detail}");
            return false;
        }
        finally
        {
            DeployRunBtn.IsEnabled = true;
        }
    }

    private void AppendDeployLog(string line)
    {
        // The same live log shows in the Install view's Deploy tab and on the Files tab.
        foreach (var box in new[] { DeployOutputBox, FilesV.LogBox })
        {
            // Keep the live log bounded (RunWinget can stream a lot of lines).
            if (box.Text.Length > 400_000)
            {
                var text = box.Text;
                var cut = text.IndexOf('\n', text.Length - 300_000);
                box.Text = "… (older log lines trimmed)\r\n" + (cut >= 0 ? text[(cut + 1)..] : text[^300_000..]);
            }
            box.AppendText(line + "\r\n");
            box.ScrollToEnd();
        }
        MirrorDeployLineToConsole(line); // MainWindow.Shell.cs
    }

    // ---------------- Automated Screenshot Generation ----------------
    /// <summary>
    /// Captures every page with sample endpoints only: the real address book, computer name, fingerprint and
    /// screen never appear (no agent connection is made; the session tab shows a generated sample desktop).
    /// </summary>
    private async Task RunAutomatedScreenshotsAsync(string outDir, int port)
    {
        Directory.CreateDirectory(outDir);
        PortBox.Text = port.ToString();
        HostBox.Text = "localhost";
        MachineProfile Sample(string name, string host, bool online, string userOs, string os = "Windows 11 Pro", EndpointKind kind = EndpointKind.WindowsAgent,
            string computerName = "") => new()
        {
            Name = name, Host = host, Port = 7443, IsOnline = online, StatusLabel = online ? "Online" : "Offline",
            UserAndOs = userOs, OsName = os, Kind = kind, ComputerName = computerName,
            LastSeenUtc = online ? DateTime.UtcNow : DateTime.UtcNow.AddHours(-20),
            CpuPercent = online ? 14 : 0, RamPercent = online ? 46 : 0, LatencyMs = online ? 4 : 0,
        };
        var office = Sample("Office-Workstation", "192.168.1.20", true, "Dana • 2560×1440", computerName: "OFFICE-WS");
        var study = Sample("Study-PC", "192.168.1.57", true, "Kids • 1920×1080", computerName: "STUDY-PC");
        study.LastKnownIp = "192.168.1.57";
        var media = Sample("Living-Room-MediaPC", "192.168.1.42", true, "Family • 3840×2160", "Windows 10 Pro");
        var kitchen = Sample("Kitchen-Laptop", "kitchen-laptop", false, "", computerName: "KITCHEN-LAPTOP");
        kitchen.LastKnownIp = "192.168.1.140";
        var lab = Sample("Home-Lab-Server", "192.168.1.15", true, "root • headless", "Ubuntu 24.04 LTS (Linux)");
        var nas = Sample("Home-Lab-NAS", "192.168.1.16", false, "Server • Headless", "NAS", EndpointKind.Nas);
        var ha = Sample("Home Assistant", "192.168.1.30", true, "", "Home Assistant OS", EndpointKind.HomeAssistant);
        foreach (var m in new[] { office, study, media, kitchen, lab, nas, ha }) _machines.Add(m);

        // Recent sessions with "last frame" thumbnails, and a few favourites (kept in memory only: UiSettings is read-only)
        office.Thumbnail = RenderSampleDesktop(480, 270, Color.FromRgb(30, 58, 138), Color.FromRgb(124, 58, 237));
        study.Thumbnail = RenderSampleDesktop(480, 270, Color.FromRgb(15, 118, 110), Color.FromRgb(56, 189, 248));
        media.Thumbnail = RenderSampleDesktop(480, 270, Color.FromRgb(136, 19, 55), Color.FromRgb(251, 191, 36));
        _ui.RecentEndpoints = new List<string> { HomeKey(office), HomeKey(study), HomeKey(media), HomeKey(lab) };
        _ui.FavoriteEndpoints = new List<string> { HomeKey(office), HomeKey(lab), HomeKey(ha) };
        foreach (var m in _machines) ApplyHomeFlags(m);
        MachinesList.SelectedItem = office;

        AgentPair2FaOverlay.Visibility = Visibility.Collapsed;
        LockOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = L.T("Central Relay ready. Scan LAN or select an endpoint in Fleet to open a tunnel.");
        async Task Shot(string name, int delay = 400)
        {
            await Task.Delay(delay);
            SaveWindowPng(Path.Combine(outDir, $"controller-{name}.png"));
        }

        // ---- Home (connect-first) ----
        NavHome.IsChecked = true;
        RefreshHome();
        await Shot("home", 600);
        HomeViewListBtn.IsChecked = true;
        await Shot("home-list");
        HomeViewGridBtn.IsChecked = true;
        HomeAddressBox.Text = "study-pc";
        HomeConnectMenuBtn.ContextMenu!.PlacementTarget = HomeConnectMenuBtn;
        HomeConnectMenuBtn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        HomeConnectMenuBtn.ContextMenu.IsOpen = true;
        await Shot("home-connect-menu");
        HomeConnectMenuBtn.ContextMenu.IsOpen = false;
        HomeAddressBox.Text = "";

        // ---- Session tab (sample desktop) ----
        office.IsConnected = true;
        office.StatusLabel = "Connected";
        TargetTitleText.Text = office.DisplayTitle;
        SetBadge(L.T("Connected · {0} ms", 4), Tone.Success);
        ShowDemoSession(office);
        await Shot("session", 700);
        var shownPreset = _streamPreset;
        SelectPreset(StreamPreset.Custom);
        await Shot("session-custom", 300);
        SelectPreset(shownPreset);
        HideSessionToolbar();
        await Shot("session-toolbar-hidden", 500);
        ShowSessionToolbar();

        // ---- Manage pages ----
        foreach (var (nav, name) in new[] { (NavOverview, "overview"), (NavFleet, "fleet"), (NavInventory, "inventory"), (NavShell, "shell") })
        {
            nav.IsChecked = true;
            await Shot(name, 450);
        }
        NavDeploy.IsChecked = true;
        await Shot("deploy", 450);
        await CaptureDeployScreenshotsAsync(outDir);
        NavSystem.IsChecked = true;
        await Shot("settings");
        foreach (var (nav, name) in new[] { (NavUpdates, "updates"), (NavFiles, "files"), (NavServices, "services"), (NavScripts, "scripts"), (NavAiAgent, "ai") })
        {
            nav.IsChecked = true;
            await Shot(name, 450);
        }

        NavOverview.IsChecked = true;
        AddActivity("FLEET", "Screenshot run: sample activity line for the live console.");
        SetConsoleOpen(true, persist: false);
        await Shot("console", 450);
        SetConsoleOpen(false, persist: false);

        _sidebarCollapsed = false;
        ApplySidebarState(animate: false);
        NavFleet.IsChecked = true;
        await Shot("sidebar-expanded", 450);
        _sidebarCollapsed = true;
        ApplySidebarState(animate: false);

        EndpointDrawerOverlay.Visibility = Visibility.Visible;
        await Shot("endpoint-drawer", 350);
        EndpointDrawerOverlay.Visibility = Visibility.Collapsed;

        // Edit an endpoint whose computer name is known: "Connect using" choice, then an invalid host.
        OnCardEditClick(new Button { Tag = study }, new RoutedEventArgs());
        await Shot("endpoint-edit", 350);
        HostBox.Text = "study pc";
        ValidateDrawerAddress(BuildProfileFromDrawer());
        await Shot("endpoint-edit-invalid", 250);
        EndpointDrawerOverlay.Visibility = Visibility.Collapsed;

        AlertDrawerOverlay.Visibility = Visibility.Visible;
        await Shot("alerts", 350);
        AlertDrawerOverlay.Visibility = Visibility.Collapsed;

        try { OnOpenAboutClick(this, new RoutedEventArgs()); } catch { AboutOverlay.Visibility = Visibility.Visible; }
        await Task.Delay(450);
        // Never write real 2FA material into a screenshot
        AboutTotpSecretBox.Text = "•••• redacted ••••";
        AboutBackupCodesBox.Text = "•••• redacted ••••";
        AboutFingerprintBox.Text = "•••• redacted ••••";
        AboutHubKeyBox.Text = "•••• redacted ••••";
        AboutQrImage.Source = null;
        SecurityDiagText.Text = L.T("(redacted for screenshot)");
        await Shot("about", 50);
        AboutOverlay.Visibility = Visibility.Collapsed;

        // Themed in-app dialog (replaces the native message box)
        NavHome.IsChecked = true;
        var dialogShot = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(700);
            SaveWindowPngWithPopups(Path.Combine(outDir, "controller-dialog.png"));
            foreach (Window w in Application.Current.Windows)
                if (w is Views.AuroraDialog d) d.Close();
        });
        RtlMessageBox.Show(this, L.T("Restart remote endpoint '{0}' ({1})?", study.DisplayTitle, study.Address),
            L.T("Home RMS — Confirm Restart"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        await dialogShot.Task.Unwrap();

        LockOverlay.Visibility = Visibility.Visible;
        await Shot("lock", 350);

        Application.Current.Shutdown(0);
        Environment.Exit(0);
    }

    /// <summary>Screenshot of the screen area under this window (includes owned dialogs on top of it).</summary>
    private void SaveWindowPngWithPopups(string filePath)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var origin = RootGrid.PointToScreen(new Point(0, 0));
        var w = (int)(RootGrid.ActualWidth * dpi.DpiScaleX);
        var h = (int)(RootGrid.ActualHeight * dpi.DpiScaleY);
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen((int)origin.X, (int)origin.Y, 0, 0, new System.Drawing.Size(w, h));
        bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private void SaveWindowPng(string filePath)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)(RootGrid.ActualWidth * dpi.DpiScaleX);
        var h = (int)(RootGrid.ActualHeight * dpi.DpiScaleY);
        if (w <= 0 || h <= 0) return;

        var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Bitmap sized to the client area (the Window's own size includes the frame: black strip on the right / bottom);
        // the Window is rendered, not RootGrid, so the right-to-left mirror transform of Hebrew is kept.
        rtb.Render(this);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    // ---------------- Helpers ----------------
    private static long Gb(long bytes) => bytes / (1024 * 1024 * 1024);
    private static string Short(Exception ex) =>
        ex is RpcException or AgentPairingException ? AgentErrors.Describe(ex) : ex.Message.Split('\n')[0];

    protected override void OnClosed(EventArgs e)
    {
        Disconnect();
        try { _centralHub.Dispose(); } catch { }
        base.OnClosed(e);
    }
}
