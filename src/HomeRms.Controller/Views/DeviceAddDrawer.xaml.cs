using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HomeRms.Controller.Services;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>What the Add device drawer produced: the profile to save, and whether it is new.</summary>
public sealed record DeviceAddResult(NetworkDeviceProfile Profile, bool IsNew);

/// <summary>
/// "Add a device" / "Edit device" drawer: a read-only LAN scan (web ports, SSDP, mDNS) or a typed address that can be
/// identified from its landing page, plus name, category (which sets the icon), maker, model and MAC.
/// Raises <see cref="Submitted"/> or <see cref="Cancelled"/>.
/// </summary>
public partial class DeviceAddDrawer : UserControl
{
    /// <summary>One scan result row.</summary>
    public sealed record ResultRow(DiscoveredDevice Device)
    {
        public string Host => Device.Host;
        public string Name => Device.Classification.Name is { Length: > 0 } n ? n : DeviceCategories.DisplayName(Device.Category);
        public string Detail
        {
            get
            {
                var c = Device.Classification;
                var parts = new List<string> { DeviceCategories.DisplayName(c.Category) };
                var maker = c.Model is { Length: > 0 } m ? (c.Brand is { Length: > 0 } b && !m.StartsWith(b, StringComparison.OrdinalIgnoreCase) ? $"{b} {m}" : m)
                    : c.Product ?? c.Brand ?? Device.Evidence.Vendor;
                if (maker is { Length: > 0 } && !string.Equals(maker, Name, StringComparison.OrdinalIgnoreCase))
                    parts.Add("\u2066" + maker + "\u2069"); // left-to-right isolate: "DS923+" stays intact in Hebrew
                return string.Join(" · ", parts);
            }
        }
        public Brush Brush => DeviceVisuals.CategoryBrush(Device.Category);
        public Geometry? Icon => DeviceVisuals.Icon(Device.Category);
        public Visibility GatewayVisibility => Device.IsGateway ? Visibility.Visible : Visibility.Collapsed;
        public string GatewayLabel => L.T("Gateway");
    }

    private NetworkDeviceProfile? _editing;
    private DiscoveredDevice? _picked;
    private CancellationTokenSource? _cts;

    public event Action<DeviceAddResult>? Submitted;
    public event Action? Cancelled;

    /// <summary>Screenshot runs: no network scan, no identification.</summary>
    public bool Offline { get; set; }

    public DeviceAddDrawer()
    {
        InitializeComponent();
        FillCategories();
        L.LanguageChanged += FillCategories;
        Unloaded += (_, _) => _cts?.Cancel();
    }

    private void FillCategories()
    {
        var selected = CategoryCombo.SelectedItem is ComboBoxItem { Tag: DeviceCategory c } ? c : DeviceCategory.Unknown;
        CategoryCombo.Items.Clear();
        foreach (var cat in DeviceCategories.All)
        {
            var icon = new System.Windows.Shapes.Path
            {
                Data = DeviceVisuals.Icon(cat), Stretch = Stretch.Uniform, Width = 14, Height = 14, StrokeThickness = 1.7, Margin = new Thickness(0, 0, 10, 0),
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            };
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextSecondaryBrush");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = DeviceCategories.DisplayName(cat), VerticalAlignment = VerticalAlignment.Center });
            CategoryCombo.Items.Add(new ComboBoxItem { Content = row, Tag = cat });
        }
        SelectCategory(selected);
    }

    private void SelectCategory(DeviceCategory category)
    {
        foreach (ComboBoxItem item in CategoryCombo.Items)
            if (item.Tag is DeviceCategory c && c == category) { CategoryCombo.SelectedItem = item; return; }
    }

    private DeviceCategory SelectedCategory => CategoryCombo.SelectedItem is ComboBoxItem { Tag: DeviceCategory c } ? c : DeviceCategory.Unknown;

