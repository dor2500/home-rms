using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Network;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller.Views;

/// <summary>
/// One Smart-TV session: connects (pairing when needed) through an <see cref="ITvDriver"/>, shows the TV picture
/// when the platform can share it (LG webOS: screenshots in a loop, plus a pointer-lock style mouse mode), and a
/// glass remote whose keys follow the driver's <see cref="ITvDriver.Buttons"/> and <see cref="ITvDriver.Capabilities"/>.
/// </summary>
public partial class TvRemoteView : UserControl
{
    /// <summary>One app in the apps strip (icon when the TV offers one, otherwise a tinted monogram).</summary>
    public sealed class AppItem : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        private bool _running;

        public AppItem(TvApp app)
        {
            App = app;
            Tint = TvVisuals.AppTint(app.Title);
            Monogram = TvVisuals.Monogram(app.Title);
        }

        public TvApp App { get; }
        public string Id => App.Id;
        public string Title => App.Title;
        public Brush Tint { get; init; }
        public string Monogram { get; }
        public ImageSource? Icon { get => _icon; set { _icon = value; Changed(); Changed(nameof(IconVisibility)); } }
        public Visibility IconVisibility => _icon is null ? Visibility.Collapsed : Visibility.Visible;
        public bool Running { get => _running; set { if (_running == value) return; _running = value; Changed(); Changed(nameof(RunningVisibility)); } }
        public Visibility RunningVisibility => _running ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>The pointer estimate lives in a 1920×1080 space (webOS moves its cursor in UI pixels).</summary>
    private const double PointerSpaceW = 1920, PointerSpaceH = 1080;

    private readonly ObservableCollection<AppItem> _apps = new();
    private ITvDriver? _driver;
    private TvProfile? _profile;
    private Action? _save;
    private TvConnectOptions? _connectOptions;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _liveCts;
    private TvPairingKind? _pairingKind;
    private bool _muted;
    private bool _updatingVolume;
    private bool _updatingInputs;
    private bool _demo;
    private DispatcherTimer? _volumeDebounce;

    // Pointer mode (LG): captured mouse, hidden cursor, relative moves batched every 16 ms.
    private bool _pointerActive;
    private Point _pointerCentre;
    private double _pendingDx, _pendingDy;
    private int _pendingScroll;
    private bool _recentring;
    private Point _pointerEstimate;
    private readonly DispatcherTimer _pointerTimer;
    private bool _pointerSending;

    /// <summary>Status line text and tone for the window's status bar.</summary>
    public event Action<string, PaletteTone>? StatusChanged;

    /// <summary>The user closed the session (Disconnect / Cancel).</summary>
    public event Action? SessionClosedByUser;

    /// <summary>Connection state changed (connected or not), for the session tab and the Home tiles.</summary>
    public event Action<bool>? ConnectionChanged;

