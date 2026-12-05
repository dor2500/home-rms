using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller.Views;

/// <summary>What the Add TV drawer produced: the profile to save and how to pair.</summary>
public sealed record TvAddResult(TvProfile Profile, TvConnectOptions Options, bool IsNew);

/// <summary>
/// "Add a TV" / "Edit TV" drawer: a read-only network scan (SSDP + mDNS), or an address plus a brand
/// ("Detect automatically" probes each brand's ports). Raises <see cref="Submitted"/> or <see cref="Cancelled"/>.
/// </summary>
public partial class TvAddDrawer : UserControl
{
    /// <summary>One scan result row.</summary>
    public sealed record ResultRow(TvDiscoveryResult Result)
    {
        public string Host => Result.Host;
        public string Name => string.IsNullOrWhiteSpace(Result.Name) ? TvBrands.DisplayName(Result.Brand) : Result.Name;
        public string Detail => string.IsNullOrWhiteSpace(Result.Model) ? TvBrands.DisplayName(Result.Brand) : $"{TvBrands.DisplayName(Result.Brand)} · {Result.Model}";
        public string BrandShort => Result.Brand switch
        {
            TvBrand.WebOs => "LG",
            TvBrand.AndroidTv => "ATV",
            TvBrand.Samsung => "SAM",
            _ => TvBrands.ShortName(Result.Brand),
        };
        public Brush BrandBrush => TvVisuals.BrandBrush(Result.Brand);
    }

    private TvProfile? _editing;
    private CancellationTokenSource? _cts;

    public event Action<TvAddResult>? Submitted;
    public event Action? Cancelled;

    /// <summary>Screenshot runs: no network scan, no detection.</summary>
    public bool Offline { get; set; }

    public TvAddDrawer()
    {
        InitializeComponent();
        FillBrands();
        L.LanguageChanged += FillBrands;
        Unloaded += (_, _) => _cts?.Cancel();
    }

    private void FillBrands()
    {
        var selected = BrandCombo.SelectedIndex;
        BrandCombo.Items.Clear();
        BrandCombo.Items.Add(new ComboBoxItem { Content = L.T("Detect automatically"), Tag = null });
        foreach (var b in TvBrands.All)
            BrandCombo.Items.Add(new ComboBoxItem { Content = TvBrands.DisplayName(b), Tag = b, FlowDirection = FlowDirection.LeftToRight });
        BrandCombo.SelectedIndex = selected < 0 ? 0 : selected;
    }