    /// <summary>Resets the drawer for a new device (optionally pre-filled with an address), or fills it with <paramref name="edit"/>.</summary>
    public void Open(NetworkDeviceProfile? edit = null, string? address = null)
    {
        _cts?.Cancel();
        _editing = edit;
        _picked = null;
        TitleText.Text = edit is null ? L.T("Add a device") : L.T("Edit device");
        SubmitText.Text = edit is null ? L.T("Add & open") : L.T("Save");
        UrlInput.Text = edit?.Url ?? address ?? "";
        NameInput.Text = edit?.Name ?? "";
        BrandInput.Text = edit?.Brand ?? "";
        ModelInput.Text = edit?.Model ?? "";
        MacInput.Text = edit?.Mac ?? "";
        TokenInput.Clear();
        RemoveTokenCheck.IsChecked = false;
        RemoveTokenCheck.Visibility = edit?.HasToken == true ? Visibility.Visible : Visibility.Collapsed;
        TokenHint.Text = edit?.HasToken == true
            ? L.T("A token is saved (encrypted). Type a new one to replace it.")
            : L.T("Home Assistant: a long-lived access token. Pi-hole: the web or app password. Proxmox: USER@REALM!TOKENID=SECRET.");
        SwitchInput.Text = edit?.SwitchId ?? "";
        SelectCategory(edit?.Category ?? DeviceCategory.Unknown);
        ErrorText.Visibility = Visibility.Collapsed;
        SetBusy(false);
        ScanBusy.Visibility = Visibility.Collapsed;
        ResultsList.ItemsSource = null;
        ResultsList.Visibility = Visibility.Collapsed;
        ScanStatusText.Text = L.T("Finds devices with a web admin page. Pick a result to fill in the form.");
        IdentifyHint.Text = L.T("Without http:// or a port, Home RMS tries the usual web ports.");
        Dispatcher.BeginInvoke(() => (edit is null ? UrlInput : NameInput).Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Screenshot runs: sample scan results (nothing is sent on the network).</summary>
    public void ShowSampleResults(IReadOnlyList<DiscoveredDevice> results, int pick = -1)
    {
        ResultsList.ItemsSource = results.Select(r => new ResultRow(r)).ToList();
        ResultsList.Visibility = Visibility.Visible;
        ScanStatusText.Text = L.T("Found {0} devices. Pick one to fill in the form.", results.Count);
        if (pick >= 0) ResultsList.SelectedIndex = pick;
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        if (Offline) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ScanBtn.IsEnabled = false;
        ScanBusy.Visibility = Visibility.Visible;
        ScanBusy.IsIndeterminate = true;
        ScanStatusText.Text = L.T("Scanning this network for web admin pages…");
        var progress = new Progress<DiscoveryProgress>(p =>
        {
            if (cts.IsCancellationRequested) return;
            ScanBusy.IsIndeterminate = false;
            ScanBusy.Value = p.Total == 0 ? 0 : p.Stage == "ports" ? 0.8 * p.Done / p.Total : 0.8 + 0.2 * p.Done / p.Total;
            ScanStatusText.Text = p.Stage == "ports"
                ? L.T("Probing web ports: {0} of {1} · {2} hosts answered", p.Done, p.Total, p.Found)
                : L.T("Identifying devices: {0} of {1}", p.Done, p.Total);
        });
        try
        {
            var subnets = EndpointLocator.GetLocalSubnets();
            var found = await Task.Run(() => NetworkDeviceDiscovery.DiscoverAsync(new DiscoveryOptions { MacResolver = ip => ArpLookup.TryGetMac(ip, subnets) }, progress, cts.Token));
            if (cts.IsCancellationRequested) return;
            ResultsList.ItemsSource = found.Select(r => new ResultRow(r)).ToList();
            ResultsList.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ScanStatusText.Text = found.Count == 0
                ? L.T("No device with a web page answered. Type its address below instead.")
                : L.T("Found {0} devices. Pick one to fill in the form.", found.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            ScanStatusText.Text = L.T("The scan failed: {0}", ex.Message);
        }
        finally
        {
            ScanBtn.IsEnabled = true;
            ScanBusy.Visibility = Visibility.Collapsed;
        }
    }

    private void OnResultSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultRow row) return;
        Fill(row.Device, overwriteName: true);
    }

    private void Fill(DiscoveredDevice d, bool overwriteName)
    {
        _picked = d;
        var c = d.Classification;
        UrlInput.Text = d.Url ?? WebPorts.BuildUrl(d.Host, 80, false);
        if (overwriteName || string.IsNullOrWhiteSpace(NameInput.Text)) NameInput.Text = c.Name ?? "";
        SelectCategory(c.Category);
        BrandInput.Text = c.Brand ?? d.Evidence.Vendor ?? "";
        ModelInput.Text = c.Model ?? c.Product ?? "";
        if (d.Evidence.Mac is { } mac) MacInput.Text = mac;
    }

    private async void OnIdentifyClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        if (NetworkDeviceProfile.NormalizeUrl(UrlInput.Text) is null)
        {
            ShowError(L.T("Type the device's address, for example 192.168.1.1 or https://nas.local:5001."));
            UrlInput.Focus();
            return;
        }
        if (Offline) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        IdentifyBtn.IsEnabled = false;
        IdentifyText.Text = L.T("Identifying…");
        try
        {
            var subnets = EndpointLocator.GetLocalSubnets();
            var text = UrlInput.Text;
            var d = await Task.Run(() => NetworkDeviceDiscovery.IdentifyAsync(text, new DiscoveryOptions { MacResolver = ip => ArpLookup.TryGetMac(ip, subnets) }, cts.Token));
            if (cts.IsCancellationRequested) return;
            if (d is null)
            {
                IdentifyHint.Text = L.T("No web page answered at that address. Check that the device is on, or save it anyway.");
                return;
            }
            Fill(d, overwriteName: false);
            IdentifyHint.Text = L.T("Identified as {0}.", DeviceCategories.DisplayName(d.Category));
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            IdentifyHint.Text = L.T("Could not identify the device: {0}", ex.Message);
        }
        finally
        {
            IdentifyBtn.IsEnabled = true;
            IdentifyText.Text = L.T("Identify");
        }
    }

