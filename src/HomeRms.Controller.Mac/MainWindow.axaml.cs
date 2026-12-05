using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Grpc.Core;
using HomeRms.Controller.Mac.Models;
using HomeRms.Controller.Mac.Services;
using HomeRms.Shared;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Mac;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<MachineProfile> _machines = new();
    private MachineProfile? _connectedProfile;
    private RmsConnection? _conn;
    private AgentInfo? _agentInfo;

    private List<AppItem> _allApps = new();
    private List<ProcItem> _allProcs = new();

    private AsyncDuplexStreamingCall<ShellInput, ShellOutput>? _shellCall;
    private readonly SemaphoreSlim _shellWriteLock = new(1, 1);
    private readonly List<string> _shellHistory = new();
    private int _historyIndex = -1;

    private CancellationTokenSource? _streamCts;
    private AsyncClientStreamingCall<InputEvent, InputAck>? _inputCall;
    private Channel<InputEvent>? _inputChannel;
    private int _frameWidth = 1920;
    private int _frameHeight = 1080;
    private bool _controlWanted;
    private bool _isFullScreen;
    private WindowState _prevWindowState = WindowState.Normal;

    private readonly bool _preview;

    public MainWindow() : this(preview: false) { }

    /// <param name="preview">Screenshot / design preview: sample endpoints, no LAN probing, nothing saved.</param>
    public MainWindow(bool preview)
    {
        _preview = preview;
        InitializeComponent();

        try { DevCertificates.EnsureDeploymentCertificates(RmsPaths.CertDir, RmsPaths.CertPassword); }
        catch { /* surfaced on connect if needed */ }

        foreach (var m in preview ? PreviewMachines() : MachineStore.Load())
            _machines.Add(m);
        InitializeLanguage();

        MachinesList.ItemsSource = _machines;
        MachineSwitcher.ItemsSource = _machines;
        if (_machines.Count > 0)
        {
            MachinesList.SelectedIndex = 0;
            MachineSwitcher.SelectedIndex = 0;
        }

        ShellOutput.Text =
            "Home RMS Interactive Shell Console (Cross-Platform -> Windows PowerShell / Linux Bash)\r\n" +
            "Connected over Mutual TLS (HTTP/2). Every command executed here is recorded in the remote agent's visible activity log.\r\n" +
            "--------------------------------------------------------------------------------------------------------------------\r\n";

        DeployOutputBox.Text =
            "Home RMS Software Deployment & Update Console (Cross-Platform -> Windows / Linux Agent)\r\n" +
            "Select an installer (.exe, .msi, .msp, .ps1) or click Update All Packages to upgrade via winget / apt / dnf / pacman.\r\n" +
            "--------------------------------------------------------------------------------------------------------------------\r\n";

        Opened += async (_, _) =>
        {
            if (_preview) return;
            await ProbeAllMachinesAsync();
            _ = CheckGitHubUpdateInBackgroundAsync();
        };
        Closed += (_, _) => Disconnect();
    }

    private string? _pendingUpdateTag;

    private async Task CheckGitHubUpdateInBackgroundAsync()
    {
        try
        {
            await Task.Delay(2500);
            var ver = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 0);
            var cur = new Version(ver.Major, ver.Minor, ver.Build);
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HomeRmsControllerCrossPlatform/1.0");
            var json = await http.GetStringAsync("https://api.github.com/repos/dor2500/home-rms/releases/latest");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var clean = tag.Trim().TrimStart('v', 'V').Split('-')[0];
            if (Version.TryParse(clean, out var remote) && remote > cur)
            {
                _pendingUpdateTag = tag;
                UpdateBtn.Content = L.T("⬇ Update {0}", tag);
                UpdateBtn.Classes.Set("primary", true);
            }
            else
            {
                UpdateBtn.Content = $"v{cur} ✓";
            }
        }
        catch { }
    }

    private void OnCheckOrApplyUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingUpdateTag is not null)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://github.com/dor2500/home-rms/releases/latest",
                    UseShellExecute = true
                });
            }
            catch { }
        }
        else
        {
            _ = CheckGitHubUpdateInBackgroundAsync();
        }
    }

    // ---------------- Navigation ----------------
    private TaskCompletionSource<string?>? _agent2FaTcs;

    private async Task<string?> Prompt2FaCodeAsync(string target)
    {
        _agent2FaTcs?.TrySetResult(null);
        _agent2FaTcs = new TaskCompletionSource<string?>();
        Agent2FaCodeBox.Text = "";
        AgentPairPromptText.Text = L.T("Enter the 6-digit 2FA code shown on {0} to pair:", target);
        AgentPair2FaOverlay.IsVisible = true;
        Agent2FaCodeBox.Focus();
        return await _agent2FaTcs.Task;
    }

    private void OnSubmitAgent2FaClick(object? sender, RoutedEventArgs e)
    {
        AgentPair2FaOverlay.IsVisible = false;
        _agent2FaTcs?.TrySetResult(Agent2FaCodeBox.Text);
    }

    private void OnCancelAgent2FaClick(object? sender, RoutedEventArgs e)
    {
        AgentPair2FaOverlay.IsVisible = false;
        _agent2FaTcs?.TrySetResult(null);
    }

    private bool _settingLangCombo;

    /// <summary>Language picker (Auto / English / עברית), persisted in ~/.config/HomeRMS/controller-mac.language.</summary>
    private void InitializeLanguage()
    {
        // preview: the language was chosen on the command line and is never saved
        var pref = _preview ? L.Language : LanguagePreference.Apply(AvaloniaLocalizer.PreferenceApp);
        _settingLangCombo = true;
        foreach (var item in LangCombo.Items.OfType<ComboBoxItem>())
            if (item.Tag as string == pref) LangCombo.SelectedItem = item;
        _settingLangCombo = false;
        AvaloniaLocalizer.Apply(this);
    }

    private void OnLangComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_settingLangCombo || LangCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        LanguagePreference.Save(AvaloniaLocalizer.PreferenceApp, tag);
        L.SetLanguage(tag);
        AvaloniaLocalizer.Apply(this);
    }

    private void OnThemeComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ThemeCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (Application.Current is null) return;
        Application.Current.RequestedThemeVariant = tag switch
        {
            "System" => Avalonia.Styling.ThemeVariant.Default,
            "Light" => Avalonia.Styling.ThemeVariant.Light,
            _ => Avalonia.Styling.ThemeVariant.Dark,
        };
    }

    private async void OnUpgradeAllClick(object? sender, RoutedEventArgs e)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;
        if (_conn is null) return;

        UpgradeAllBtn.IsEnabled = false;
        DeployStatusBadge.Text = L.T("Updating all…");
        DeployOutputBox.Text += $"\r\n[{DateTime.Now:HH:mm:ss}] Starting UpgradeAll on {_agentInfo?.MachineName ?? "agent"}...\r\n";
        try
        {
            using var call = _conn.Client.UpgradeAll(new UpgradeAllRequest());
            await foreach (var p in call.ResponseStream.ReadAllAsync())
            {
                if (!string.IsNullOrWhiteSpace(p.LogLine))
                    DeployOutputBox.Text += p.LogLine + "\r\n";
                else if (!string.IsNullOrWhiteSpace(p.ExitMessage))
                    DeployOutputBox.Text += $"[{p.Phase}] {p.PackageId} {p.ExitMessage}\r\n";
                DeployOutputBox.CaretIndex = DeployOutputBox.Text.Length;
                if (p.Done)
                {
                    DeployStatusBadge.Text = p.ExitCode == 0 ? L.T("Done") : L.T("Exit {0}", p.ExitCode);
                    DeployOutputBox.Text += $"[{DateTime.Now:HH:mm:ss}] UpgradeAll finished (exit {p.ExitCode}).\r\n";
                }
            }
        }
        catch (Exception ex)
        {
            DeployStatusBadge.Text = L.T("Failed");
            DeployOutputBox.Text += $"UpgradeAll failed: {Short(ex)}\r\n";
        }
        finally
        {
            UpgradeAllBtn.IsEnabled = true;
        }
    }

    private void OnNavTabChanged(object? sender, RoutedEventArgs e)
    {
        if (FleetPanel is null || InventoryPanel is null || DesktopPanel is null || ShellPanel is null || DeployPanel is null || SystemPanel is null) return;

        if (_isFullScreen && NavDesktop.IsChecked != true)
            SetFullScreen(false);

        FleetPanel.IsVisible = NavFleet.IsChecked == true;
        InventoryPanel.IsVisible = NavInventory.IsChecked == true;
        DesktopPanel.IsVisible = NavDesktop.IsChecked == true;
        ShellPanel.IsVisible = NavShell.IsChecked == true;
        DeployPanel.IsVisible = NavDeploy.IsChecked == true;

        var showSettings = NavUpdates.IsChecked == true || NavSystem.IsChecked == true;
        SystemPanel.IsVisible = showSettings;

        // Home tab vs. session tab: the floating session toolbar belongs to the session
        var inSession = NavFleet.IsChecked != true;
        RailBorder.IsVisible = inSession && !_isFullScreen;
        SessionTab.IsVisible = inSession || _conn is not null;
        SessionTab.Classes.Set("active", inSession);

        if (showSettings)
        {
            if (_win11Page is null) InitWin11Settings();
            if (NavUpdates.IsChecked == true)
                SelectWin11Page(SystemCatalog.Win11Pages.First(p => p.Id == "updates"));
            else if (NavSystem.IsChecked == true && _win11Page?.Id == "updates")
                SelectWin11Page(SystemCatalog.Win11Pages[0]);
        }
    }

    // ---------------- Windows 11 Style Settings & Updates ----------------
    private SystemCatalog.Win11SettingsPage? _win11Page;
    private string _win11LastArea = "system";
    private SystemCatalog.Table _sysTable = SystemCatalog.Table.Empty;
    private List<Dictionary<string, string>> _sysVisible = new();

    private void InitWin11Settings()
    {
        Win11SidebarPanel.Children.Clear();
        foreach (var page in SystemCatalog.Win11Pages)
        {
            var btn = new Button
            {
                Content = $"{page.Icon}  {page.Title}",
                Tag = page,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(12, 8, 12, 8),
                BorderThickness = new Thickness(0)
            };
            btn.Classes.Add("side");
            btn.Click += (_, _) => SelectWin11Page(page);
            Win11SidebarPanel.Children.Add(btn);
        }
        SelectWin11Page(SystemCatalog.Win11Pages[0]);
        AvaloniaLocalizer.Walk(Win11SidebarPanel);
    }

    private void SelectWin11Page(SystemCatalog.Win11SettingsPage page)
    {
        _win11Page = page;
        foreach (var b in Win11SidebarPanel.Children.OfType<Button>())
        {
            var active = ReferenceEquals(b.Tag, page);
            b.Classes.Set("active", active);
        }

        Win11PageTitle.Text = $"{page.Icon}  {L.T(page.Title)}";
        Win11PageSubtitle.Text = L.T(page.Subtitle);
        SystemTargetLabel.Text = "Target — " + page.TargetHint;
        SystemExtraLabel.Text = "Extra — " + (page.Items.FirstOrDefault(i => i.ExtraHint is not null)?.ExtraHint ?? "(optional)");
        RenderWin11Cards(page.Items);
    }

    private void OnSettingsSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_win11Page is null) return;
        var q = (SettingsSearchBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(q))
        {
            Win11PageTitle.Text = $"{_win11Page.Icon}  {L.T(_win11Page.Title)}";
            Win11PageSubtitle.Text = L.T(_win11Page.Subtitle);
            RenderWin11Cards(_win11Page.Items);
            return;
        }

        var matches = SystemCatalog.Win11Pages
            .SelectMany(p => p.Items)
            .Where(i => i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Win11PageTitle.Text = L.T("🔍  Search: \"{0}\"", q);
        Win11PageSubtitle.Text = L.T("{0} matching setting(s)", matches.Count);
        RenderWin11Cards(matches);
    }

    private void RenderWin11Cards(IReadOnlyList<SystemCatalog.Win11SettingItem> items)
    {
        Win11CardsPanel.Children.Clear();
        foreach (var item in items)
        {
            var card = new Border
            {
                Padding = new Thickness(18, 14, 18, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };
            card.Classes.Add("card");

            var dock = new DockPanel();
            var btn = new Button
            {
                Content = item.ButtonLabel,
                Padding = new Thickness(14, 7, 14, 7),
                FontSize = 12,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            btn.Classes.Add(item.Dangerous ? "danger" : "primary");
            DockPanel.SetDock(btn, Dock.Right);
            btn.Click += async (_, _) => await RunWin11ItemAsync(item);

            var textStack = new StackPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            textStack.Children.Add(new TextBlock { Text = item.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
            var subtitle = new TextBlock { Text = item.Subtitle, FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
            subtitle.Classes.Add("sub");
            textStack.Children.Add(subtitle);

            dock.Children.Add(btn);
            dock.Children.Add(textStack);
            card.Child = dock;
            Win11CardsPanel.Children.Add(card);
        }
        AvaloniaLocalizer.Walk(Win11CardsPanel);
    }

    private async Task RunWin11ItemAsync(SystemCatalog.Win11SettingItem item)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;

        var rawTarget = (SystemTargetBox.Text ?? "").Trim();
        var rawExtra = (SystemExtraBox.Text ?? "").Trim();
        var target = rawTarget.Length == 0 && !string.IsNullOrWhiteSpace(item.DefaultTarget) ? item.DefaultTarget! : rawTarget;
        var extra = rawExtra.Length == 0 && !string.IsNullOrWhiteSpace(item.DefaultExtra) ? item.DefaultExtra! : rawExtra;

        if (item.NeedsTarget && target.Length == 0)
        {
            SystemMessageText.Text = L.T("'{0}' needs a Target ({1}).", item.Title, _win11Page?.TargetHint);
            SystemMessageText.Foreground = ThemeBrush("WarningBrush", Color.FromRgb(251, 191, 36));
            return;
        }

        if (item.Dangerous && !ConfirmDangerous(new SystemAction(item.Action, item.Title, item.NeedsTarget, item.ExtraHint, item.Dangerous, item.LongRunning), target))
            return;

        _win11LastArea = item.Area;
        try
        {
            SystemMessageText.Text = L.T("Running {0}/{1}…", item.Area, item.Action);
            SystemMessageText.Foreground = ThemeBrush("MutedBrush", Color.FromRgb(133, 131, 122));
            var res = await _conn!.Client.SystemOpAsync(
                new SystemOpRequest { Area = item.Area, Action = item.Action, Target = target, Extra = extra },
                deadline: DateTime.UtcNow.AddMinutes(item.LongRunning ? 50 : 2.2));

            SystemAdminText.Text = res.IsElevated ? "🛡 Agent: Administrator" : "⚠ Agent: Standard User (--elevate)";
            SystemAdminBadge.Background = res.IsElevated ? ThemeBrush("SuccessSoftBrush", Color.FromArgb(31, 74, 222, 128)) : ThemeBrush("WarningSoftBrush", Color.FromArgb(36, 251, 191, 36));
            SystemAdminText.Foreground = res.IsElevated ? ThemeBrush("SuccessBrush", Color.FromRgb(74, 222, 128)) : ThemeBrush("WarningBrush", Color.FromRgb(251, 191, 36));

            SetSystemTable(SystemCatalog.ParseTable(res.JsonData));
            SystemMessageText.Text = (res.Success ? "✔ " : "✖ ") + res.Message;
            SystemMessageText.Foreground = res.Success ? ThemeBrush("SuccessBrush", Color.FromRgb(74, 222, 128)) : ThemeBrush("DangerBrush", Color.FromRgb(255, 90, 95));
        }
        catch (Exception ex)
        {
            SystemMessageText.Text = "✖ " + Short(ex);
            SystemMessageText.Foreground = ThemeBrush("DangerBrush", Color.FromRgb(255, 90, 95));
        }
    }

    private string? _armedAction;
    private DateTime _armedAt;

    private bool ConfirmDangerous(SystemAction action, string target)
    {
        var key = $"{_win11Page?.Id}/{action.Id}/{target}";
        if (_armedAction == key && (DateTime.UtcNow - _armedAt).TotalSeconds < 5)
        {
            _armedAction = null;
            return true;
        }
        _armedAction = key;
        _armedAt = DateTime.UtcNow;
        SystemMessageText.Foreground = ThemeBrush("WarningBrush", Color.FromRgb(251, 191, 36));
        SystemMessageText.Text = L.T("⚠ '{0}' changes the remote PC. Click it again within 5 seconds to confirm.", action.Label);
        return false;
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

    private void OnSystemFilterChanged(object? sender, TextChangedEventArgs e) => ApplySystemFilter();

    private void OnSystemRowSelected(object? sender, SelectionChangedEventArgs e)
    {
        var i = SystemRowsList.SelectedIndex;
        if (i < 0 || i >= _sysVisible.Count) return;
        var target = SystemCatalog.TargetFromRow(_win11LastArea, _sysVisible[i]);
        if (target.Length > 0) SystemTargetBox.Text = target;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            if (NavDesktop.IsChecked != true)
                NavDesktop.IsChecked = true;
            SetFullScreen(!_isFullScreen);
            return;
        }
        if (e.Key == Key.Escape && _isFullScreen)
        {
            e.Handled = true;
            SetFullScreen(false);
            return;
        }

        if (NavDesktop.IsChecked == true && _inputCall is not null &&
            FocusManager?.GetFocusedElement() is not TextBox)
        {
            OnScreenKeyDown(sender, e);
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (NavDesktop.IsChecked == true && _inputCall is not null &&
            FocusManager?.GetFocusedElement() is not TextBox)
        {
            OnScreenKeyUp(sender, e);
        }
    }

    private void OnToggleFullScreenClick(object? sender, RoutedEventArgs e) => SetFullScreen(!_isFullScreen);

    private void SetFullScreen(bool fullScreen)
    {
        if (_isFullScreen == fullScreen) return;
        _isFullScreen = fullScreen;

        if (fullScreen)
        {
            _prevWindowState = WindowState;
            RailBorder.IsVisible = false;
            TopBarBorder.IsVisible = false;
            DesktopToolbarBorder.IsVisible = false;
            WorkspaceGrid.Margin = new Thickness(0);
            ScreenCanvasBorder.CornerRadius = new CornerRadius(0);
            ScreenCanvasBorder.BorderThickness = new Thickness(0);
            FullscreenHud.IsVisible = true;
            WindowState = WindowState.FullScreen;
            ScreenImage.Focus();
        }
        else
        {
            WindowState = _prevWindowState == WindowState.Minimized ? WindowState.Normal : _prevWindowState;
            RailBorder.IsVisible = NavFleet.IsChecked != true;
            TopBarBorder.IsVisible = true;
            DesktopToolbarBorder.IsVisible = true;
            WorkspaceGrid.Margin = new Thickness(20, 16, 20, 18);
            ScreenCanvasBorder.CornerRadius = new CornerRadius(14);
            WorkspaceGrid.Margin = new Thickness(24, 18, 24, 20);
            ScreenCanvasBorder.BorderThickness = new Thickness(1);
            FullscreenHud.IsVisible = false;
        }
    }

    // ---------------- Machine List & Probing ----------------
    private void OnMachineSwitcherChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (MachineSwitcher.SelectedItem is not MachineProfile m) return;
        if (!ReferenceEquals(MachinesList.SelectedItem, m))
            MachinesList.SelectedItem = m;
    }

    private void OnMachineSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile m) return;
        if (!ReferenceEquals(MachineSwitcher.SelectedItem, m))
            MachineSwitcher.SelectedItem = m;
        NameBox.Text = m.Name;
        HostBox.Text = m.Host;
        PortBox.Text = m.Port.ToString();

        if (_conn is null)
        {
            TargetTitleText.Text = m.DisplayTitle;
            StatusText.Text = L.T("Endpoint {0} • Click Connect to open an authenticated mTLS session.", m.Address);
        }
    }

    private async void OnMachineDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile) return;
        if (_conn is not null) Disconnect();
        await ConnectToCurrentFieldsAsync();
    }

    private void OnSaveMachineClick(object? sender, RoutedEventArgs e)
    {
        var host = (HostBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(host)) return;
        if (!int.TryParse(PortBox.Text, out var port)) port = 7443;
        var name = string.IsNullOrWhiteSpace(NameBox.Text) ? host : NameBox.Text.Trim();

        var existing = _machines.FirstOrDefault(m =>
            string.Equals(m.Host, host, StringComparison.OrdinalIgnoreCase) && m.Port == port);

        if (existing is not null)
        {
            existing.Name = name;
            MachinesList.SelectedItem = existing;
        }
        else
        {
            var created = new MachineProfile { Name = name, Host = host, Port = port, StatusLabel = L.T("Saved") };
            _machines.Add(created);
            MachinesList.SelectedItem = created;
        }

        MachineStore.Save(_machines);
        _ = ProbeAllMachinesAsync();
    }

    private void OnRemoveMachineClick(object? sender, RoutedEventArgs e)
    {
        if (MachinesList.SelectedItem is not MachineProfile selected) return;
        if (_connectedProfile == selected) Disconnect();
        _machines.Remove(selected);
        MachineStore.Save(_machines);
        if (_machines.Count > 0) MachinesList.SelectedIndex = 0;
    }

    private async void OnProbeMachinesClick(object? sender, RoutedEventArgs e) => await ProbeAllMachinesAsync();

    private async Task ProbeAllMachinesAsync()
    {
        if (ProbeBtn is not null) ProbeBtn.IsEnabled = false;
        try
        {
            await DiscoverLanAgentsAsync();

            var tasks = _machines.ToList().Select(async m =>
            {
                if (m == _connectedProfile && _conn is not null)
                {
                    m.IsOnline = true;
                    m.IsConnected = true;
                    m.StatusLabel = L.T("Connected");
                    return;
                }

                try
                {
                    using var temp = new RmsConnection(m.Host, m.Port);
                    var info = await temp.Client.GetAgentInfoAsync(
                        new Empty(), deadline: DateTime.UtcNow.AddSeconds(2.5));
                    m.IsOnline = true;
                    m.IsConnected = false;
                    m.StatusLabel = L.T("Online");
                    m.UserAndOs = $"{info.LoggedInUser} • {info.PrimaryScreenWidth}×{info.PrimaryScreenHeight}";
                }
                catch
                {
                    m.IsOnline = false;
                    m.IsConnected = false;
                    m.StatusLabel = L.T("Offline");
                }
            });
            await Task.WhenAll(tasks);
        }
        finally
        {
            if (ProbeBtn is not null) ProbeBtn.IsEnabled = true;
        }
    }

    private async Task DiscoverLanAgentsAsync()
    {
        var changed = false;
        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            var probe = Encoding.UTF8.GetBytes("HOMERMS_DISCOVER_V1");
            await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, 7443));

            var replies = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
            while (!cts.IsCancellationRequested)
            {
                var packet = await udp.ReceiveAsync(cts.Token);
                var text = Encoding.UTF8.GetString(packet.Buffer).Trim();
                var parts = text.Split('|');
                if (parts.Length < 3 || parts[0] != "HOMERMS_AGENT_V1") continue;

                var machineName = parts[1].Length <= 64 ? parts[1] : parts[1][..64];
                if (!int.TryParse(parts[2], out var port) || port is < 1 or > 65535) port = 7443;
                if (++replies > 64) break; // a LAN flood must not fill the saved list
                var ip = packet.RemoteEndPoint.Address.ToString();

                // Discovery replies are unauthenticated UDP: never let one rewrite the Host of a saved
                // entry (anyone on the LAN could answer with a known machine name and redirect it).
                // A reply from a new address is only ever added as a separate "Discovered" entry.
                var known = _machines.Any(m =>
                    string.Equals(m.Host, ip, StringComparison.OrdinalIgnoreCase) && m.Port == port);
                if (!known)
                {
                    var nameTaken = _machines.Any(m => string.Equals(m.Name, machineName, StringComparison.OrdinalIgnoreCase));
                    _machines.Add(new MachineProfile
                    {
                        Name = nameTaken ? $"{machineName} ({ip})" : machineName,
                        Host = ip,
                        Port = port,
                        StatusLabel = "Discovered"
                    });
                    changed = true;
                }
            }
        }
        catch
        {
            // Expected timeout when UDP listen window closes
        }
        // Saved after the receive window closes (the timeout ends the loop with an exception).
        if (changed)
            MachineStore.Save(_machines);
    }

    // ---------------- Connection ----------------
    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_conn is not null)
        {
            Disconnect();
            return;
        }
        await ConnectToCurrentFieldsAsync();
    }

    private async Task<bool> ConnectToCurrentFieldsAsync()
    {
        var host = (HostBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(host)) host = "localhost";
        if (!int.TryParse(PortBox.Text, out var port)) port = 7443;

        try
        {
            ConnectBtn.IsEnabled = false;
            StatusText.Text = L.T("Establishing Mutual-TLS handshake with {0}:{1}…", host, port);
            SetBadge(L.T("Connecting…"), Color.FromArgb(36, 251, 191, 36), Color.FromRgb(251, 191, 36));
            SessionTabDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36));

            var sw = Stopwatch.StartNew();
            var conn = new RmsConnection(host, port);
            try
            {
                _agentInfo = await conn.Client.GetAgentInfoAsync(new Empty(),
                    deadline: DateTime.UtcNow.AddSeconds(75));
            }
            catch (RpcException rpcEx) when (rpcEx.StatusCode == StatusCode.Unauthenticated && rpcEx.Status.Detail == "2FA_REQUIRED")
            {
                var code = await Prompt2FaCodeAsync($"{host}:{port}");
                if (string.IsNullOrWhiteSpace(code))
                    throw new InvalidOperationException("2FA pairing cancelled.");
                var pairRes = await conn.Client.PairWith2FaAsync(
                    new PairRequest { TotpCode = code.Trim(), ControllerName = Environment.MachineName },
                    deadline: DateTime.UtcNow.AddSeconds(10));
                if (!pairRes.Success)
                    throw new InvalidOperationException($"2FA pairing failed: {pairRes.Message}");
                _agentInfo = await conn.Client.GetAgentInfoAsync(new Empty(),
                    deadline: DateTime.UtcNow.AddSeconds(10));
            }
            sw.Stop();
            _conn = conn;
            _frameWidth = _agentInfo.PrimaryScreenWidth;
            _frameHeight = _agentInfo.PrimaryScreenHeight;

            var profile = _machines.FirstOrDefault(m =>
                string.Equals(m.Host, host, StringComparison.OrdinalIgnoreCase) && m.Port == port);
            if (profile is not null)
            {
                _connectedProfile = profile;
                profile.IsOnline = true;
                profile.IsConnected = true;
                profile.StatusLabel = L.T("Connected");
                profile.UserAndOs = $"{_agentInfo.LoggedInUser} • {_agentInfo.PrimaryScreenWidth}×{_agentInfo.PrimaryScreenHeight}";
            }

            TargetTitleText.Text = $"{_agentInfo.MachineName} ({host}:{port})";
            StatusText.Text =
                L.T("User: {0}  •  Display: {1}×{2}  •  Ping: {3} ms  •  OS: {4}", _agentInfo.LoggedInUser, _agentInfo.PrimaryScreenWidth, _agentInfo.PrimaryScreenHeight, sw.ElapsedMilliseconds, _agentInfo.OsVersion);
            SetBadge(L.T("Connected ({0}ms)", sw.ElapsedMilliseconds), Color.FromArgb(31, 45, 212, 191), Color.FromRgb(45, 212, 191));

            ConnectBtn.Content = L.T("Disconnect");
            SetButtonKind(ConnectBtn, danger: true);
            ShowSessionTab(_agentInfo.MachineName, connected: true);
            NavDesktop.IsChecked = true; // connect-first: land on the remote screen

            await RefreshInventoryCoreAsync();
            return true;
        }
        catch (Exception ex)
        {
            _conn = null;
            SetBadge(L.T("Connection Failed"), Color.FromArgb(31, 251, 113, 133), Color.FromRgb(251, 113, 133));
            if (_conn is null) ShowSessionTab(null, connected: false);
            StatusText.Text = L.T("Could not connect: {0}", Short(ex));
            if (ex is RpcException { StatusCode: StatusCode.PermissionDenied })
            {
                // Lets the agent owner pre-pin this controller (HomeRmsAgent --pin <fingerprint>).
                try { StatusText.Text += "  •  This controller's SHA-256: " + ControllerIdentity.GetSha256Fingerprint(ControllerIdentity.GetOrCreateUniqueControllerCert()); }
                catch { /* identity unavailable: keep the plain error */ }
            }
            return false;
        }
        finally
        {
            ConnectBtn.IsEnabled = true;
        }
    }

    private void Disconnect()
    {
        StopStream();
        try { _shellCall?.Dispose(); } catch { }
        _shellCall = null;
        _conn?.Dispose();
        _conn = null;
        _agentInfo = null;

        if (_connectedProfile is not null)
        {
            _connectedProfile.IsConnected = false;
            _connectedProfile.StatusLabel = _connectedProfile.IsOnline ? L.T("Online") : L.T("Ready");
            _connectedProfile = null;
        }

        ConnectBtn.Content = L.T("Connect");
        SetButtonKind(ConnectBtn, danger: false);
        SetBadge(L.T("Disconnected"), Color.FromArgb(20, 255, 255, 255), Color.FromRgb(110, 119, 148));
        StatusText.Text = L.T("Session closed. Click Connect to start a new session.");
        ShowSessionTab(null, connected: false);
        if (NavFleet is not null && NavFleet.IsChecked != true) NavFleet.IsChecked = true;
    }

    /// <summary>The header's session tab: name of the connected computer, or hidden when there is none.</summary>
    private void ShowSessionTab(string? machineName, bool connected)
    {
        if (SessionTab is null) return;
        SessionTabText.Text = machineName ?? L.T("Not connected");
        SessionTabDot.Fill = connected
            ? ThemeBrush("AccentTextBrush", Color.FromRgb(45, 212, 191))
            : ThemeBrush("MutedBrush", Color.FromRgb(110, 119, 148));
        SessionTab.IsVisible = connected || NavFleet.IsChecked != true;
    }

    private void OnSessionTabClick(object? sender, RoutedEventArgs e)
    {
        if (NavFleet.IsChecked == true) NavDesktop.IsChecked = true;
    }

    private void OnCloseSessionClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_conn is not null) Disconnect();
        else NavFleet.IsChecked = true;
    }

    private async void OnHostBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_conn is not null) Disconnect();
        await ConnectToCurrentFieldsAsync();
    }

    /// <summary>Keeps a small copy of the last remote frame as the endpoint's "Recent sessions" thumbnail.</summary>
    private void CaptureSessionThumbnail()
    {
        try
        {
            if (_connectedProfile is null || ScreenImage?.Source is not Bitmap frame) return;
            var size = frame.PixelSize;
            if (size.Width <= 0 || size.Height <= 0) return;
            var w = 360;
            var h = Math.Max(1, (int)(w * (double)size.Height / size.Width));
            _connectedProfile.Thumbnail = frame.CreateScaledBitmap(new PixelSize(w, h));
        }
        catch { /* a thumbnail is cosmetic */ }
    }

    private static IEnumerable<MachineProfile> PreviewMachines() =>
    [
        new() { Name = "Office-PC", Host = "192.168.1.20", Port = 7443, IsOnline = true, StatusLabel = L.T("Online"), UserAndOs = "dor • 2560×1440" },
        new() { Name = "Living Room", Host = "192.168.1.31", Port = 7443, IsOnline = true, StatusLabel = L.T("Online"), UserAndOs = "family • 1920×1080" },
        new() { Name = "Mom's Laptop", Host = "192.168.1.44", Port = 7443, StatusLabel = L.T("Offline"), UserAndOs = "rachel • 1366×768" },
        new() { Name = "Ubuntu Server", Host = "192.168.1.3", Port = 7443, IsOnline = true, StatusLabel = L.T("Online"), UserAndOs = "admin • 1280×800" },
    ];

    /// <summary>Preview only: show the window as if a session with <paramref name="machineName"/> were open.</summary>
    public void PreviewSession(string machineName, int page)
    {
        var profile = _machines.FirstOrDefault();
        if (profile is not null)
        {
            profile.IsConnected = true;
            profile.StatusLabel = L.T("Connected");
            MachinesList.SelectedItem = profile;
        }
        TargetTitleText.Text = $"{machineName} (192.168.1.20:7443)";
        StatusText.Text = L.T("User: {0}  •  Display: {1}×{2}  •  Ping: {3} ms  •  OS: {4}", "dor", 2560, 1440, 4, "Windows 11 Pro");
        SetBadge(L.T("Connected ({0}ms)", 4), Color.FromArgb(31, 45, 212, 191), Color.FromRgb(45, 212, 191));
        ConnectBtn.Content = L.T("Disconnect");
        SetButtonKind(ConnectBtn, danger: true);
        ShowSessionTab(machineName, connected: true);
        var tabs = new[] { NavFleet, NavDesktop, NavInventory, NavShell, NavDeploy, NavUpdates, NavSystem };
        tabs[Math.Clamp(page, 0, tabs.Length - 1)].IsChecked = true;
        SessionTab.IsVisible = true;
    }

    private void SetBadge(string text, Color bg, Color fg)
    {
        ConnBadgeText.Text = text;
        ConnBadgeBorder.Background = new SolidColorBrush(bg);
        ConnBadgeText.Foreground = new SolidColorBrush(fg);
    }

    // ---------------- Inventory ----------------
    private async void OnRefreshInventory(object? sender, RoutedEventArgs e)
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
                .Select(a => new AppItem(a.Name, a.Version, a.Publisher))
                .ToList();

            _allProcs = inv.Processes
                .OrderByDescending(p => p.WorkingSetBytes)
                .Select(p => new ProcItem(p.Pid, p.Name, p.WorkingSetBytes / (1024 * 1024)))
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

    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => ApplyInventoryFilter();

    private void ApplyInventoryFilter()
    {
        var q = SearchBox?.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(q))
        {
            AppsList.ItemsSource = _allApps;
            ProcList.ItemsSource = _allProcs;
            AppsCountText.Text = L.T("{0} apps", _allApps.Count);
            ProcsCountText.Text = L.T("{0} processes", _allProcs.Count);
            return;
        }

        var filteredApps = _allApps.Where(a =>
            a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            a.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        var filteredProcs = _allProcs.Where(p =>
            p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.Pid.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        AppsList.ItemsSource = filteredApps;
        ProcList.ItemsSource = filteredProcs;
        AppsCountText.Text = $"{filteredApps.Count} / {_allApps.Count} apps";
        ProcsCountText.Text = $"{filteredProcs.Count} / {_allProcs.Count} procs";
    }

    private async void OnKillSelectedProcessClick(object? sender, RoutedEventArgs e)
    {
        if (ProcList.SelectedItem is not ProcItem selected)
        {
            StatusText.Text = L.T("Select a process in the Running Processes list first.");
            return;
        }

        if (_conn is null && !await ConnectToCurrentFieldsAsync())
            return;

        try
        {
            var res = await _conn!.Client.KillProcessAsync(new KillProcessRequest { Pid = selected.Pid },
                deadline: DateTime.UtcNow.AddSeconds(10));
            StatusText.Text = res.Message;
            if (res.Success)
                await RefreshInventoryCoreAsync();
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
        try
        {
            await foreach (var msg in call.ResponseStream.ReadAllAsync())
            {
                var text = msg.Data;
                Dispatcher.UIThread.Post(() =>
                {
                    ShellOutput.Text += text;
                    ShellOutput.CaretIndex = ShellOutput.Text?.Length ?? 0;
                });
            }
        }
        catch (Exception ex) when (ex is RpcException or ObjectDisposedException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ShellOutput.Text += $"\r\n[shell stream closed: {Short(ex)}]\r\n";
            });
        }
    }

    private async void OnShellSend(object? sender, RoutedEventArgs e) => await SendShellLineAsync();

    private async void OnQuickCommandClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd })
        {
            ShellInputBox.Text = cmd;
            await SendShellLineAsync();
        }
    }

    private void OnClearShellClick(object? sender, RoutedEventArgs e) => ShellOutput.Text = "";

    private async void OnShellInputKeyDown(object? sender, KeyEventArgs e)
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
        if (_conn is null)
        {
            if (!await ConnectToCurrentFieldsAsync()) return;
        }

        var line = (ShellInputBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(line)) return;

        _shellHistory.Add(line);
        _historyIndex = _shellHistory.Count;
        ShellInputBox.Text = "";

        await EnsureShellAsync();
        if (_shellCall is null) return;

        ShellOutput.Text += $"\r\nPS {_agentInfo?.MachineName}> {line}\r\n";
        ShellOutput.CaretIndex = ShellOutput.Text?.Length ?? 0;

        await _shellWriteLock.WaitAsync();
        try { await _shellCall.RequestStream.WriteAsync(new ShellInput { Data = line }); }
        catch (Exception ex) { ShellOutput.Text += $"[send failed: {Short(ex)}]\r\n"; }
        finally { _shellWriteLock.Release(); }
    }

    // ---------------- Remote Desktop ----------------
    private async void OnToggleStream(object? sender, RoutedEventArgs e)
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

        _streamCts = new CancellationTokenSource();
        var token = _streamCts.Token;
        StreamBtn.Content = L.T("⏹  Stop Viewing");
        SetButtonKind(StreamBtn, danger: true);
        StreamStatus.Text = L.T("Awaiting on-machine consent…");

        var fps = int.TryParse(FpsBox.Text, out var f) ? Math.Clamp(f, 1, 60) : 60;
        var quality = int.TryParse(QualityBox.Text, out var q) ? Math.Clamp(q, 20, 95) : 80;
        var maxWidth = ScaleBox.SelectedItem is ComboBoxItem { Tag: string ts } && int.TryParse(ts, out var mw) ? mw : 0;
        _controlWanted = ControlCheck.IsChecked == true;
        var client = _conn.Client;

        var stats = new StreamStats();
        var statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        statsTimer.Tick += (_, _) => UpdateStreamStatus(stats);
        statsTimer.Start();

        try
        {
            // Read + decode on a worker thread; only painting happens on the UI thread
            await Task.Run(async () =>
            {
                using var call = client.StreamScreen(
                    new ScreenRequest
                    {
                        Fps = fps, Quality = quality, OperatorName = Environment.UserName,
                        MaxWidth = maxWidth, SupportsTiles = true, Chroma = 2
                    },
                    cancellationToken: token);

                await foreach (var frame in call.ResponseStream.ReadAllAsync(token))
                {
                    if (_inputCall is null && Volatile.Read(ref _controlWanted))
                        await Dispatcher.UIThread.InvokeAsync(StartInputStream);

                    var update = ScreenUpdate.Decode(frame);
                    stats.Add(frame.CalculateSize(), update.Regions.Count > 0, frame.Width, frame.Height);

                    // Tiles must be applied in order: slow the reader down instead of dropping frames
                    while (Volatile.Read(ref _uiQueued) > 2 && !token.IsCancellationRequested)
                        await Task.Delay(1, token);

                    Interlocked.Increment(ref _uiQueued);
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { ApplyScreenUpdate(update); }
                        catch (Exception ex)
                        {
                            // A bad frame (allocation failure, malformed region) must not crash the UI thread.
                            StreamStatus.Text = L.T("Frame skipped: {0}", Short(ex));
                        }
                        finally { Interlocked.Decrement(ref _uiQueued); }
                    }, DispatcherPriority.Render);
                }
            }, token);
        }
        catch (OperationCanceledException) { }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled) { }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied)
        {
            Dispatcher.UIThread.Post(() => { StreamStatus.Text = L.T("Access declined on the remote computer."); });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => { StreamStatus.Text = L.T("Stream ended: {0}", Short(ex)); });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                statsTimer.Stop();
                StopStream();
            });
        }
    }

    private void OnControlCheckChanged(object? sender, RoutedEventArgs e)
    {
        _controlWanted = ControlCheck.IsChecked == true;
        if (_streamCts is null) return;
        if (ControlCheck.IsChecked == true) StartInputStream();
        else StopInputStream();
    }

    private void StopStream()
    {
        if (_streamCts is not null) CaptureSessionThumbnail();
        _streamCts?.Cancel();
        _streamCts = null;
        StopInputStream();
        if (StreamBtn is not null)
        {
            StreamBtn.Content = L.T("▶  Start Viewing");
            SetButtonKind(StreamBtn, danger: false);
        }
        ResetRemoteCursor();
        if (StreamStatus is not null && !(StreamStatus.Text?.StartsWith("Access declined") ?? false) &&
            !(StreamStatus.Text?.StartsWith("Stream ended") ?? false))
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
        _inputChannel?.Writer.TryComplete();
        _inputChannel = null;
        var call = _inputCall;
        _inputCall = null;
        if (call is not null)
            _ = Task.Run(async () => { try { await call.RequestStream.CompleteAsync(); await call; } catch { } });
        StopClipboardSync();
        UpdateRemoteCursor();
    }

    private void QueueInput(InputEvent ev) => _inputChannel?.Writer.TryWrite(ev);

    private bool TryMapToScreen(Point p, out int nx, out int ny)
    {
        nx = ny = 0;
        var cw = ScreenImage.Bounds.Width;
        var ch = ScreenImage.Bounds.Height;
        if (cw <= 0 || ch <= 0) return false;

        var scale = Math.Min(cw / _frameWidth, ch / _frameHeight);
        var contentW = _frameWidth * scale;
        var contentH = _frameHeight * scale;
        var offX = (cw - contentW) / 2;
        var offY = (ch - contentH) / 2;

        var fx = (p.X - offX) / contentW;
        var fy = (p.Y - offY) / contentH;
        if (fx is < 0 or > 1 || fy is < 0 or > 1) return false;

        nx = (int)(fx * 65535);
        ny = (int)(fy * 65535);
        return true;
    }

    private long _lastMoveTicks;

    private void OnScreenPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_inputCall is null) return;
        var now = Environment.TickCount64;
        if (now - _lastMoveTicks < 16) return;
        _lastMoveTicks = now;
        if (TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y))
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseMove, X = x, Y = y });
    }

    private void OnScreenPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_inputCall is null) return;
        ScreenImage.Focus();
        var props = e.GetCurrentPoint(ScreenImage).Properties;
        var button = props.IsRightButtonPressed ? 1 : props.IsMiddleButtonPressed ? 2 : 0;
        if (TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y))
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseDown, X = x, Y = y, Button = button });
    }

    private void OnScreenPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_inputCall is null) return;
        var button = e.InitialPressMouseButton switch
        {
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => 0
        };
        if (TryMapToScreen(e.GetPosition(ScreenImage), out var x, out var y))
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseUp, X = x, Y = y, Button = button });
    }

    private void OnScreenPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_inputCall is null) return;
        QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.MouseWheel, Wheel = (int)(e.Delta.Y * 120) });
    }

    private async void OnScreenKeyDown(object? sender, KeyEventArgs e)
    {
        if (_inputCall is null) return;

        // Support both Ctrl+C/V and macOS Cmd+C/V (Meta) for automatic clipboard sync
        var isCtrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (isCtrlOrCmd && e.Key == Key.V && _conn is not null)
        {
            e.Handled = true;
            await SyncAndPasteToRemoteAsync();
            return;
        }

        if (isCtrlOrCmd && e.Key == Key.C && _conn is not null)
        {
            e.Handled = true;
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x11 }); // VK_CONTROL
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x43 }); // VK_C
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x43 });
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x11 });
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(200);
                    if (_conn is null) return;
                    var remoteClip = await _conn.Client.GetClipboardAsync(new Empty(),
                        deadline: DateTime.UtcNow.AddSeconds(3));
                    if (!string.IsNullOrEmpty(remoteClip.Text))
                        Dispatcher.UIThread.Post(async () => await SetLocalClipboardFromRemoteAsync(remoteClip.Text));
                }
                catch { }
            });
            return;
        }

        var vk = ToWin32VirtualKey(e.Key);
        if (vk != 0)
        {
            e.Handled = true;
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = vk });
        }
    }

    private async void OnSendClipboardClick(object? sender, RoutedEventArgs e) => await SyncAndPasteToRemoteAsync();

    private async Task SyncAndPasteToRemoteAsync()
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;
        try
        {
            var text = Clipboard is not null ? await Clipboard.GetTextAsync() ?? "" : "";
            await _conn!.Client.SetClipboardAsync(new ClipboardData { Text = text },
                deadline: DateTime.UtcNow.AddSeconds(5));

            if (_inputCall is not null)
            {
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x11 }); // VK_CONTROL
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = 0x56 }); // VK_V
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x56 });
                QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = 0x11 });
            }

            StatusText.Text = L.T("Sent clipboard to {0} ({1} chars).", _agentInfo?.MachineName, text.Length);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Clipboard send failed: {0}", Short(ex));
        }
    }

    private async void OnGetClipboardClick(object? sender, RoutedEventArgs e)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;
        try
        {
            var res = await _conn!.Client.GetClipboardAsync(new Empty(),
                deadline: DateTime.UtcNow.AddSeconds(5));
            if (!string.IsNullOrEmpty(res.Text) && Clipboard is not null)
                await SetLocalClipboardFromRemoteAsync(res.Text);
            StatusText.Text = L.T("Copied clipboard from {0} ({1} chars).", _agentInfo?.MachineName, res.Text.Length);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Clipboard fetch failed: {0}", Short(ex));
        }
    }

    private void OnScreenKeyUp(object? sender, KeyEventArgs e)
    {
        if (_inputCall is null) return;
        var vk = ToWin32VirtualKey(e.Key);
        if (vk != 0)
        {
            e.Handled = true;
            QueueInput(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = vk });
        }
    }

    private static int ToWin32VirtualKey(Key key) => key switch
    {
        Key.Back => 0x08,
        Key.Tab => 0x09,
        Key.Enter => 0x0D,
        Key.LeftShift or Key.RightShift => 0x10,
        Key.LeftCtrl or Key.RightCtrl => 0x11,
        Key.LeftAlt or Key.RightAlt => 0x12,
        Key.Escape => 0x1B,
        Key.Space => 0x20,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        Key.End => 0x23,
        Key.Home => 0x24,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.Insert => 0x2D,
        Key.Delete => 0x2E,
        >= Key.D0 and <= Key.D9 => 0x30 + (key - Key.D0),
        >= Key.A and <= Key.Z => 0x41 + (key - Key.A),
        Key.LWin or Key.RWin => 0x5B,
        >= Key.F1 and <= Key.F12 => 0x70 + (key - Key.F1),
        Key.OemSemicolon => 0xBA,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        Key.OemQuestion => 0xBF,
        Key.OemTilde => 0xC0,
        Key.OemOpenBrackets => 0xDB,
        Key.OemPipe => 0xDC,
        Key.OemCloseBrackets => 0xDD,
        Key.OemQuotes => 0xDE,
        _ => 0
    };

    private static long Gb(long bytes) => bytes / (1024 * 1024 * 1024);
    private static string Short(Exception ex) => ex.Message.Split('\n')[0];

    // ---------------- Silent Software Deployment ----------------
    private async void OnBrowseDeployFileClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Select Windows Installer Package (.exe, .msi, .msp, .ps1)"),
            AllowMultiple = false
        });
        if (files.Count > 0)
        {
            var localPath = files[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
                DeployFilePathBox.Text = localPath;
        }
    }

    private void OnDeployPresetFlagClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string flags })
            DeployArgsBox.Text = flags;
    }

    private void OnClearDeployLogClick(object? sender, RoutedEventArgs e) => DeployOutputBox.Text = "";

    private async void OnStartDeployClick(object? sender, RoutedEventArgs e)
    {
        var path = (DeployFilePathBox.Text ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            AppendDeployLog("[!] Please choose a valid local installer file (.exe, .msi, .msp, or .ps1) first.");
            return;
        }

        await DeployLocalFileCoreAsync(path, (DeployArgsBox.Text ?? "").Trim());
    }

    private async Task DeployLocalFileCoreAsync(string filePath, string args)
    {
        if (_conn is null && !await ConnectToCurrentFieldsAsync())
            return;

        var fileInfo = new FileInfo(filePath);
        var fileName = fileInfo.Name;
        var totalBytes = fileInfo.Length;

        try
        {
            DeployRunBtn.IsEnabled = false;
            DeployStatusBadge.Text = L.T("Uploading…");
            AppendDeployLog($"\r\n[{DateTime.Now:HH:mm:ss}] Preparing to deploy '{fileName}' ({totalBytes / 1024.0 / 1024.0:F2} MB) to {_agentInfo?.MachineName}…");

            using var call = _conn!.Client.DeployPackage(deadline: DateTime.UtcNow.AddMinutes(10));
            var buffer = new byte[256 * 1024];
            long sent = 0;
            var first = true;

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
                    DeployStatusBadge.Text = L.T("Uploading {0}%", pct);
                }
            }

            await call.RequestStream.CompleteAsync();
            DeployStatusBadge.Text = L.T("Installing Silently…");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] Upload complete (100%). Running silent installer on {_agentInfo?.MachineName}…");

            var result = await call.ResponseAsync;
            DeployStatusBadge.Text = result.Success ? $"Installed (Exit {result.ExitCode})" : $"Failed (Exit {result.ExitCode})";
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] Command: {result.CommandLine}");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] Result : {(result.Success ? "SUCCESS" : "FAILED")} (Exit Code {result.ExitCode})");
            if (!string.IsNullOrWhiteSpace(result.Output))
                AppendDeployLog(result.Output);

            if (result.Success)
                await RefreshInventoryCoreAsync();
        }
        catch (Exception ex)
        {
            DeployStatusBadge.Text = L.T("Deploy Failed");
            AppendDeployLog($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
        }
        finally
        {
            DeployRunBtn.IsEnabled = true;
        }
    }

    private async void OnWingetQuickInstallClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string packageId }) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(packageId, @"^[a-zA-Z0-9._\-]+$")) return;
        if (_conn is null && !await ConnectToCurrentFieldsAsync()) return;

        var tempScript = Path.Combine(Path.GetTempPath(), $"winget_{packageId}_{Guid.NewGuid():N}.ps1");
        try
        {
            var scriptBody = $"winget install --id '{packageId}' -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity";
            await File.WriteAllTextAsync(tempScript, scriptBody);
            await DeployLocalFileCoreAsync(tempScript, "AUTO");
        }
        finally
        {
            try { if (File.Exists(tempScript)) File.Delete(tempScript); } catch { }
        }
    }

    private void AppendDeployLog(string line)
    {
        DeployOutputBox.Text += line + "\r\n";
        DeployOutputBox.CaretIndex = DeployOutputBox.Text?.Length ?? 0;
    }
}
