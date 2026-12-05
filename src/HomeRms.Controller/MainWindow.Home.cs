using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Security;

namespace HomeRms.Controller;

/// <summary>
/// Remote-desktop-client shell (v3.0):
/// <list type="bullet">
/// <item><b>Home</b> tab, connect-first: this device (name, controller ID / fingerprint), a large address bar with a
/// split Connect button (full control / view only / file transfer / shell), and Recent sessions / Favourites /
/// address-book tiles with the last received frame as thumbnail (or an OS-coloured placeholder).</item>
/// <item><b>Session</b> tab: the remote desktop page, full-bleed, with a floating toolbar that tucks itself away
/// while the stream runs. The app holds one agent connection (<c>_conn</c>), so there is one session tab; the tab
/// strip is a panel, so more session tabs can be added when the connection layer supports several sessions.</item>
/// <item><b>Manage</b> tab: every management page behind the slim glass rail (hidden on Home and the session tab).</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    /// <summary>One address-book group in the Home sidebar.</summary>
    public sealed record HomeGroup(string Key, string Title, Geometry? Icon, int Count);

    private const int MaxRecentSessions = 12;
    private readonly ObservableCollection<MachineProfile> _homeRecent = new();
    private readonly ObservableCollection<MachineProfile> _homeFavourites = new();
    private readonly ObservableCollection<MachineProfile> _homeBook = new();
    private string _homeGroup = "all";
    private bool _homeGroupsUpdating;
    private bool _railHidden;
    private RadioButton? _lastManageNav;
    private DateTime _lastThumbUtc = DateTime.MinValue;

    /// <summary>Screenshot runs only: a sample session shown in the session tab (no agent connection).</summary>
    private MachineProfile? _demoSession;

    private static string ThumbDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS", "thumbs");

    private void InitializeHome()
    {
        InitializeTvs(); // MainWindow.Tv.cs: saved Smart TVs, the TV session tab and the Add TV drawer
        InitializeDevices(); // MainWindow.Devices.cs: routers, NAS, cameras, smart-home hubs with a web admin page
        InitializeQuickActions(); // MainWindow.Quick.cs: tile quick actions, printer alerts
        HomeRecentList.ItemsSource = _homeRecent;
        HomeFavList.ItemsSource = _homeFavourites;
        HomeBookList.ItemsSource = _homeBook;

        var v = ControllerUpdater.CurrentVersion;
        HomeVersionText.Text = $"v{v.Major}.{v.Minor}.{v.Build}";
        if (IsScreenshotRun)
        {
            // Screenshots never show the real computer name or certificate
            HomeDeviceNameText.Text = "DEMO-CONTROLLER";
            HomeDeviceIdText.Text = "4F2A 9C71 0B";
            HomeFingerprintText.Text = "SHA-256  4F:2A:9C:71:0B:•• redacted ••";
        }
        else
        {
            HomeDeviceNameText.Text = Environment.MachineName;
            try
            {
                var fp = ControllerIdentity.GetSha256Fingerprint(ControllerIdentity.GetOrCreateUniqueControllerCert());
                HomeDeviceIdText.Text = ShortId(fp);
                HomeFingerprintText.Text = "SHA-256  " + fp;
                HomeCopyIdBtn.Tag = fp;
            }
            catch (Exception ex)
            {
                HomeDeviceIdText.Text = "—";
                HomeFingerprintText.Text = L.T("Controller certificate unavailable: {0}", ex.Message);
            }
        }

        foreach (var m in _machines) ApplyHomeFlags(m);
        if (!IsScreenshotRun) LoadCachedThumbnails();

        _machines.CollectionChanged += OnMachinesChangedForHome;
        L.LanguageChanged += RefreshHome;
        L.LanguageChanged += InitStreamPresets; // preset names are built with L.T: rebuild them in the new language
        Closed += (_, _) => { L.LanguageChanged -= RefreshHome; L.LanguageChanged -= InitStreamPresets; };
        InitStreamPresets(); // the language may have changed since the constructor built them

        _toolbarTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _toolbarTimer.Tick += (_, _) => OnToolbarTimerTick();

        RefreshHome();
        UpdateShellMode();
    }

    private static string ShortId(string fingerprint)
    {
        var hex = new string(fingerprint.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length < 10) return hex;
        return $"{hex[..4]} {hex[4..8]} {hex[8..10]}";
    }

    private void OnMachinesChangedForHome(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (MachineProfile m in e.NewItems) ApplyHomeFlags(m);
        RefreshHome();
    }

    private static string HomeKey(MachineProfile m) => StreamPresets.EndpointKey(m.ComputerName, m.Host, m.Port);

    private void ApplyHomeFlags(MachineProfile m) =>
        m.IsFavorite = _ui.FavoriteEndpoints.Contains(HomeKey(m), StringComparer.OrdinalIgnoreCase);

    // ---------------- Lists ----------------
    private void RefreshHome()
    {
        if (HomeRecentList is null) return;

        var byKey = new Dictionary<string, MachineProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _machines) byKey.TryAdd(HomeKey(m), m);
        var recent = _ui.RecentEndpoints.Select(k => byKey.GetValueOrDefault(k)).OfType<MachineProfile>().Distinct().ToList();
        var favourites = _machines.Where(m => m.IsFavorite).ToList();

        IEnumerable<MachineProfile> book = _homeGroup switch
        {
            "fav" => favourites,
            "recent" => recent,
            "online" => _machines.Where(m => m.IsOnline || m.IsConnected),
            "windows" => _machines.Where(m => m.IsWindows && !m.IsLinuxAgent),
            "other" => _machines.Where(m => !m.IsWindows || m.IsLinuxAgent),
            _ => _machines,
        };

        Sync(_homeRecent, recent);
        Sync(_homeFavourites, favourites);
        Sync(_homeBook, book.ToList());

        var all = _homeGroup == "all";
        var tvsOnly = _homeGroup == "tvs";
        var devicesOnly = _homeGroup == "devices";
        HomeRecentSection.Visibility = all && recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeFavSection.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        HomeTvSection.Visibility = all || tvsOnly ? Visibility.Visible : Visibility.Collapsed;
        HomeDeviceSection.Visibility = all || devicesOnly ? Visibility.Visible : Visibility.Collapsed;
        HomeBookSection.Visibility = tvsOnly || devicesOnly ? Visibility.Collapsed : Visibility.Visible;
        HomeTvList.Visibility = _tvs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeTvEmptyText.Visibility = _tvs.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HomeDeviceList.Visibility = _devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeDeviceEmptyText.Visibility = _devices.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HomeFavList.Visibility = favourites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeFavEmptyText.Visibility = favourites.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HomeBookEmptyText.Visibility = _homeBook.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var groups = new List<HomeGroup>
        {
            new("all", L.T("All endpoints"), Geo("GeoFleet"), _machines.Count),
            new("recent", L.T("Recent sessions"), Geo("GeoUpdates"), recent.Count),
            new("fav", L.T("Favourites"), Geo("GeoBolt"), favourites.Count),
            new("online", L.T("Online"), Geo("GeoRadar"), _machines.Count(m => m.IsOnline || m.IsConnected)),
            new("windows", L.T("Windows"), Geo("GeoWindows"), _machines.Count(m => m.IsWindows && !m.IsLinuxAgent)),
            new("other", L.T("Linux & appliances"), Geo("GeoServer"), _machines.Count(m => !m.IsWindows || m.IsLinuxAgent)),
            new("tvs", L.T("Smart TVs"), Geo("GeoTv"), _tvs.Count),
            new("devices", L.T("Smart home & devices"), Geo("GeoSmartHome"), _devices.Count),
        };
        _homeGroupsUpdating = true;
        HomeGroupList.ItemsSource = groups;
        HomeGroupList.SelectedItem = groups.FirstOrDefault(g => g.Key == _homeGroup);
        _homeGroupsUpdating = false;
        HomeBookTitle.Text = groups.FirstOrDefault(g => g.Key == _homeGroup)?.Title ?? L.T("All endpoints");

        var online = _machines.Count(m => m.IsOnline || m.IsConnected);
        HomeSummaryText.Text = tvsOnly
            ? L.T("{0} TVs · double-click a TV to open its remote", _tvs.Count)
            : devicesOnly
            ? L.T("{0} devices · {1} online · double-click a device to open its page", _devices.Count, _devices.Count(d => d.IsOnline))
            : L.T("{0} computers · {1} online · double-click to connect", _machines.Count, online);
    }

    private Geometry? Geo(string key) => TryFindResource(key) as Geometry;

    private static void Sync(ObservableCollection<MachineProfile> target, IList<MachineProfile> items)
    {
        if (target.SequenceEqual(items)) return;
        target.Clear();
        foreach (var m in items) target.Add(m);
    }

    private void OnHomeGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_homeGroupsUpdating || HomeGroupList.SelectedItem is not HomeGroup g || g.Key == _homeGroup) return;
        _homeGroup = g.Key;
        RefreshHome();
    }

    private void OnHomeViewModeChanged(object sender, RoutedEventArgs e)
    {
        if (HomeRecentList is null) return;
        var list = HomeViewListBtn.IsChecked == true;
        var template = (DataTemplate)FindResource(list ? "HomeRowTemplate" : "HomeTileTemplate");
        var panel = (ItemsPanelTemplate)FindResource(list ? "HomeStackPanel" : "HomeWrapPanel");
        foreach (var ic in new[] { HomeRecentList, HomeFavList, HomeBookList })
        {
            ic.ItemTemplate = template;
            ic.ItemsPanel = panel;
        }
    }

    private void RecordRecentSession(MachineProfile m)
    {
        var key = HomeKey(m);
        _ui.RecentEndpoints.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        _ui.RecentEndpoints.Insert(0, key);
        if (_ui.RecentEndpoints.Count > MaxRecentSessions)
            _ui.RecentEndpoints.RemoveRange(MaxRecentSessions, _ui.RecentEndpoints.Count - MaxRecentSessions);
        _ui.Save();
        RefreshHome();
    }

    // ---------------- This device ----------------
    private void OnHomeCopyIdClick(object sender, RoutedEventArgs e)
    {
        if (HomeCopyIdBtn.Tag is not string fp) return;
        try
        {
            Clipboard.SetText(fp);
            StatusText.Text = L.T("Controller fingerprint copied to the clipboard.");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Could not copy: {0}", ex.Message);
        }
    }

    // ---------------- Address bar & split Connect ----------------
    private void OnHomeAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = HomeConnectAsync(null, HomeAddressBox.Text, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? "view" : "control");
    }

    private void OnHomeAddressTextChanged(object sender, TextChangedEventArgs e)
    {
        var match = FindByAddress(HomeAddressBox.Text);
        HomeConnectHint.Text = match is not null
            ? L.T("Saved endpoint: {0} ({1})", match.DisplayTitle, match.Address)
            : L.T("Enter: full control  ·  Shift+Enter: view only  ·  Right-click a computer for more actions");
    }

    private void OnHomeConnectClick(object sender, RoutedEventArgs e) =>
        _ = HomeConnectAsync(null, HomeAddressBox.Text, "control");

    private void OnHomeConnectMenuClick(object sender, RoutedEventArgs e)
    {
        if (HomeConnectMenuBtn.ContextMenu is not { } menu) return;
        menu.PlacementTarget = HomeConnectMenuBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnHomeConnectModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
            _ = HomeConnectAsync(null, HomeAddressBox.Text, mode);
    }

    /// <summary>Saved endpoint for a typed name / computer name / IP / host:port / ID (certificate thumbprint prefix).</summary>
    private MachineProfile? FindByAddress(string? text)
    {
        var q = text?.Trim() ?? "";
        if (q.Length == 0) return null;
        var compact = q.Replace(" ", "").Replace(":", "");
        foreach (var m in _machines)
        {
            if (string.Equals(m.Name, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.DisplayTitle, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Host, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Address, q, StringComparison.OrdinalIgnoreCase) ||
                (m.ComputerName.Length > 0 && string.Equals(m.ComputerName, q, StringComparison.OrdinalIgnoreCase)) ||
                (m.LastKnownIp.Length > 0 && string.Equals(m.LastKnownIp, q, StringComparison.OrdinalIgnoreCase)))
                return m;
        }
        if (compact.Length >= 6 && compact.All(Uri.IsHexDigit))
            return _machines.FirstOrDefault(m => m.AgentCertThumbprint.Replace(":", "").StartsWith(compact, StringComparison.OrdinalIgnoreCase));
        return null;
    }

    /// <summary>
    /// Connects (or reuses the open session) and opens it in the requested mode: "control" (remote desktop with
    /// input), "view" (remote desktop, no input), "files" (file manager) or "shell" (terminal).
    /// </summary>
    private async Task HomeConnectAsync(MachineProfile? m, string? address, string mode)
    {
        m ??= FindByAddress(address);
        if (m is null && FindTv(address) is { } tv)
        {
            await OpenTvAsync(tv); // MainWindow.Tv.cs: a saved Smart TV opens its remote
            return;
        }
        if (m is null && FindDevice(address) is { } device)
        {
            OpenDevice(device); // MainWindow.Devices.cs: a saved router / NAS / hub opens its page
            return;
        }
        if (m is null && TryOfferDeviceForUrl(address)) return; // an http(s):// address: add it as a device
        if (m is null && string.IsNullOrWhiteSpace(address))
        {
            HomeAddressBox.Focus();
            StatusText.Text = L.T("Type a computer name, IP address or ID first.");
            return;
        }

        if (m is not null && (m.IsAppliance || m.IsAgentless))
        {
            // Appliances and agentless PCs have no agent session: open their page instead.
            MachinesList.SelectedItem = m;
            if (m.IsAgentless) { OnLaunchAgentlessRdpClick(this, new RoutedEventArgs()); return; }
            if (mode == "shell" && NavShell.Visibility == Visibility.Visible) NavShell.IsChecked = true;
            else if (NavWebUi.Visibility == Visibility.Visible) NavWebUi.IsChecked = true;
            else NavFleet.IsChecked = true;
            return;
        }

        bool ok;
        if (m is not null)
        {
            ok = (_connectedProfile == m && _conn is not null) || await ConnectToProfileAsync(m);
        }
        else
        {
            var (host, port) = SplitHostPort(address!.Trim());
            if (_conn is not null) Disconnect();
            NameBox.Text = "";
            HostBox.Text = host;
            PortBox.Text = port.ToString();
            ok = await ConnectToCurrentFieldsAsync();
        }
        if (!ok) return;
        await OpenSessionModeAsync(mode);
    }

    private async Task OpenSessionModeAsync(string mode)
    {
        switch (mode)
        {
            case "files":
                NavFiles.IsChecked = true;
                break;
            case "shell":
                NavShell.IsChecked = true;
                ShellInputBox.Focus();
                break;
            default:
                ControlCheck.IsChecked = mode != "view";
                NavDesktop.IsChecked = true;
                if (_streamCts is null) await StartStreamCoreAsync();
                break;
        }
    }

    private static (string Host, int Port) SplitHostPort(string text)
    {
        // host:port (IPv6 literals in brackets: [fe80::1]:7443)
        if (text.StartsWith('[') && text.IndexOf(']') is var close and > 0)
        {
            var h = text[1..close];
            return (h, close + 2 <= text.Length && int.TryParse(text[(close + 2)..], out var p6) ? p6 : 7443);
        }
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out var port))
            return (text[..colon], port);
        return (text, 7443);
    }

    // ---------------- Tiles ----------------
    private static MachineProfile? TileProfile(object sender) => (sender as FrameworkElement)?.DataContext as MachineProfile;

    private void OnHomeTileMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || TileProfile(sender) is not { } m) return;
        e.Handled = true;
        _ = HomeConnectAsync(m, null, "control");
    }

    private void OnHomeTileConnectClick(object sender, RoutedEventArgs e)
    {
        if (TileProfile(sender) is { } m) _ = HomeConnectAsync(m, null, "control");
    }

    private void OnHomeTileFullControlClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) _ = HomeConnectAsync(m, null, "control"); }
    private void OnHomeTileViewOnlyClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) _ = HomeConnectAsync(m, null, "view"); }
    private void OnHomeTileFilesClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) _ = HomeConnectAsync(m, null, "files"); }
    private void OnHomeTileShellClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) _ = HomeConnectAsync(m, null, "shell"); }

    // The endpoint-card handlers take the profile from a Button's Tag: reuse them as they are.
    private void OnHomeTileWakeClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) OnCardWakeClick(new Button { Tag = m }, e); }
    private void OnHomeTileRestartClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) OnCardRestartClick(new Button { Tag = m }, e); }
    private void OnHomeTileEditClick(object sender, RoutedEventArgs e) { if (TileProfile(sender) is { } m) OnCardEditClick(new Button { Tag = m }, e); }

    private void OnHomeTileFavouriteClick(object sender, RoutedEventArgs e)
    {
        if (TileProfile(sender) is not { } m) return;
        var key = HomeKey(m);
        m.IsFavorite = !m.IsFavorite;
        _ui.FavoriteEndpoints.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (m.IsFavorite) _ui.FavoriteEndpoints.Add(key);
        _ui.Save();
        RefreshHome();
    }

    private void OnHomeTileForgetRecentClick(object sender, RoutedEventArgs e)
    {
        if (TileProfile(sender) is not { } m) return;
        var key = HomeKey(m);
        _ui.RecentEndpoints.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        _ui.Save();
        RefreshHome();
    }

    // ---------------- Tabs: Home / Manage / session ----------------
    /// <summary>Rail, panels and tab states for the active page (called after every navigation).</summary>
    private void UpdateShellMode()
    {
        if (NavHome is null || HomePanel is null) return;
        var home = NavHome.IsChecked == true;
        var session = NavDesktop.IsChecked == true;
        var tvSession = NavTv?.IsChecked == true;
        var deviceSession = NavDevice?.IsChecked == true;
        var manage = !home && !session && !tvSession && !deviceSession;
        if (manage) _lastManageNav = RailNavs().FirstOrDefault(r => r.IsChecked == true) ?? _lastManageNav;

        HomePanel.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        ManageTabBtn.IsChecked = manage;

        if (!_isFullScreen)
        {
            RailBorder.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
            if (_railHidden == manage)
            {
                _railHidden = !manage;
                ApplySidebarState(animate: false);
            }
            WorkspaceGrid.Margin = _deviceFullScreen ? new Thickness(0)
                : session || tvSession || deviceSession ? new Thickness(16, 12, 16, 12) : (Thickness)FindResource("PageMargin");
        }

        UpdateSessionTab();
        if (session) { _toolbarActivityUtc = DateTime.UtcNow; ShowSessionToolbar(); _toolbarTimer?.Start(); }
        else _toolbarTimer?.Stop();
        if (home) RefreshHome();
    }

    private IEnumerable<RadioButton> RailNavs() => new[]
    {
        NavOverview, NavFleet, NavInventory, NavShell, NavFiles, NavServices, NavHosts, NavSystem, NavWebUi,
        NavDeploy, NavUpdates, NavScripts, NavAiAgent,
    }.Where(r => r is not null);

    /// <summary>
    /// The Home / session tabs live in the header and the management items in the rail: WPF does not reliably
    /// uncheck a GroupName group across those panels, so the newly checked item unchecks the others itself.
    /// </summary>
    private void EnforceSingleNav(RadioButton? active)
    {
        if (active is null || active.IsChecked != true) return;
        foreach (var r in RailNavs().Append(NavHome).Append(NavDesktop).Append(NavTv).Append(NavDevice))
            if (!ReferenceEquals(r, active) && r.IsChecked == true) r.IsChecked = false;
    }

    private void OnManageTabClick(object sender, RoutedEventArgs e)
    {
        var target = _lastManageNav is { IsVisible: true } || _lastManageNav?.Visibility == Visibility.Visible ? _lastManageNav : NavFleet;
        target!.IsChecked = true;
        UpdateShellMode(); // keeps the toggle checked even when the page was already active
    }

    private void OnSessionManageClick(object sender, RoutedEventArgs e) =>
        (_lastManageNav is { Visibility: Visibility.Visible } && _lastManageNav != NavFleet ? _lastManageNav : NavInventory).IsChecked = true;

    private void OnSessionFilesClick(object sender, RoutedEventArgs e) => NavFiles.IsChecked = true;

    private void OnSessionShellClick(object sender, RoutedEventArgs e)
    {
        NavShell.IsChecked = true;
        ShellInputBox.Focus();
    }

    private void OnSessionClipboardClick(object sender, RoutedEventArgs e)
    {
        if (SessionClipboardBtn.ContextMenu is not { } menu) return;
        menu.PlacementTarget = SessionClipboardBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnSessionTabCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // the close button sits inside the tab: do not select the tab as well
        if (_isFullScreen) SetFullScreen(false);
        if (_demoSession is not null) { _demoSession = null; ScreenImage.Source = null; }
        if (_conn is not null) Disconnect();
        NavHome.IsChecked = true;
        UpdateSessionTab();
    }

    /// <summary>The session tab shows the connected computer; it is hidden when nothing is connected.</summary>
    private void UpdateSessionTab()
    {
        if (NavDesktop is null || NavLabelDesktop is null) return;
        var active = _conn is not null || _demoSession is not null;
        var name = _connectedProfile?.DisplayTitle ?? _agentInfo?.MachineName ?? _demoSession?.DisplayTitle;
        var title = string.IsNullOrWhiteSpace(name) ? L.T("Remote desktop") : name;
        NavLabelDesktop.Text = title;
        SessionToolbarTitle.Text = title;
        NavDesktop.ToolTip = active ? L.T("Remote session: {0}", title) : L.T("Remote desktop");
        NavDesktop.Visibility = active || NavDesktop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SessionTabDot.Fill = active ? Palette.Success : Palette.TextMuted;
    }

    /// <summary>A connection was established (ConnectToCurrentFieldsAsync).</summary>
    private void OnSessionOpened(MachineProfile? profile)
    {
        if (profile is not null) RecordRecentSession(profile);
        UpdateSessionTab();
    }

    /// <summary>Called at the start of <see cref="Disconnect"/>: keep the last frame as the tile thumbnail.</summary>
    private void OnSessionClosing()
    {
        if (_connectedProfile is { } m && _canvas is not null)
        {
            CaptureSessionThumbnail(m);
            SaveThumbnail(m);
        }
    }

    /// <summary>Called at the end of <see cref="Disconnect"/>.</summary>
    private void OnSessionClosed()
    {
        if (NavDesktop.IsChecked == true && _demoSession is null) NavHome.IsChecked = true;
        UpdateSessionTab();
        RefreshHome();
    }

    // ---------------- Thumbnails (last received frame) ----------------
    /// <summary>Called for every painted update: refreshes the tile thumbnail every few seconds.</summary>
    private void MaybeCaptureSessionThumbnail()
    {
        if (_connectedProfile is not { } m || (DateTime.UtcNow - _lastThumbUtc).TotalSeconds < 6) return;
        CaptureSessionThumbnail(m);
    }

    private void CaptureSessionThumbnail(MachineProfile m)
    {
        if (_canvas is null || _canvas.PixelWidth <= 0) return;
        _lastThumbUtc = DateTime.UtcNow;
        try
        {
            var scale = Math.Min(1.0, 400.0 / _canvas.PixelWidth);
            var small = new TransformedBitmap(_canvas, new ScaleTransform(scale, scale));
            var copy = new WriteableBitmap(small);
            copy.Freeze();
            m.Thumbnail = copy;
        }
        catch { /* a thumbnail is cosmetic */ }
    }

    private static string ThumbPath(MachineProfile m)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(HomeKey(m))))[..24];
        return Path.Combine(ThumbDir, hash + ".png");
    }

    private void SaveThumbnail(MachineProfile m)
    {
        if (IsScreenshotRun || m.Thumbnail is not BitmapSource bmp) return;
        try
        {
            Directory.CreateDirectory(ThumbDir);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(ThumbPath(m));
            enc.Save(fs);
        }
        catch { /* cache only */ }
    }

    private void LoadCachedThumbnails()
    {
        foreach (var m in _machines)
        {
            try
            {
                var path = ThumbPath(m);
                if (!File.Exists(path)) continue;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                m.Thumbnail = bmp;
            }
            catch { /* a broken cache file just means a placeholder */ }
        }
    }

    // ---------------- Floating session toolbar (auto-hide) ----------------
    private DispatcherTimer? _toolbarTimer;
    private bool _toolbarShown = true;
    private DateTime _toolbarActivityUtc = DateTime.UtcNow;
    private static readonly TimeSpan ToolbarIdle = TimeSpan.FromSeconds(2.5);

    private bool SessionStreaming => _streamCts is not null || _demoSession is not null;

    private void OnSessionPanelMouseMove(object sender, MouseEventArgs e)
    {
        if (e.GetPosition(DesktopPanel).Y <= 72) { _toolbarActivityUtc = DateTime.UtcNow; ShowSessionToolbar(); }
    }

    private void OnSessionPanelMouseLeave(object sender, MouseEventArgs e) => _toolbarActivityUtc = DateTime.UtcNow;
    private void OnSessionToolbarHandleEnter(object sender, MouseEventArgs e) { _toolbarActivityUtc = DateTime.UtcNow; ShowSessionToolbar(); }
    private void OnSessionToolbarMouseEnter(object sender, MouseEventArgs e) => _toolbarActivityUtc = DateTime.UtcNow;
    private void OnSessionToolbarMouseLeave(object sender, MouseEventArgs e) => _toolbarActivityUtc = DateTime.UtcNow;

    private void OnToolbarTimerTick()
    {
        if (_isFullScreen) return;
        if (!SessionStreaming) { ShowSessionToolbar(); return; }
        if (!_toolbarShown || DesktopToolbarBorder.IsMouseOver || ToolbarMenuOpen()) { if (DesktopToolbarBorder.IsMouseOver) _toolbarActivityUtc = DateTime.UtcNow; return; }
        if (DateTime.UtcNow - _toolbarActivityUtc > ToolbarIdle) HideSessionToolbar();
    }

    private bool ToolbarMenuOpen() =>
        MonitorCombo.IsDropDownOpen || PresetCombo.IsDropDownOpen || UpscaleBox.IsDropDownOpen || ScaleBox.IsDropDownOpen ||
        Keyboard.FocusedElement is MenuItem || Keyboard.FocusedElement is ContextMenu;

    private void ShowSessionToolbar()
    {
        if (_toolbarShown || DesktopToolbarBorder is null) return;
        _toolbarShown = true;
        DesktopToolbarBorder.IsHitTestVisible = true;
        AnimateToolbar(0, 1);
    }

    private void HideSessionToolbar()
    {
        if (!_toolbarShown) return;
        _toolbarShown = false;
        DesktopToolbarBorder.IsHitTestVisible = false;
        AnimateToolbar(-(DesktopToolbarBorder.ActualHeight + 16), 0);
    }

    private void AnimateToolbar(double y, double opacity)
    {
        var handleOpacity = opacity > 0 ? 0 : 1;
        if (!SystemParameters.ClientAreaAnimation)
        {
            SessionToolbarSlide.BeginAnimation(TranslateTransform.YProperty, null);
            DesktopToolbarBorder.BeginAnimation(OpacityProperty, null);
            SessionToolbarHandle.BeginAnimation(OpacityProperty, null);
            SessionToolbarSlide.Y = y;
            DesktopToolbarBorder.Opacity = opacity;
            SessionToolbarHandle.Opacity = handleOpacity;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(opacity > 0 ? 180 : 200);
        SessionToolbarSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, d) { EasingFunction = ease });
        DesktopToolbarBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, d));
        SessionToolbarHandle.BeginAnimation(OpacityProperty, new DoubleAnimation(handleOpacity, d));
    }

    // ---------------- Screenshot runs: sample session (never a real screen) ----------------
    /// <summary>A generic sample desktop picture, so screenshots never contain a real screen.</summary>
    private static BitmapSource RenderSampleDesktop(int width, int height, Color a, Color b)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(a, b, 35);
            dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));
            var glow = new RadialGradientBrush(Color.FromArgb(110, 255, 255, 255), Color.FromArgb(0, 255, 255, 255))
            { Center = new Point(0.75, 0.3), GradientOrigin = new Point(0.75, 0.3), RadiusX = 0.5, RadiusY = 0.6 };
            dc.DrawRectangle(glow, null, new Rect(0, 0, width, height));

            // Two app windows with title bars and content lines
            void Window(Rect r, Color accent)
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)), null, new Rect(r.X + 6, r.Y + 10, r.Width, r.Height), 14, 14);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(240, 248, 250, 252)), null, r, 12, 12);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(255, 226, 232, 240)), null, new Rect(r.X, r.Y, r.Width, 34), 12, 12);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(255, 226, 232, 240)), null, new Rect(r.X, r.Y + 20, r.Width, 14));
                for (var i = 0; i < 3; i++)
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)), null, new Point(r.Right - 20 - i * 18, r.Y + 17), 5, 5);
                dc.DrawRoundedRectangle(new SolidColorBrush(accent), null, new Rect(r.X + 20, r.Y + 54, r.Width * 0.35, 18), 6, 6);
                var line = new SolidColorBrush(Color.FromArgb(255, 203, 213, 225));
                for (var i = 0; i < 6; i++)
                    dc.DrawRoundedRectangle(line, null, new Rect(r.X + 20, r.Y + 92 + i * 26, (r.Width - 40) * (i % 3 == 2 ? 0.6 : 0.92), 10), 5, 5);
            }
            Window(new Rect(width * 0.08, height * 0.12, width * 0.46, height * 0.56), Color.FromRgb(45, 212, 191));
            Window(new Rect(width * 0.44, height * 0.3, width * 0.44, height * 0.5), Color.FromRgb(139, 92, 246));

            // Taskbar
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(215, 15, 23, 42)), null, new Rect(0, height - 48, width, 48));
            for (var i = 0; i < 6; i++)
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 226, 232, 240)), null,
                    new Rect(width / 2.0 - 150 + i * 52, height - 38, 28, 28), 7, 7);
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>Screenshot runs: show a sample session in the session tab (no agent, no real screen).</summary>
    private void ShowDemoSession(MachineProfile m)
    {
        _demoSession = m;
        ScreenImage.Source = RenderSampleDesktop(1920, 1080, Color.FromRgb(30, 58, 138), Color.FromRgb(124, 58, 237));
        DesktopOverlay.Visibility = Visibility.Collapsed;
        StreamStatus.Text = "1920×1080 · 60 fps · 4 ms";
        StreamBtn.Content = L.T("Stop viewing");
        NavDesktop.IsChecked = true;
        UpdateSessionTab();
    }
}