    private void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var url = NetworkDeviceProfile.NormalizeUrl(UrlInput.Text);
        if (url is null)
        {
            ShowError(L.T("Type the device's address, for example 192.168.1.1 or https://nas.local:5001."));
            UrlInput.Focus();
            return;
        }
        var mac = MacInput.Text.Trim();
        if (mac.Length > 0 && OuiTable.NormalizeMac(mac) is null)
        {
            ShowError(L.T("A MAC address has 12 hexadecimal digits, e.g. 64:95:6C:12:34:56."));
            MacInput.Focus();
            return;
        }

        var isNew = _editing is null;
        var p = _editing ?? (_picked is not null ? NetworkDeviceProfile.FromDiscovery(_picked) : new NetworkDeviceProfile());
        var hostChanged = !isNew && !string.Equals(new Uri(p.Url).Host, new Uri(url).Host, StringComparison.OrdinalIgnoreCase);
        p.Url = url;
        p.Name = NameInput.Text.Trim();
        p.Category = SelectedCategory;
        p.Brand = BrandInput.Text.Trim();
        p.Model = ModelInput.Text.Trim();
        p.Mac = mac.Length > 0 ? OuiTable.NormalizeMac(mac)! : "";
        p.SwitchId = SwitchInput.Text.Trim();
        if (_picked is not null && string.Equals(_picked.Host, p.Host, StringComparison.OrdinalIgnoreCase))
        {
            if (p.Product.Length == 0) p.Product = _picked.Classification.Product ?? "";
            p.IsGateway = _picked.IsGateway;
            if (p.Vendor.Length == 0) p.Vendor = _picked.Evidence.Vendor ?? "";
        }
        if (hostChanged)
        {
            // Another device: its certificates and Home Assistant token do not carry over
            p.PinnedCertificates = [];
            p.SetToken(null);
        }
        if (TokenInput.Password.Trim().Length > 0) p.SetToken(TokenInput.Password.Trim());
        else if (RemoveTokenCheck.IsChecked == true) p.SetToken(null);
        TokenInput.Clear();
        Submitted?.Invoke(new DeviceAddResult(p, isNew));
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Cancelled?.Invoke();
    }

    private void SetBusy(bool busy)
    {
        SubmitBtn.IsEnabled = !busy;
        SubmitBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