    public TvRemoteView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _apps;
        _pointerTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _pointerTimer.Tick += (_, _) => _ = FlushPointerAsync();
        StageGrid.MouseMove += OnStageMouseMove;
        StageGrid.PreviewMouseDown += OnStagePreviewMouseDown;
        StageGrid.PreviewMouseWheel += OnStageMouseWheel;
        StageGrid.LostMouseCapture += (_, _) => { if (_pointerActive && !_recentring) SetPointerMode(false); };
        SizeChanged += (_, _) => UpdatePointerGlyph();
        Unloaded += (_, _) => SetPointerMode(false);
    }

    /// <summary>The TV this session belongs to (null before the first <see cref="OpenAsync"/>).</summary>
    public TvProfile? Profile => _profile;

    public bool IsConnected => _driver?.IsConnected == true || _demo;

    /// <summary>The live connection to <paramref name="tv"/>, if this session holds one (quick actions reuse it).</summary>
    public ITvDriver? DriverFor(TvProfile tv) => ReferenceEquals(_profile, tv) && _driver?.IsConnected == true ? _driver : null;

    // ======================================================================================================
    // Session
    // ======================================================================================================

    /// <summary>
    /// Opens a session to <paramref name="profile"/>: closes the previous one, connects (the pairing card shows
    /// what to do on the TV), stores a new secret through <paramref name="save"/>, then loads apps and inputs.
    /// </summary>
    public async Task OpenAsync(TvProfile profile, Action save, TvConnectOptions? options = null)
    {
        await CloseAsync(byUser: false);
        _demo = false;
        _profile = profile;
        _save = save;
        _connectOptions = options;
        ApplyProfile(profile);
        ApplyCapabilities(DefaultCapabilities(profile.Brand), null);
        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_profile is not { } p) return;
        if (_driver is not null) await DisposeDriverAsync();

        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        ShowBusy(L.T("Connecting to {0}…", p.DisplayTitle), TvBrands.DisplayName(p.Brand) + " · " + p.Host, actions: false);
        SetState(L.T("Connecting…"), PaletteTone.Warning);
        Report(L.T("Connecting to {0} ({1})…", p.DisplayTitle, p.Host), PaletteTone.Info);

        ITvDriver driver;
        try
        {
            driver = TvDrivers.Create(p.Brand, p.Host, p.GetSecret());
        }
        catch (Exception ex)
        {
            ShowFailure(ex);
            return;
        }
        _driver = driver;
        driver.PairingRequested += kind => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_driver, driver)) ShowPairing(kind); });
        driver.CredentialsChanged += secret => Dispatcher.BeginInvoke(() => StoreSecret(secret));
        driver.StateChanged += state => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_driver, driver)) ApplyState(state); });
        driver.Closed += byUser => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_driver, driver)) OnDriverClosed(byUser); });

        try
        {
            var secret = await driver.ConnectAsync(_connectOptions, cts.Token);
            if (!ReferenceEquals(_driver, driver)) return;
            if (secret is not null) StoreSecret(secret);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_driver, driver)) return;
            HidePairing();
            if (cts.IsCancellationRequested) return;
            ShowFailure(ex);
            await DisposeDriverAsync();
            return;
        }

        HidePairing();
        HideBusy();
        p.IsConnected = true;
        p.LastConnectedUtc = DateTime.UtcNow;
        _save?.Invoke();
        ApplyCapabilities(driver.Capabilities, driver.Buttons);
        SetState(L.T("Connected"), PaletteTone.Success);
        Report(L.T("Connected to {0}", p.DisplayTitle), PaletteTone.Success);
        ConnectionChanged?.Invoke(true);
        Focus();

        try { driver.WatchState(); } catch { /* live state is a bonus */ }
        _ = LoadInfoAsync(driver, cts.Token);
        _ = LoadAppsAsync(driver, cts.Token);
        _ = LoadInputsAsync(driver, cts.Token);
        if (driver.Capabilities.HasFlag(TvCapabilities.Capture)) StartLive();
    }

    /// <summary>Ends the session. <paramref name="byUser"/>: the user asked (no "connection lost" card).</summary>
    public async Task CloseAsync(bool byUser = true)
    {
        SetPointerMode(false);
        StopLive();
        _sessionCts?.Cancel();
        _sessionCts = null;
        await DisposeDriverAsync();
        if (_profile is { } p) p.IsConnected = false;
        HidePairing();
        HideBusy();
        _apps.Clear();
        TvScreenImage.Source = null;
        VolumeValueText.Text = "—";
        if (_profile is not null)
        {
            SetState(L.T("Not connected"), PaletteTone.Neutral);
            ConnectionChanged?.Invoke(false);
            if (byUser) Report(L.T("Disconnected from {0}", _profile.DisplayTitle), PaletteTone.Neutral);
        }
        _demo = false;
    }

    private async Task DisposeDriverAsync()
    {
        var d = _driver;
        _driver = null;
        if (d is null) return;
        try { await d.DisposeAsync(); } catch { /* already gone */ }
    }

    private void OnDriverClosed(bool byUser)
    {
        if (byUser || _profile is not { } p) return;
        SetPointerMode(false);
        StopLive();
        p.IsConnected = false;
        ConnectionChanged?.Invoke(false);
        SetState(L.T("Disconnected"), PaletteTone.Danger);
        ShowBusy(L.T("The connection to the TV was lost"), L.T("The TV may have been turned off or left the network."), actions: true);
        Report(L.T("Lost the connection to {0}", p.DisplayTitle), PaletteTone.Danger);
        _ = DisposeDriverAsync();
    }

    private void StoreSecret(string secret)
    {
        if (_profile is null || _demo) return;
        _profile.SetSecret(secret);
        _save?.Invoke();
    }

    private async Task LoadInfoAsync(ITvDriver driver, CancellationToken ct)
    {
        try
        {
            var info = await driver.GetInfoAsync(ct);
            if (_profile is not { } p || !ReferenceEquals(_driver, driver)) return;
            var changed = false;
            if (!string.IsNullOrWhiteSpace(info.Model) && p.Model != info.Model) { p.Model = info.Model!; changed = true; }
            if (!string.IsNullOrWhiteSpace(info.Mac) && p.Mac.Length == 0) { p.Mac = info.Mac!; changed = true; }
            if (!string.IsNullOrWhiteSpace(info.WifiMac) && p.WifiMac.Length == 0) { p.WifiMac = info.WifiMac!; changed = true; }
            if (changed) { _save?.Invoke(); ApplyProfile(p); }
        }
        catch
        {
            // Model and MAC addresses are optional extras.
        }
    }

    private async Task LoadAppsAsync(ITvDriver driver, CancellationToken ct)
    {
        if (!driver.Capabilities.HasFlag(TvCapabilities.Apps) && !driver.Capabilities.HasFlag(TvCapabilities.AppsCommon)) return;
        try
        {
            var apps = await driver.ListAppsAsync(ct);
            if (!ReferenceEquals(_driver, driver)) return;
            _apps.Clear();
            foreach (var a in apps) _apps.Add(new AppItem(a));
            AppsSection.Visibility = _apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateBottomPanel();

            // Icons: a few at a time, decoded off the UI thread.
            using var gate = new SemaphoreSlim(4);
            var tasks = _apps.ToList().Select(async item =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var bytes = await driver.GetAppIconAsync(item.App, ct);
                    var img = await Task.Run(() => TvVisuals.Decode(bytes, 128), ct);
                    if (img is not null) item.Icon = img;
                }
                catch { /* monogram stays */ }
                finally { gate.Release(); }
            });
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(L.T("Could not list the TV's apps: {0}", Describe(ex)), PaletteTone.Warning);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadInputsAsync(ITvDriver driver, CancellationToken ct)
    {
        if (!driver.Capabilities.HasFlag(TvCapabilities.Inputs)) return;
        try
        {
            var inputs = await driver.ListInputsAsync(ct);
            if (!ReferenceEquals(_driver, driver)) return;
            SetInputs(inputs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(L.T("Could not list the TV's inputs: {0}", Describe(ex)), PaletteTone.Warning);
        }
        catch (OperationCanceledException) { }
    }

    private void SetInputs(IReadOnlyList<TvInput> inputs)
    {
        _updatingInputs = true;
        var items = new List<TvInput> { new("", L.T("Inputs")) };
        items.AddRange(inputs);
        InputsCombo.ItemsSource = items;
        InputsCombo.SelectedIndex = 0;
        _updatingInputs = false;
        InputsSection.Visibility = inputs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateBottomPanel();
    }

    private void ApplyState(TvState state)
    {
        if (state.Volume is { } v)
        {
            VolumeValueText.Text = v.ToString();
            _updatingVolume = true;
            VolumeSlider.Value = v;
            _updatingVolume = false;
        }
        if (state.Muted is { } m)
        {
            _muted = m;
            MuteIcon.Data = (Geometry)FindResource(m ? "GeoMute" : "GeoVolume");
            MuteBtn.Background = m ? Palette.WarningSoft : (Brush)FindResource("GlassStrongBrush");
        }
        if (state.AppId is { } app)
            foreach (var a in _apps) a.Running = string.Equals(a.Id, app, StringComparison.OrdinalIgnoreCase);
    }

    // ======================================================================================================
    // Profile, capabilities, overlays
    // ======================================================================================================

    private void ApplyProfile(TvProfile p)
    {
        var brush = TvVisuals.BrandBrush(p.Brand);
        BrandTile.Background = brush;
        PlaceholderTv.Background = brush;
        TitleText.Text = p.DisplayTitle;
        SubtitleText.Text = string.Join("  ·  ", new[] { TvBrands.DisplayName(p.Brand), p.Host, p.Model }.Where(s => !string.IsNullOrWhiteSpace(s)));
        PlaceholderBrandText.Text = TvBrands.ShortName(p.Brand);
        BrandFooter.Text = TvBrands.DisplayName(p.Brand);
        BusyWakeBtn.Visibility = p.CanWake ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>What the brand can do before the TV answered (refined from the driver once connected).</summary>
    private static TvCapabilities DefaultCapabilities(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.VolumeSet |
                         TvCapabilities.Mute | TvCapabilities.ScreenOff | TvCapabilities.PowerOff | TvCapabilities.Pointer | TvCapabilities.Capture,
        TvBrand.AndroidTv => TvCapabilities.Apps | TvCapabilities.AppsCommon | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.PowerOff,
        TvBrand.Samsung => TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.PowerOff,
        TvBrand.Roku => TvCapabilities.Apps | TvCapabilities.Text | TvCapabilities.TextDelete,
        TvBrand.Sony => TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.VolumeSet | TvCapabilities.Mute |
                        TvCapabilities.ScreenOff | TvCapabilities.PowerOff,
        _ => TvCapabilities.Inputs | TvCapabilities.VolumeSet | TvCapabilities.PowerOff,
    };

    /// <summary>Hides what this TV cannot do: toolbar toggles, the bottom panel sections and remote keys.</summary>
    private void ApplyCapabilities(TvCapabilities caps, IReadOnlyList<string>? buttons)
    {
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        bool Has(TvCapabilities c) => caps.HasFlag(c);

        LiveToggle.Visibility = V(Has(TvCapabilities.Capture));
        RateCombo.Visibility = V(Has(TvCapabilities.Capture));
        PointerToggle.Visibility = V(Has(TvCapabilities.Pointer));
        ScreenOffToggle.Visibility = V(Has(TvCapabilities.ScreenOff));
        PlaceholderLiveBtn.Visibility = V(Has(TvCapabilities.Capture));
        PlaceholderText.Text = Has(TvCapabilities.Capture)
            ? L.T("The picture is off. Use the remote, or the keyboard: arrows, Enter, Backspace or Esc (Back), + and − (volume), M (mute), H (Home).")
            : L.T("This TV cannot share its picture. Use the remote, or the keyboard: arrows, Enter, Backspace or Esc (Back), + and − (volume), M (mute), H (Home).");

        AppsSection.Visibility = V((Has(TvCapabilities.Apps) || Has(TvCapabilities.AppsCommon)) && (_apps.Count > 0 || _demo));
        AppsHint.Visibility = V(Has(TvCapabilities.AppsCommon));
        InputsSection.Visibility = V(Has(TvCapabilities.Inputs) && InputsCombo.Items.Count > 1);
        TextSection.Visibility = V(Has(TvCapabilities.Text));
        DeleteCharBtn.Visibility = V(Has(TvCapabilities.TextDelete));
        UpdateBottomPanel();

        var keys = buttons is null ? null : new HashSet<string>(buttons, StringComparer.OrdinalIgnoreCase);
        bool Key(string b) => keys is null || keys.Contains(b);
        foreach (var b in FindKeys(RemoteBody))
        {
            if (b.Tag is not string tag) continue;
            var show = Key(tag);
            if (b.Parent is StackPanel { Name.Length: > 0 } sp && sp.Name.EndsWith("KeyPanel", StringComparison.Ordinal)) sp.Visibility = V(show);
            else b.Visibility = V(show);
        }
        NumpadTogglePanel.Visibility = V(TvButtons.Digits.All(Key));
        if (NumpadTogglePanel.Visibility != Visibility.Visible) { NumpadToggle.IsChecked = false; NumpadGrid.Visibility = Visibility.Collapsed; }
        VolumeRocker.Visibility = V(Key(TvButtons.VolumeUp) || Key(TvButtons.VolumeDown));
        ChannelRocker.Visibility = V(Key(TvButtons.ChannelUp) || Key(TvButtons.ChannelDown));
        MediaRow.Visibility = V(new[] { TvButtons.Play, TvButtons.Pause, TvButtons.Stop, TvButtons.Rewind, TvButtons.FastForward }.Any(Key));
        ColorRow.Visibility = V(new[] { TvButtons.Red, TvButtons.Green, TvButtons.Yellow, TvButtons.Blue }.Any(Key));
        MuteBtn.IsEnabled = Has(TvCapabilities.Mute) || Key(TvButtons.Mute);
        VolumeSlider.Visibility = V(Has(TvCapabilities.VolumeSet));
        PowerBtn.IsEnabled = Has(TvCapabilities.PowerOff) || _profile?.CanWake == true;
    }

    private void UpdateBottomPanel() =>
        BottomPanel.Visibility = AppsSection.Visibility == Visibility.Visible || InputsSection.Visibility == Visibility.Visible ||
                                 TextSection.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    private static IEnumerable<ButtonBase> FindKeys(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Button { Tag: string } b) yield return b;
            foreach (var k in FindKeys(child)) yield return k;
        }
    }

    private void ShowPairing(TvPairingKind kind)
    {
        _pairingKind = kind;
        HideBusy();
        PairingCard.Visibility = Visibility.Visible;
        PairingError.Visibility = Visibility.Collapsed;
        PairingCodeBox.Text = "";
        var brand = _profile is null ? "" : TvBrands.DisplayName(_profile.Brand);
        switch (kind)
        {
            case TvPairingKind.Prompt:
                PairingTitle.Text = L.T("Accept on the TV");
                PairingText.Text = _profile?.Brand == TvBrand.Samsung
                    ? L.T("The TV asks whether to allow Home RMS. Choose Allow with the TV's own remote.")
                    : L.T("The TV shows a request from Home RMS. Use the TV's own remote to accept it.");
                PairingCodeRow.Visibility = Visibility.Collapsed;
                PairingWaitText.Visibility = Visibility.Visible;
                break;
            case TvPairingKind.Psk:
                PairingTitle.Text = L.T("Enter the TV's pre-shared key");
                PairingText.Text = L.T("On the TV, open Settings › Network › Home network › IP control. Set Authentication to \"Normal and Pre-Shared Key\", choose a key, and type the same key here.");
                PairingCodeBox.Tag = L.T("Pre-shared key");
                PairingCodeBox.CharacterCasing = CharacterCasing.Normal;
                PairingCodeRow.Visibility = Visibility.Visible;
                PairingWaitText.Visibility = Visibility.Collapsed;
                break;
            default:
                PairingTitle.Text = L.T("Enter the code shown on the TV");
                PairingText.Text = kind == TvPairingKind.Code
                    ? L.T("{0} shows a 6-character code (digits and the letters A–F). Type it here.", brand)
                    : L.T("{0} shows a PIN on screen. Type it here.", brand);
                PairingCodeBox.Tag = L.T("Code");
                PairingCodeBox.CharacterCasing = CharacterCasing.Upper;
                PairingCodeRow.Visibility = Visibility.Visible;
                PairingWaitText.Visibility = Visibility.Collapsed;
                break;
        }
        SetState(L.T("Pairing…"), PaletteTone.Warning);
        Report(PairingTitle.Text, PaletteTone.Warning);
        if (PairingCodeRow.Visibility == Visibility.Visible)
            Dispatcher.BeginInvoke(() => PairingCodeBox.Focus(), DispatcherPriority.Input);
    }

    private void HidePairing()
    {
        _pairingKind = null;
        PairingCard.Visibility = Visibility.Collapsed;
    }

    private void ShowBusy(string title, string detail, bool actions)
    {
        BusyCard.Visibility = Visibility.Visible;
        BusyText.Text = title;
        BusyDetail.Text = detail;
        BusyDetail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
        BusyBar.Visibility = actions ? Visibility.Collapsed : Visibility.Visible;
        BusyActions.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
        BusyWakeBtn.Visibility = actions && _profile?.CanWake == true ? Visibility.Visible : Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
    }

    private void HideBusy()
    {
        BusyCard.Visibility = Visibility.Collapsed;
        UpdatePlaceholder();
    }

    private void ShowFailure(Exception ex)
    {
        var text = Describe(ex);
        SetState(L.T("Not connected"), PaletteTone.Danger);
        ShowBusy(L.T("Could not connect to the TV"), text, actions: true);
        Report(text, PaletteTone.Danger);
        ConnectionChanged?.Invoke(false);
    }

    private void UpdatePlaceholder()
    {
        var picture = TvScreenImage.Visibility == Visibility.Visible;
        PlaceholderPanel.Visibility = picture || BusyCard.Visibility == Visibility.Visible || PairingCard.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetState(string text, PaletteTone tone)
    {
        StateText.Text = text;
        StateDot.Fill = Palette.Fg(tone);
        StatePill.Background = Palette.Soft(tone);
        StateText.Foreground = tone == PaletteTone.Neutral ? Palette.TextSecondary : Palette.Fg(tone);
        var connected = tone == PaletteTone.Success;
        DisconnectBtn.Visibility = connected || tone == PaletteTone.Warning ? Visibility.Visible : Visibility.Collapsed;
        ReconnectBtn.Visibility = connected || tone == PaletteTone.Warning ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Report(string text, PaletteTone tone) => StatusChanged?.Invoke(text, tone);

    /// <summary>User-facing text for a driver error.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        TvException t => t.Code switch
        {
            TvErrorCode.Unreachable => L.T("The TV did not answer. Check that it is on and on the same network."),
            TvErrorCode.PairingTimeout => L.T("Pairing timed out: nobody answered on the TV."),
            TvErrorCode.PairingRejected => L.T("The TV refused the pairing request."),
            TvErrorCode.BadPin => L.T("Wrong code. Check the TV and try again."),
            TvErrorCode.NotPaired => L.T("This TV is not paired yet."),
            TvErrorCode.NotConnected => L.T("Not connected to the TV."),
            TvErrorCode.Unsupported => L.T("This TV does not support that."),
            TvErrorCode.BadInput => L.T("The TV did not accept that: {0}", t.Message),
            TvErrorCode.Timeout => L.T("The TV did not answer in time."),
            TvErrorCode.ControlDisabled => L.T("Remote control over the network is turned off on the TV. Turn it on in the TV's network settings."),
            TvErrorCode.NoPermission => L.T("The TV did not grant this permission. Forget the TV and pair again."),
            TvErrorCode.NoImage => L.T("The TV did not send a picture (protected content, or the screen is off)."),
            TvErrorCode.CertBlacklisted => L.T("The TV rejected the app's signature."),
            TvErrorCode.RegisterError => L.T("The TV rejected the pairing: {0}", t.Message),
            TvErrorCode.NotDetected => L.T("No supported TV answered at this address."),
            _ => L.T("The TV reported an error: {0}", t.Message),
        },
        OperationCanceledException => L.T("The TV did not answer in time."),
        _ => L.T("The TV reported an error: {0}", ex.Message.Split('\n')[0]),
    };

    // ======================================================================================================
    // Commands
    // ======================================================================================================

    /// <summary>Runs one driver call; errors go to the status bar (a lost connection is reported by Closed).</summary>
    private async Task RunAsync(Func<ITvDriver, CancellationToken, Task> op, string? done = null)
    {
        if (_demo) { if (done is not null) Report(done, PaletteTone.Success); return; }
        if (_driver is not { IsConnected: true } d)
        {
            Report(L.T("Not connected to the TV."), PaletteTone.Warning);
            return;
        }
        try
        {
            await op(d, _sessionCts?.Token ?? CancellationToken.None);
            if (done is not null) Report(done, PaletteTone.Success);
        }
        catch (Exception ex)
        {
            Report(Describe(ex), PaletteTone.Danger);
        }
    }

    private Task SendKeyAsync(string button) => RunAsync((d, ct) => d.SendButtonAsync(button, ct));

    private void OnKeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) _ = SendKeyAsync(tag);
    }

    /// <summary>Window keyboard shortcuts while the TV page is active. Returns true when the key was used.</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (_profile is null || PairingCard.Visibility == Visibility.Visible) return false;
        var mods = Keyboard.Modifiers;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && _pointerActive) { SetPointerMode(false); return true; }
        string? button = key switch
        {
            Key.Up => TvButtons.Up,
            Key.Down => TvButtons.Down,
            Key.Left => TvButtons.Left,   // physical keys: never mirrored in Hebrew
            Key.Right => TvButtons.Right,
            Key.Enter => TvButtons.Enter,
            Key.Back or Key.Escape => TvButtons.Back,
            Key.OemPlus or Key.Add => TvButtons.VolumeUp,
            Key.OemMinus or Key.Subtract => TvButtons.VolumeDown,
            Key.H => TvButtons.Home,
            Key.PageUp => TvButtons.ChannelUp,
            Key.PageDown => TvButtons.ChannelDown,
            Key.MediaPlayPause => TvButtons.Play,
            Key.MediaStop => TvButtons.Stop,
            >= Key.D0 and <= Key.D9 when mods == ModifierKeys.None => ((int)(key - Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((int)(key - Key.NumPad0)).ToString(),
            _ => null,
        };
        if (key == Key.M)
        {
            OnMuteClick(this, new RoutedEventArgs());
            return true;
        }
        if (button is null) return false;
        if (_driver is { } d && !d.Buttons.Contains(button, StringComparer.OrdinalIgnoreCase)) return false;
        _ = SendKeyAsync(button);
        return true;
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        var caps = _driver?.Capabilities ?? TvCapabilities.None;
        if (_demo || caps.HasFlag(TvCapabilities.Mute))
        {
            var next = !_muted;
            _ = RunAsync(async (d, ct) =>
            {
                await d.SetMuteAsync(next, ct);
                ApplyState(new TvState(Muted: next));
            }, next ? L.T("Sound muted") : L.T("Sound on"));
            if (_demo) ApplyState(new TvState(Muted: next));
        }
        else _ = SendKeyAsync(TvButtons.Mute);
    }

    private async void OnPowerClick(object sender, RoutedEventArgs e)
    {
        if (_profile is not { } p) return;
        if (_driver is { IsConnected: true } d && d.Capabilities.HasFlag(TvCapabilities.PowerOff))
        {
            await RunAsync((drv, ct) => drv.PowerOffAsync(ct), L.T("{0} is turning off", p.DisplayTitle));
            return;
        }
        await WakeAsync();
    }

    private async void OnWakeClick(object sender, RoutedEventArgs e) => await WakeAsync();

    /// <summary>Wake-on-LAN to every MAC address the TV reported (wired and Wi-Fi), then reconnects a few seconds later.</summary>
    public async Task WakeAsync()
    {
        if (_profile is not { } p) return;
        if (!p.CanWake)
        {
            Report(L.T("This TV's network address (MAC) is not known yet: connect once while it is on."), PaletteTone.Warning);
            return;
        }
        try
        {
            foreach (var mac in new[] { p.Mac, p.WifiMac }.Where(m => m.Length > 0)) await WakeOnLan.SendAsync(mac);
            Report(L.T("Wake-on-LAN sent to {0}", p.DisplayTitle), PaletteTone.Info);
            if (_demo || _driver is { IsConnected: true }) return;
            ShowBusy(L.T("Waking the TV…"), L.T("Connecting again in a few seconds."), actions: false);
            await Task.Delay(TimeSpan.FromSeconds(6));
            if (_profile == p && _driver is not { IsConnected: true }) await ConnectAsync();
        }
        catch (Exception ex)
        {
            Report(L.T("Wake-on-LAN failed: {0}", ex.Message), PaletteTone.Danger);
        }
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (_demo || _profile is null) return;
        await ConnectAsync();
    }

    private async void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        if (_demo) { SessionClosedByUser?.Invoke(); return; }
        await CloseAsync(byUser: true);
        SessionClosedByUser?.Invoke();
    }

    private void OnNumpadToggleClick(object sender, RoutedEventArgs e) =>
        NumpadGrid.Visibility = NumpadToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private async void OnScreenOffClick(object sender, RoutedEventArgs e)
    {
        var off = ScreenOffToggle.IsChecked == true;
        ScreenOffText.Text = off ? L.T("Screen on") : L.T("Screen off");
        await RunAsync((d, ct) => off ? d.ScreenOffAsync(ct) : d.ScreenOnAsync(ct),
            off ? L.T("The TV screen is off (sound keeps playing)") : L.T("The TV screen is on"));
    }

    private void OnVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolume || !IsLoaded) return;
        VolumeValueText.Text = ((int)Math.Round(VolumeSlider.Value)).ToString();
        _volumeDebounce ??= CreateVolumeDebounce();
        _volumeDebounce.Stop();
        _volumeDebounce.Start();
    }

    private DispatcherTimer CreateVolumeDebounce()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var v = (int)Math.Round(VolumeSlider.Value);
            _ = RunAsync((d, ct) => d.SetVolumeAsync(v, ct));
        };
        return t;
    }

    private void OnAppClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppItem app) return;
        _ = RunAsync((d, ct) => d.LaunchAppAsync(app.Id, ct), L.T("Opening {0}", app.Title));
        if (_demo) foreach (var a in _apps) a.Running = a == app;
    }

    private void OnAppsWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void OnInputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingInputs || InputsCombo.SelectedItem is not TvInput { Id.Length: > 0 } input) return;
        _ = RunAsync((d, ct) => d.SwitchInputAsync(input.Id, ct), L.T("Switching to {0}", input.Label));
    }

    private async void OnSendTextClick(object sender, RoutedEventArgs e) => await SendTypedTextAsync();

    private async void OnTypeBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var andEnter = Keyboard.Modifiers == ModifierKeys.Control;
        await SendTypedTextAsync();
        if (andEnter) await RunAsync((d, ct) => d.SendEnterAsync(ct));
    }

    private async Task SendTypedTextAsync()
    {
        var text = TypeBox.Text;
        if (string.IsNullOrEmpty(text)) return;
        await RunAsync((d, ct) => d.InsertTextAsync(text, ct), L.T("Typed {0} characters on the TV", text.Length));
        TypeBox.Clear();
    }

    private void OnDeleteCharClick(object sender, RoutedEventArgs e) => _ = RunAsync((d, ct) => d.DeleteCharactersAsync(1, ct));

    private void OnTextEnterClick(object sender, RoutedEventArgs e) => _ = RunAsync((d, ct) => d.SendEnterAsync(ct));

    private async void OnPairingSubmitClick(object sender, RoutedEventArgs e) => await SubmitPairingCodeAsync();

    private async void OnPairingCodeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SubmitPairingCodeAsync();
    }

    private async Task SubmitPairingCodeAsync()
    {
        var code = PairingCodeBox.Text.Trim();
        if (code.Length == 0 || _driver is not { } d) return;
        PairingSubmitBtn.IsEnabled = false;
        PairingError.Visibility = Visibility.Collapsed;
        try
        {
            await d.SubmitPinAsync(code, _sessionCts?.Token ?? CancellationToken.None);
            PairingWaitText.Visibility = Visibility.Visible;
            PairingWaitText.Text = L.T("Code accepted. Finishing the pairing…");
        }
        catch (Exception ex)
        {
            PairingError.Text = Describe(ex);
            PairingError.Visibility = Visibility.Visible;
            PairingCodeBox.SelectAll();
            PairingCodeBox.Focus();
        }
        finally
        {
            PairingSubmitBtn.IsEnabled = true;
        }
    }

    // ======================================================================================================
    // Live picture (LG webOS screenshots in a loop)
    // ======================================================================================================

    private void OnLiveToggleClick(object sender, RoutedEventArgs e)
    {
        if (LiveToggle.IsChecked == true) StartLive();
        else StopLive();
    }

    private void OnPlaceholderLiveClick(object sender, RoutedEventArgs e) => StartLive();

    private void StartLive()
    {
        if (_demo || _driver is not { } d || !d.Capabilities.HasFlag(TvCapabilities.Capture)) return;
        StopLive();
        LiveToggle.IsChecked = true;
        var cts = new CancellationTokenSource();
        _liveCts = cts;
        _ = LiveLoopAsync(d, cts.Token);
    }

    private void StopLive()
    {
        _liveCts?.Cancel();
        _liveCts = null;
        LiveToggle.IsChecked = false;
        StatsChip.Visibility = Visibility.Collapsed;
        if (!_demo)
        {
            TvScreenImage.Visibility = Visibility.Collapsed;
            PointerLayer.Visibility = Visibility.Collapsed;
        }
        UpdatePlaceholder();
    }

    private async Task LiveLoopAsync(ITvDriver d, CancellationToken ct)
    {
        var failures = 0;
        var frames = 0;
        var window = Stopwatch.StartNew();
        long bytes = 0;
        while (!ct.IsCancellationRequested && ReferenceEquals(_driver, d) && d.IsConnected)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var img = await d.CaptureAsync(ct);
                var bmp = await Task.Run(() => TvVisuals.Decode(img.Data), ct);
                if (ct.IsCancellationRequested) break;
                if (bmp is null) throw new TvException(TvErrorCode.NoImage, "Undecodable image");
                TvScreenImage.Source = bmp;
                TvScreenImage.Visibility = Visibility.Visible;
                UpdatePlaceholder();
                UpdatePointerGlyph();
                failures = 0;
                frames++;
                bytes += img.Data.Length;
                if (window.Elapsed.TotalSeconds >= 2)
                {
                    StatsText.Text = $"{frames / window.Elapsed.TotalSeconds:0.0} fps · {bytes / Math.Max(frames, 1) / 1024} KB";
                    StatsChip.Visibility = Visibility.Visible;
                    frames = 0;
                    bytes = 0;
                    window.Restart();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (++failures >= 3)
                {
                    Report(L.T("The live picture stopped: {0}", Describe(ex)), PaletteTone.Warning);
                    if (_liveCts is { } live && live.Token == ct) StopLive();
                    break;
                }
            }
            var rate = RateCombo.SelectedItem is ComboBoxItem { Tag: string t } && int.TryParse(t, out var ms) ? ms : 500;
            var spent = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(30, rate - spent)), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ======================================================================================================
    // Pointer mode (LG webOS): the mouse drives the TV's pointer
    // ======================================================================================================

    private void OnPointerToggleClick(object sender, RoutedEventArgs e) => SetPointerMode(PointerToggle.IsChecked == true);

    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_pointerActive || (_driver?.Capabilities.HasFlag(TvCapabilities.Pointer) != true && !_demo)) return;
        e.Handled = true;
        SetPointerMode(true);
    }

    /// <summary>
    /// Pointer lock: the mouse is captured and hidden, every move is measured from the stage centre and the cursor is
    /// put back there, so the TV pointer can travel without the Windows cursor hitting the screen edge. Esc releases it.
    /// </summary>
    public void SetPointerMode(bool on)
    {
        if (on == _pointerActive)
        {
            PointerToggle.IsChecked = on;
            if (!on) { PointerHint.Visibility = Visibility.Collapsed; PointerLayer.Visibility = Visibility.Collapsed; }
            return;
        }
        if (on && (_profile is null || (_driver is not { IsConnected: true } && !_demo))) { PointerToggle.IsChecked = false; return; }
        _pointerActive = on;
        PointerToggle.IsChecked = on;
        PointerHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            StageGrid.Cursor = Cursors.None;
            Mouse.Capture(StageGrid, CaptureMode.SubTree);
            _pendingDx = _pendingDy = 0;
            _pendingScroll = 0;
            // Home the TV pointer to the top-left corner so the on-screen estimate starts from a known place.
            _pointerEstimate = new Point(0, 0);
            _ = RunAsync((d, ct) => d.MoveAsync(-4000, -4000, false, ct));
            Recentre();
            _pointerTimer.Start();
            PointerLayer.Visibility = TvScreenImage.Visibility;
            UpdatePointerGlyph();
            Report(L.T("Pointer mode: the mouse moves the TV's pointer. Press Esc to release it."), PaletteTone.Info);
        }
        else
        {
            _pointerTimer.Stop();
            StageGrid.Cursor = null;
            if (Mouse.Captured == StageGrid) Mouse.Capture(null);
            PointerLayer.Visibility = Visibility.Collapsed;
        }
    }

    private void Recentre()
    {
        if (!StageGrid.IsVisible) return;
        _pointerCentre = new Point(StageGrid.ActualWidth / 2, StageGrid.ActualHeight / 2);
        var screen = StageGrid.PointToScreen(_pointerCentre);
        _recentring = true;
        SetCursorPos((int)screen.X, (int)screen.Y);
        _recentring = false;
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerActive || _recentring) return;
        var pos = e.GetPosition(StageGrid);
        var dx = pos.X - _pointerCentre.X;
        var dy = pos.Y - _pointerCentre.Y;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;
        // Light acceleration: slow moves are precise, fast flicks cross the screen.
        var speed = Math.Sqrt(dx * dx + dy * dy);
        var gain = Math.Clamp(0.5 + 0.25 * speed / 4, 0.5, 3);
        _pendingDx += dx * gain;
        _pendingDy += dy * gain;
        Recentre();
    }

    private void OnStagePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerActive) return;
        e.Handled = true;
        if (e.ChangedButton == MouseButton.Left) _ = RunAsync((d, ct) => d.ClickAsync(ct));
        else if (e.ChangedButton == MouseButton.Right) _ = SendKeyAsync(TvButtons.Back);
    }

    private void OnStageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_pointerActive) return;
        e.Handled = true;
        _pendingScroll += e.Delta > 0 ? -1 : 1;
    }

    private async Task FlushPointerAsync()
    {
        if (!_pointerActive || _pointerSending) return;
        var dx = (int)Math.Round(_pendingDx);
        var dy = (int)Math.Round(_pendingDy);
        var scroll = _pendingScroll;
        if (dx == 0 && dy == 0 && scroll == 0) return;
        _pendingDx -= dx;
        _pendingDy -= dy;
        _pendingScroll = 0;
        _pointerEstimate = new Point(Math.Clamp(_pointerEstimate.X + dx, 0, PointerSpaceW), Math.Clamp(_pointerEstimate.Y + dy, 0, PointerSpaceH));
        UpdatePointerGlyph();
        if (_demo || _driver is not { IsConnected: true } d) return;
        _pointerSending = true;
        try
        {
            var ct = _sessionCts?.Token ?? CancellationToken.None;
            if (dx != 0 || dy != 0) await d.MoveAsync(dx, dy, false, ct);
            if (scroll != 0) await d.ScrollAsync(0, scroll * 40, ct);
        }
        catch (Exception ex)
        {
            Report(Describe(ex), PaletteTone.Danger);
            SetPointerMode(false);
        }
        finally
        {
            _pointerSending = false;
        }
    }

    /// <summary>Draws the estimated TV pointer over the picture (the TV does not report where its pointer is).</summary>
    private void UpdatePointerGlyph()
    {
        if (PointerLayer.Visibility != Visibility.Visible || TvScreenImage.ActualWidth <= 0) return;
        var origin = TvScreenImage.TranslatePoint(new Point(0, 0), PointerLayer);
        var x = origin.X + _pointerEstimate.X / PointerSpaceW * TvScreenImage.ActualWidth;
        var y = origin.Y + _pointerEstimate.Y / PointerSpaceH * TvScreenImage.ActualHeight;
        Canvas.SetLeft(PointerGlyph, x);
        Canvas.SetTop(PointerGlyph, y);
    }

    // ======================================================================================================
    // Screenshot runs: sample session, no TV involved
    // ======================================================================================================

    /// <summary>
    /// Shows a sample session for screenshots (no driver, nothing sent): brand, capabilities, keys, apps, inputs and
    /// an optional sample TV picture; <paramref name="pairing"/> shows the pairing card instead.
    /// </summary>
    public async Task ShowDemoAsync(TvProfile profile, TvCapabilities caps, IReadOnlyList<string> buttons, IReadOnlyList<TvApp> apps,
        IReadOnlyList<TvInput> inputs, ImageSource? screen, TvPairingKind? pairing = null, string? runningApp = null, int volume = 18)
    {
        await CloseAsync(byUser: false);
        _demo = true;
        _profile = profile;
        _save = null;
        ApplyProfile(profile);
        _apps.Clear();
        foreach (var a in apps) _apps.Add(new AppItem(a) { Running = a.Id == runningApp });
        SetInputs(inputs);
        ApplyCapabilities(caps, buttons);
        VolumeValueText.Text = "—";
        ApplyState(new TvState(caps.HasFlag(TvCapabilities.VolumeSet) ? volume : null, false, runningApp));
        TvScreenImage.Source = screen;
        TvScreenImage.Visibility = screen is null ? Visibility.Collapsed : Visibility.Visible;
        LiveToggle.IsChecked = screen is not null;
        StatsChip.Visibility = screen is null ? Visibility.Collapsed : Visibility.Visible;
        StatsText.Text = "2.0 fps · 96 KB";
        if (pairing is { } kind)
        {
            SetState(L.T("Pairing…"), PaletteTone.Warning);
            ShowPairing(kind);
        }
        else
        {
            HidePairing();
            HideBusy();
            SetState(L.T("Connected"), PaletteTone.Success);
            profile.IsConnected = true;
        }
        UpdatePlaceholder();
    }

    /// <summary>Screenshot runs: the pointer estimate drawn at a sample position.</summary>
    public void ShowDemoPointer(double x, double y)
    {
        _pointerEstimate = new Point(x, y);
        PointerLayer.Visibility = Visibility.Visible;
        PointerHint.Visibility = Visibility.Visible;
        PointerToggle.IsChecked = true;
        UpdateLayout();
        UpdatePointerGlyph();
    }
}
