using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Controller.Views;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

/// <summary>
/// Smart home &amp; network devices: saved devices with a web admin page (router, access point, NAS, camera, printer,
/// smart-home hub, Pi-hole…) in <c>%AppData%\HomeRMS\devices.json</c>, shown as tiles on Home and as an address-book
/// group; the Add device drawer (read-only LAN scan or a typed address); and one device tab hosting
/// <see cref="DeviceSessionView"/> (the device's page in WebView2, or the native Home Assistant dashboard).
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan DeviceCheckInterval = TimeSpan.FromSeconds(60);

    private NetworkDeviceStore _deviceStore = new(NetworkDeviceStore.DefaultPath);
    private readonly ObservableCollection<NetworkDeviceProfile> _devices = new();
    private DispatcherTimer? _deviceCheckTimer;
    private bool _deviceCheckRunning;
    private bool _deviceFullScreen;
    private WindowState _devicePrevWindowState;

    private void InitializeDevices()
    {
        // Screenshot runs use sample devices only, never write the real file, and keep the browser profile in a temp folder.
        if (IsScreenshotRun)
        {
            _deviceStore = new NetworkDeviceStore(NetworkDeviceStore.DefaultPath) { ReadOnly = true };
            DeviceSessionView.UserDataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HomeRMS-shots-webview");
            DeviceSessionView.BrowserArguments = "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows";
        }
        else
        {
            try { foreach (var d in _deviceStore.Load()) _devices.Add(d); }
            catch (Exception ex) { StatusText.Text = L.T("Could not read the device list: {0}", ex.Message); }
        }
        HomeDeviceList.ItemsSource = _devices;
        _devices.CollectionChanged += (_, _) => RefreshHome();

        DeviceView.StatusChanged += (text, _) => StatusText.Text = text;
        DeviceView.CloseRequested += CloseDeviceTab;
        DeviceView.FullScreenRequested += SetDeviceFullScreen;
        DeviceAddView.Submitted += OnDeviceAddSubmitted;
        DeviceAddView.Cancelled += CloseDeviceDrawer;
        L.LanguageChanged += RefreshDeviceLabels;
        Closed += (_, _) =>
        {
            L.LanguageChanged -= RefreshDeviceLabels;
            _deviceCheckTimer?.Stop();
            DeviceView.CloseSession();
        };

        if (!IsScreenshotRun)
        {
            _deviceCheckTimer = new DispatcherTimer { Interval = DeviceCheckInterval };
            _deviceCheckTimer.Tick += (_, _) => { if (NavHome.IsChecked == true) _ = CheckDevicesOnlineAsync(); };
            _deviceCheckTimer.Start();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _ = CheckDevicesOnlineAsync());
        }
    }

    private void SaveDevices()
    {
        try { _deviceStore.Save(_devices); }
        catch (Exception ex) { StatusText.Text = L.T("Could not save the device list: {0}", ex.Message); }
    }

    private void RefreshDeviceLabels()
    {
        foreach (var d in _devices) d.RefreshLocalized();
        UpdateDeviceTab();
    }

    /// <summary>Online dots: a TCP connect to each device's web port (nothing is sent).</summary>
    private async Task CheckDevicesOnlineAsync()
    {
        if (_deviceCheckRunning || _devices.Count == 0) return;
        _deviceCheckRunning = true;
        try
        {
            var checks = _devices.ToList().Select(async d =>
            {
                if (!Uri.TryCreate(d.Url, UriKind.Absolute, out var uri)) return;
                var online = await NetworkDeviceDiscovery.PortOpenAsync(uri.Host.Trim('[', ']'), uri.Port, TimeSpan.FromSeconds(1.5), CancellationToken.None);
                d.IsOnline = online;
            });
            await Task.WhenAll(checks);
            if (NavHome.IsChecked == true) RefreshHome();
        }
        catch { /* best effort */ }
        finally { _deviceCheckRunning = false; }
    }

    /// <summary>Saved device for a typed name, address or URL (Home address bar).</summary>
    private NetworkDeviceProfile? FindDevice(string? text)
    {
        var q = text?.Trim() ?? "";
        if (q.Length == 0) return null;
        var url = NetworkDeviceProfile.NormalizeUrl(q);
        return _devices.FirstOrDefault(d => string.Equals(d.Name, q, StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(d.Host, q, StringComparison.OrdinalIgnoreCase) ||
                                            (url is not null && q.Contains("://", StringComparison.Ordinal) && string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>A typed http(s):// address that is no saved computer, TV or device: offer to add it as a device.</summary>
    private bool TryOfferDeviceForUrl(string? address)
    {
        var q = address?.Trim() ?? "";
        if (!q.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !q.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        OpenDeviceDrawer(null, q);
        return true;
    }

    // ---------------- Session tab ----------------
    private void OpenDevice(NetworkDeviceProfile device, bool? dashboard = null)
    {
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, device);
        NavDevice.Visibility = Visibility.Visible;
        NavDevice.IsChecked = true;
        TargetTitleText.Text = device.DisplayTitle;
        DeviceView.Open(device, SaveDevices, dashboard);
        if (!IsScreenshotRun)
        {
            device.LastOpenedUtc = DateTime.UtcNow;
            SaveDevices();
        }
        UpdateDeviceTab();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DeviceView.Focus());
    }

    private void UpdateDeviceTab()
    {
        if (NavDevice is null) return;
        var device = DeviceView.Profile;
        var title = device?.DisplayTitle ?? L.T("Device");
        NavLabelDevice.Text = title;
        NavDevice.ToolTip = L.T("Device page: {0}", title);
        DeviceTabIcon.Data = device is null ? Geo("GeoSmartHome") : DeviceVisuals.Icon(device.Category);
        NavDevice.Visibility = device is not null || NavDevice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshHome();
    }

    private void OnDeviceTabCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // the close button sits inside the tab
        CloseDeviceTab();
    }

    private void CloseDeviceTab()
    {
        if (_deviceFullScreen) SetDeviceFullScreen(false);
        DeviceView.CloseSession();
        foreach (var d in _devices) d.IsOpen = false;
        if (NavDevice.IsChecked == true) NavHome.IsChecked = true;
        NavDevice.Visibility = Visibility.Collapsed;
        NavLabelDevice.Text = L.T("Device");
        RefreshHome();
    }

    /// <summary>Device full screen: the window's own chrome (tabs, status bar, console) steps aside; the device toolbar stays.</summary>
    private void SetDeviceFullScreen(bool on)
    {
        if (_deviceFullScreen == on) return;
        _deviceFullScreen = on;
        TopBarBorder.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        StatusBarBorder.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        SetConsoleChromeHidden(on); // MainWindow.Shell.cs
        if (on)
        {
            _devicePrevWindowState = WindowState;
            if (!IsScreenshotRun) WindowState = WindowState.Maximized;
        }
        else if (!IsScreenshotRun && WindowState != _devicePrevWindowState)
        {
            WindowState = _devicePrevWindowState;
        }
        if (DeviceView.IsFullScreen != on) DeviceView.SetFullScreen(on);
        UpdateShellMode(); // MainWindow.Home.cs: margins follow the flag
    }

    // ---------------- Tiles ----------------
    private static NetworkDeviceProfile? DeviceTile(object sender) => (sender as FrameworkElement)?.DataContext as NetworkDeviceProfile;

    private void OnDeviceTileMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || DeviceTile(sender) is not { } device) return;
        e.Handled = true;
        OpenDevice(device);
    }

    private void OnDeviceTileOpenClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is { } device) OpenDevice(device);
    }

    private void OnDeviceTileExternalClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is { } device) DeviceSessionView.OpenUrlExternally(device.Url);
    }

    private void OnDeviceTileCopyClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is not { } device) return;
        try
        {
            Clipboard.SetText(device.Url);
            StatusText.Text = L.T("Copied {0}", device.Url);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Could not copy: {0}", ex.Message);
        }
    }

    private async void OnDeviceTileWakeClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is not { } device) return;
        if (!device.CanWake)
        {
            StatusText.Text = L.T("This device's network address (MAC) is not known: add it in Edit device, or scan while the device is on.");
            return;
        }
        try
        {
            await HomeRms.Shared.Network.WakeOnLan.SendAsync(device.Mac);
            StatusText.Text = L.T("Wake-on-LAN sent to {0}", device.DisplayTitle);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Wake-on-LAN failed: {0}", ex.Message);
        }
    }

    private void OnDeviceTileEditClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is { } device) OpenDeviceDrawer(device);
    }

    private void OnDeviceTileForgetClick(object sender, RoutedEventArgs e)
    {
        if (DeviceTile(sender) is not { } device) return;
        var answer = RtlMessageBox.Show(this,
            L.T("Forget {0}? Its trusted certificates, saved tokens and passwords, and custom commands are deleted too. Sign-ins kept by the built-in browser stay until you clear them.", device.DisplayTitle),
            L.T("Forget this device"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        if (ReferenceEquals(DeviceView.Profile, device)) CloseDeviceTab();
        _devices.Remove(device);
        _printerAlerts.Forget(device.Id);
        SaveDevices();
        StatusText.Text = L.T("Forgot {0}", device.DisplayTitle);
    }

    // ---------------- Appliances (Fleet) ----------------
    /// <summary>Web UI page of an appliance endpoint: open its own page in a device tab (saved as a device on first use).</summary>
    private void OnOpenApplianceInDeviceTabClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMachine is not { } m) return;
        var url = NetworkDeviceProfile.NormalizeUrl(string.IsNullOrWhiteSpace(m.WebUrl) ? m.Host : m.WebUrl);
        if (url is null)
        {
            StatusText.Text = L.T("This endpoint has no web address.");
            return;
        }
        var device = _devices.FirstOrDefault(d => string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase));
        if (device is null)
        {
            device = new NetworkDeviceProfile
            {
                Name = m.DisplayTitle,
                Url = url,
                Category = m.Kind switch
                {
                    EndpointKind.HomeAssistant => DeviceCategory.SmartHomeHub,
                    EndpointKind.Nas => DeviceCategory.Nas,
                    EndpointKind.Linux => DeviceCategory.Hypervisor,
                    _ => DeviceCategory.Unknown,
                },
                Product = m.Kind == EndpointKind.HomeAssistant ? "Home Assistant" : "",
            };
            _devices.Add(device);
            SaveDevices();
            StatusText.Text = L.T("{0} was added to Smart home & devices.", device.DisplayTitle);
        }
        OpenDevice(device);
    }

    // ---------------- Add / edit drawer ----------------
    private void OnAddDeviceClick(object sender, RoutedEventArgs e) => OpenDeviceDrawer(null);

    private void OpenDeviceDrawer(NetworkDeviceProfile? edit, string? address = null)
    {
        DeviceView.SetSuspended(true); // the page is a native window: it would cover the drawer
        DeviceAddView.Open(edit, address);
        DeviceAddOverlay.Visibility = Visibility.Visible;
        LocalizationService.TranslateTree(DeviceAddOverlay);
    }

    private void CloseDeviceDrawer()
    {
        DeviceAddOverlay.Visibility = Visibility.Collapsed;
        DeviceView.SetSuspended(false);
    }

    private void OnDeviceAddScrimClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, DeviceAddOverlay)) CloseDeviceDrawer();
    }

    private void OnDeviceAddSubmitted(DeviceAddResult result)
    {
        CloseDeviceDrawer();
        var device = result.Profile;
        if (result.IsNew)
        {
            var same = _devices.FirstOrDefault(d => string.Equals(d.Url, device.Url, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                // Already saved: keep its pinned certificates and token, take the new details.
                if (device.Name.Length > 0) same.Name = device.Name;
                same.Category = device.Category;
                if (device.Brand.Length > 0) same.Brand = device.Brand;
                if (device.Model.Length > 0) same.Model = device.Model;
                if (device.Product.Length > 0) same.Product = device.Product;
                if (device.Mac.Length > 0) same.Mac = device.Mac;
                if (device.HasToken) same.ProtectedToken = device.ProtectedToken;
                if (device.SwitchId.Length > 0) same.SwitchId = device.SwitchId;
                device = same;
            }
            else _devices.Add(device);
        }
        SaveDevices();
        RefreshHome();
        _ = CheckDevicesOnlineAsync();
        if (result.IsNew) OpenDevice(device);
        else if (ReferenceEquals(DeviceView.Profile, device)) UpdateDeviceTab();
    }
}