    /// <summary>Resets the drawer for a new TV, or fills it with <paramref name="edit"/>.</summary>
    public void Open(TvProfile? edit = null)
    {
        _cts?.Cancel();
        _editing = edit;
        TitleText.Text = edit is null ? L.T("Add a TV") : L.T("Edit TV");
        SubmitText.Text = edit is null ? L.T("Add & connect") : L.T("Save");
        NameInput.Text = edit?.Name ?? "";
        HostInput.Text = edit?.Host ?? "";
        MacInput.Text = edit?.Mac ?? "";
        SelectBrand(edit?.Brand);
        PinPairingCheck.IsChecked = false;
        ErrorText.Visibility = Visibility.Collapsed;
        SetBusy(false);
        ScanBusy.Visibility = Visibility.Collapsed;
        ResultsList.ItemsSource = null;
        ResultsList.Visibility = Visibility.Collapsed;
        ScanStatusText.Text = L.T("Turn the TV on, then scan. Pick a result to fill in the form.");
        SecretNoteText.Text = TvSecretProtector.Encrypts
            ? L.T("The key the TV hands out when you pair is stored encrypted for your Windows account (DPAPI), never as plain text.")
            : L.T("The key the TV hands out when you pair is stored in a file only your account can read.");
        Dispatcher.BeginInvoke(() => (edit is null ? HostInput : NameInput).Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Screenshot runs: sample scan results (nothing is sent on the network).</summary>
    public void ShowSampleResults(IReadOnlyList<TvDiscoveryResult> results)
    {
        ResultsList.ItemsSource = results.Select(r => new ResultRow(r)).ToList();
        ResultsList.Visibility = Visibility.Visible;
        ScanStatusText.Text = L.T("Found {0} TVs. Pick one to fill in the form.", results.Count);
    }

    private void SelectBrand(TvBrand? brand)
    {
        foreach (ComboBoxItem item in BrandCombo.Items)
            if (Equals(item.Tag, brand)) { BrandCombo.SelectedItem = item; return; }
        BrandCombo.SelectedIndex = 0;
    }

    private TvBrand? SelectedBrand => (BrandCombo.SelectedItem as ComboBoxItem)?.Tag as TvBrand?;

    private void OnBrandChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BrandHint is null) return;
        var brand = SelectedBrand;
        PinPairingCheck.Visibility = brand is null or TvBrand.WebOs ? Visibility.Visible : Visibility.Collapsed;
        BrandHint.Text = brand switch
        {
            null => L.T("Home RMS tries each brand's ports and picks the one that answers."),
            TvBrand.WebOs => L.T("Pairing: accept the request on the TV (or type the PIN it shows). Ports {0}.", TvBrands.Ports(TvBrand.WebOs)),
            TvBrand.AndroidTv => L.T("Pairing: type the 6-character code the TV shows. Ports {0}.", TvBrands.Ports(TvBrand.AndroidTv)),
            TvBrand.Samsung => L.T("Pairing: choose Allow on the TV. Ports {0}.", TvBrands.Ports(TvBrand.Samsung)),
            TvBrand.Roku => L.T("No pairing. Turn on Settings › System › Advanced system settings › Control by mobile apps. Port {0}.", TvBrands.Ports(TvBrand.Roku)),
            TvBrand.Sony => L.T("Pairing: a pre-shared key set in the TV's IP control settings. Port {0}.", TvBrands.Ports(TvBrand.Sony)),
            _ => L.T("Pairing: type the PIN the TV shows. Ports {0}.", TvBrands.Ports(TvBrand.Vizio)),
        };
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        if (Offline) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ScanBtn.IsEnabled = false;
        ScanBusy.Visibility = Visibility.Visible;
        ScanStatusText.Text = L.T("Looking for TVs (a few seconds)…");
        try
        {
            var found = await TvDiscovery.DiscoverAsync(TimeSpan.FromSeconds(4), describe: true, cts.Token);
            if (cts.IsCancellationRequested) return;
            ResultsList.ItemsSource = found.Select(r => new ResultRow(r)).ToList();
            ResultsList.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ScanStatusText.Text = found.Count == 0
                ? L.T("No TVs answered. Check that the TV is on and on this network, or type its IP address below.")
                : L.T("Found {0} TVs. Pick one to fill in the form.", found.Count);
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            ScanStatusText.Text = L.T("The scan failed: {0}", ex.Message);
        }
        catch (OperationCanceledException) { }
        finally
        {
            ScanBtn.IsEnabled = true;
            ScanBusy.Visibility = Visibility.Collapsed;
        }
    }

    private void OnResultSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultRow row) return;
        HostInput.Text = row.Host;
        if (string.IsNullOrWhiteSpace(NameInput.Text)) NameInput.Text = row.Name;
        SelectBrand(row.Result.Brand);
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var host = HostInput.Text.Trim();
        if (!IsValidHost(host))
        {
            ShowError(L.T("Type the TV's IP address or host name."));
            HostInput.Focus();
            return;
        }
        var mac = MacInput.Text.Trim();
        if (mac.Length > 0 && mac.Count(Uri.IsHexDigit) != 12)
        {
            ShowError(L.T("A MAC address has 12 hexadecimal digits, e.g. 64:95:6C:12:34:56."));
            MacInput.Focus();
            return;
        }

        var brand = SelectedBrand;
        if (brand is null)
        {
            if (Offline) { ShowError(L.T("Choose the brand.")); return; }
            _cts?.Cancel();
            var cts = new CancellationTokenSource();
            _cts = cts;
            SetBusy(true, L.T("Detecting…"));
            try
            {
                brand = await TvDrivers.DetectAsync(host, null, cts.Token);
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                ShowError(ex is TvException { Code: TvErrorCode.NotDetected }
                    ? L.T("No supported TV answered at {0}. Check that the TV is on, or choose the brand yourself.", host)
                    : TvRemoteView.Describe(ex));
                return;
            }
            finally
            {
                SetBusy(false);
            }
            SelectBrand(brand);
        }

        var isNew = _editing is null;
        var p = _editing ?? new TvProfile();
        var hostChanged = !string.Equals(p.Host, host, StringComparison.OrdinalIgnoreCase) || p.Brand != brand.Value;
        p.Name = NameInput.Text.Trim();
        p.Host = host;
        p.Brand = brand.Value;
        p.Mac = mac;
        if (!isNew && hostChanged) p.SetSecret(null); // a different TV: pair again
        Submitted?.Invoke(new TvAddResult(p, new TvConnectOptions { PinPairing = PinPairingCheck.IsChecked == true }, isNew));
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Cancelled?.Invoke();
    }

    private void SetBusy(bool busy, string? text = null)
    {
        SubmitBtn.IsEnabled = !busy;
        SubmitBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SubmitText.Text = text ?? (_editing is null ? L.T("Add & connect") : L.T("Save"));
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool IsValidHost(string host) =>
        host.Length > 0 && (IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) == UriHostNameType.Dns);
}
