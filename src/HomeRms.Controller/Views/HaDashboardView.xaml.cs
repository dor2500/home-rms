using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>
/// Native Home Assistant dashboard (REST API + long-lived access token): area chips, entities grouped by domain as
/// cards with on/off, brightness, cover, thermostat, scene / script and media controls; sensors are read-only.
/// Polls /api/states every few seconds while visible and updates the cards in place (a slider being dragged is left alone).
/// </summary>
public partial class HaDashboardView : UserControl
{
    private const int SensorPreview = 18;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private NetworkDeviceProfile? _profile;
    private Action? _save;
    private HaClient? _client;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _poll;
    private IReadOnlyList<HaEntity> _entities = [];
    private IReadOnlyList<HaArea> _areas = [];
    private string? _area; // null = every room
    private bool _showAllSensors;
    private string _layoutKey = "";
    private bool _demo;
    private bool _busy;
    private readonly Dictionary<string, EntityCard> _cards = new(StringComparer.Ordinal);

    /// <summary>"Use the web page": the session switches to the Web UI view.</summary>
    public event Action? WebRequested;
    public event Action<string, PaletteTone>? StatusChanged;

    public HaDashboardView()
    {
        InitializeComponent();
        _poll = new DispatcherTimer { Interval = PollInterval };
        _poll.Tick += async (_, _) => { if (IsVisible && !_busy) await RefreshAsync(quiet: true); };
        IsVisibleChanged += (_, _) => { if (IsVisible && _client is not null) _poll.Start(); else _poll.Stop(); };
        L.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => _poll.Stop();
    }

    public bool IsConnected => _client is not null || _demo;

    private void OnLanguageChanged()
    {
        if (DashboardPanel.Visibility != Visibility.Visible) return;
        _layoutKey = "";
        Render();
    }

    /// <summary>Shows the dashboard for a Home Assistant device: connects with the saved token, or asks for one.</summary>
    public async Task OpenAsync(NetworkDeviceProfile profile, Action save)
    {
        Close();
        _profile = profile;
        _save = save;
        _demo = false;
        var token = profile.GetToken();
        if (token is null)
        {
            ShowConnect(profile.HasToken ? L.T("The saved token cannot be read on this account. Paste it again.") : null);
            return;
        }
        await ConnectAsync(token, store: false);
    }

    public void Close()
    {
        _poll.Stop();
        _cts?.Cancel();
        _client?.Dispose();
        _client = null;
        _entities = [];
        _areas = [];
        _area = null;
        _layoutKey = "";
        _cards.Clear();
        SectionsPanel.Children.Clear();
        _demo = false;
    }

    private void ShowConnect(string? error)
    {
        ConnectCard.Visibility = Visibility.Visible;
        DashboardPanel.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ConnectError.Text = error ?? "";
        ConnectError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        ConnectSubtitle.Text = L.T("Control lights, switches, covers, climate and scenes here, without the web page.");
        TokenInput.Clear();
        Dispatcher.BeginInvoke(() => TokenInput.Focus(), DispatcherPriority.Input);
    }

    private async Task ConnectAsync(string token, bool store)
    {
        if (_profile is null) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ConnectBtn.IsEnabled = false;
        ConnectBusy.Visibility = Visibility.Visible;
        if (!store)
        {
            ConnectCard.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Visible;
        }
        HaClient? client = null;
        try
        {
            client = new HaClient(new Uri(_profile.Url), token, _profile.PinnedCertificates);
            var config = await client.GetConfigAsync(cts.Token);
            if (cts.IsCancellationRequested) { client.Dispose(); return; }
            if (store)
            {
                _profile.SetToken(token);
                _save?.Invoke();
            }
            _client = client;
            client = null;
            Report(L.T("Connected to Home Assistant {0}", config.Version ?? ""), PaletteTone.Success);
            _areas = await _client.GetAreasAsync(cts.Token);
            await RefreshAsync(quiet: false);
            if (IsVisible) _poll.Start();
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            client?.Dispose();
            ShowConnect(Describe(ex));
            Report(Describe(ex), PaletteTone.Danger);
        }
        finally
        {
            ConnectBtn.IsEnabled = true;
            ConnectBusy.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    public static string Describe(Exception ex) => ex switch
    {
        HaException { Code: HaErrorCode.Unauthorized } => L.T("Home Assistant refused the access token. Create a new long-lived token and paste it here."),
        HaException { Code: HaErrorCode.Timeout } => L.T("Home Assistant did not answer in time."),
        HaException { Code: HaErrorCode.Unreachable } => L.T("Cannot reach Home Assistant at this address."),
        HaException { Code: HaErrorCode.CertificateNotTrusted } => L.T("Home Assistant's certificate is not trusted yet. Open the Web UI once and trust it, then connect."),
        HaException { Code: HaErrorCode.BadInput } => L.T("That does not look like an access token."),
        _ => L.T("Home Assistant answered unexpectedly: {0}", ex.Message),
    };

    private void Report(string text, PaletteTone tone) => StatusChanged?.Invoke(text, tone);

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        var token = TokenInput.Password.Trim();
        if (token.Length < 20 || token.Any(char.IsWhiteSpace))
        {
            ConnectError.Text = L.T("That does not look like an access token.");
            ConnectError.Visibility = Visibility.Visible;
            return;
        }
        await ConnectAsync(token, store: true);
        TokenInput.Clear();
    }

    private void OnTokenKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnConnectClick(sender, e);
    }

    private void OnUseWebClick(object sender, RoutedEventArgs e) => WebRequested?.Invoke();

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        _areas = await _client.GetAreasAsync();
        await RefreshAsync(quiet: false);
    }

    private void OnForgetTokenClick(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var answer = Services.RtlMessageBox.Show(Window.GetWindow(this),
            L.T("Forget the Home Assistant access token for {0}? The native dashboard asks for a token again; the token itself stays valid until you delete it in Home Assistant.", _profile.DisplayTitle),
            L.T("Forget access token"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        _profile.SetToken(null);
        _save?.Invoke();
        var p = _profile;
        var s = _save;
        Close();
        _profile = p;
        _save = s;
        ShowConnect(null);
    }

    private async Task RefreshAsync(bool quiet)
    {
        if (_client is null || _busy) return;
        _busy = true;
        try
        {
            _entities = await _client.GetStatesAsync(_cts?.Token ?? default);
            DashboardError.Visibility = Visibility.Collapsed;
            ConnectCard.Visibility = Visibility.Collapsed;
            DashboardPanel.Visibility = Visibility.Visible;
            Render();
            UpdatedText.Text = L.T("Updated {0}", DateTime.Now.ToString("T", CultureInfo.CurrentCulture));
        }
        catch (Exception ex) when (ex is HaException or OperationCanceledException)
        {
            if (ex is HaException { Code: HaErrorCode.Unauthorized })
            {
                Close();
                ShowConnect(Describe(ex));
                return;
            }
            if (!quiet || DashboardPanel.Visibility == Visibility.Visible)
            {
                DashboardError.Text = ex is HaException ? Describe(ex) : "";
                DashboardError.Visibility = ex is HaException ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Screenshot runs: a sample house (no Home Assistant is contacted).</summary>
    public void ShowDemo(NetworkDeviceProfile profile, IReadOnlyList<HaEntity> entities, IReadOnlyList<HaArea> areas, string? area = null)
    {
        Close();
        _profile = profile;
        _demo = true;
        _entities = entities;
        _areas = areas;
        _area = area;
        ConnectCard.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        DashboardPanel.Visibility = Visibility.Visible;
        DashboardError.Visibility = Visibility.Collapsed;
        Render();
        UpdatedText.Text = L.T("Updated {0}", new DateTime(2026, 12, 5, 20, 41, 7).ToString("T", CultureInfo.CurrentCulture));
    }

    /// <summary>Screenshot runs: the connect card.</summary>
    public void ShowDemoConnect(NetworkDeviceProfile profile)
    {
        Close();
        _profile = profile;
        ShowConnect(null);
    }

    // ---------------- Rendering ----------------
    private static string DomainTitle(string domain) => domain switch
    {
        "light" => L.T("Lights"),
        "switch" => L.T("Switches & plugs"),
        "fan" => L.T("Fans"),
        "cover" => L.T("Covers & blinds"),
        "climate" => L.T("Climate"),
        "media_player" => L.T("Media players"),
        "scene" => L.T("Scenes"),
        "script" => L.T("Scripts"),
        "lock" => L.T("Locks"),
        _ => L.T("Sensors"),
    };

    private static string DomainIcon(string domain) => domain switch
    {
        "light" => "GeoBulb",
        "switch" => "GeoPlug",
        "fan" => "GeoUpdates",
        "cover" => "GeoBlinds",
        "climate" => "GeoThermo",
        "media_player" => "GeoMedia",
        "scene" => "GeoAi",
        "script" => "GeoScript",
        "lock" => "GeoLock",
        _ => "GeoActivity",
    };

    private IEnumerable<HaEntity> Visible()
    {
        var inArea = _area is null ? null : _areas.FirstOrDefault(a => a.Name == _area)?.EntityIds.ToHashSet(StringComparer.Ordinal);
        return _entities.Where(e => HaApi.Domains.Contains(e.Domain) && (inArea is null || inArea.Contains(e.EntityId)));
    }

    private void Render()
    {
        RenderAreaChips();
        var groups = Visible()
            .GroupBy(e => e.Domain is "binary_sensor" ? "sensor" : e.Domain)
            .OrderBy(g => HaApi.Domains.ToList().IndexOf(g.Key))
            .Select(g => (Domain: g.Key, Items: g.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList()))
            .ToList();
        var key = string.Join("|", groups.Select(g => g.Domain + ":" + string.Join(",", (g.Domain == "sensor" && !_showAllSensors ? g.Items.Take(SensorPreview) : g.Items).Select(e => e.EntityId))))
                  + "|" + _area + "|" + L.Language;
        if (key != _layoutKey)
        {
            _layoutKey = key;
            _cards.Clear();
            SectionsPanel.Children.Clear();
            if (groups.Count == 0)
            {
                SectionsPanel.Children.Add(new TextBlock
                {
                    Text = L.T("Nothing to show in this room yet."), Style = (Style)FindResource("MetaText"), Margin = new Thickness(4, 8, 0, 0),
                });
            }
            foreach (var (domain, items) in groups)
            {
                var header = new DockPanel { Margin = new Thickness(4, 6, 0, 10) };
                var shown = domain == "sensor" && !_showAllSensors ? items.Take(SensorPreview).ToList() : items;
                if (domain == "sensor" && items.Count > SensorPreview)
                {
                    var more = new Button
                    {
                        Content = _showAllSensors ? L.T("Show fewer") : L.T("Show all {0}", items.Count), Style = (Style)FindResource("SmallPillButton"),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    more.Click += (_, _) => { _showAllSensors = !_showAllSensors; Render(); };
                    DockPanel.SetDock(more, Dock.Right);
                    header.Children.Add(more);
                }
                header.Children.Add(new TextBlock { Text = $"{DomainTitle(domain)}  ·  {items.Count}", Style = (Style)FindResource("SectionTitle"), VerticalAlignment = VerticalAlignment.Center });
                SectionsPanel.Children.Add(header);
                var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
                foreach (var entity in shown)
                {
                    var card = new EntityCard(this, entity);
                    _cards[entity.EntityId] = card;
                    wrap.Children.Add(card.Root);
                }
                SectionsPanel.Children.Add(wrap);
            }
        }
        foreach (var e in Visible())
            if (_cards.TryGetValue(e.EntityId, out var card)) card.Update(e);
    }

    private void RenderAreaChips()
    {
        var names = new List<string?> { null };
        names.AddRange(_areas.Where(a => a.EntityIds.Any(id => _entities.Any(e => e.EntityId == id && HaApi.Domains.Contains(e.Domain)))).Select(a => a.Name));
        var current = AreaChips.Children.OfType<RadioButton>().Select(r => r.Tag as string).ToList();
        if (current.SequenceEqual(names) && AreaChips.Children.Count > 0 && (string?)AreaChips.Tag == L.Language)
        {
            foreach (var r in AreaChips.Children.OfType<RadioButton>()) r.IsChecked = (r.Tag as string) == _area;
            return;
        }
        AreaChips.Children.Clear();
        AreaChips.Tag = L.Language;
        foreach (var name in names)
        {
            var chip = new RadioButton
            {
                GroupName = "HaArea" + GetHashCode(), Style = (Style)FindResource("ChipRadio"), Tag = name, Margin = new Thickness(0, 0, 6, 6),
                Content = name ?? L.T("All rooms"), IsChecked = name == _area,
            };
            chip.Checked += (_, _) =>
            {
                if (_area == (string?)chip.Tag) return;
                _area = (string?)chip.Tag;
                Render();
            };
            AreaChips.Children.Add(chip);
        }
    }

    private async Task CallAsync(Func<HaServiceCall> build, string done)
    {
        HaServiceCall call;
        try { call = build(); }
        catch (HaException ex) { Report(Describe(ex), PaletteTone.Warning); return; }
        if (_demo) { Report(done, PaletteTone.Success); return; }
        if (_client is null) return;
        try
        {
            await _client.CallServiceAsync(call);
            Report(done, PaletteTone.Success);
            await Task.Delay(600);
            await RefreshAsync(quiet: true);
        }
        catch (HaException ex)
        {
            Report(Describe(ex), PaletteTone.Danger);
        }
    }

    // ---------------- One entity card ----------------
    private sealed class EntityCard
    {
        private readonly HaDashboardView _owner;
        private HaEntity _e;
        private readonly Border _iconTile;
        private readonly TextBlock _state;
        private readonly ToggleButton? _switch;
        private readonly Slider? _slider;
        private readonly TextBlock? _sliderValue;
        private readonly TextBlock? _target;
        private readonly ComboBox? _modes;
        private readonly TextBlock? _big;
        private readonly Button? _playPause;
        private bool _updating;

        public Border Root { get; }

        public EntityCard(HaDashboardView owner, HaEntity e)
        {
            _owner = owner;
            _e = e;
            var sensor = e.Domain is "sensor" or "binary_sensor";
            Root = new Border
            {
                Width = sensor ? 200 : 264, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = (CornerRadius)owner.FindResource("RadiusCard"), BorderThickness = new Thickness(1), ToolTip = e.EntityId,
            };
            Root.SetResourceReference(Border.BackgroundProperty, "GlassBrush");
            Root.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
            var stack = new StackPanel();
            Root.Child = stack;

            var head = new DockPanel();
            _iconTile = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 10, 0) };
            var icon = new System.Windows.Shapes.Path
            {
                Data = owner.TryFindResource(DomainIcon(e.Domain)) as Geometry, Stretch = Stretch.Uniform, Width = 16, Height = 16, StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextPrimaryBrush");
            _iconTile.Child = icon;
            DockPanel.SetDock(_iconTile, Dock.Left);
            head.Children.Add(_iconTile);

            if (e.Domain is "light" or "switch" or "fan" or "input_boolean")
            {
                _switch = new ToggleButton { Style = (Style)owner.FindResource("HaSwitch"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                _switch.Click += (_, _) =>
                {
                    var on = _switch.IsChecked == true;
                    _ = owner.CallAsync(() => HaApi.Toggle(_e, on), on ? L.T("{0} turned on", _e.Name) : L.T("{0} turned off", _e.Name));
                };
                DockPanel.SetDock(_switch, Dock.Right);
                head.Children.Add(_switch);
            }
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
            titles.Children.Add(new TextBlock { Text = e.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            _state = new TextBlock { Style = (Style)owner.FindResource("MetaText"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            titles.Children.Add(_state);
            head.Children.Add(titles);
            stack.Children.Add(head);

            switch (e.Domain)
            {
                case "light" when e.Dimmable || e.BrightnessPercent is not null:
                case "media_player":
                {
                    var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
                    if (e.Domain == "media_player")
                    {
                        _playPause = SmallButton(owner, "GeoPlay", L.T("Play / pause"));
                        _playPause.Click += (_, _) => _ = owner.CallAsync(() => HaApi.MediaPlayPause(_e), L.T("Play / pause sent to {0}", _e.Name));
                        DockPanel.SetDock(_playPause, Dock.Left);
                        _playPause.Margin = new Thickness(0, 0, 10, 0);
                        row.Children.Add(_playPause);
                    }
                    _sliderValue = new TextBlock { Style = (Style)owner.FindResource("MonoMeta"), Width = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(_sliderValue, Dock.Right);
                    row.Children.Add(_sliderValue);
                    _slider = new Slider
                    {
                        Style = (Style)owner.FindResource("HaSlider"), Minimum = e.Domain == "light" ? 1 : 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = e.Domain == "light" ? L.T("Brightness") : L.T("Volume"),
                    };
                    _slider.ValueChanged += (_, _) => { if (_sliderValue is not null) _sliderValue.Text = $"{_slider.Value:0}%"; };
                    _slider.PreviewMouseLeftButtonUp += (_, _) => CommitSlider();
                    _slider.LostMouseCapture += (_, _) => CommitSlider();
                    row.Children.Add(_slider);
                    stack.Children.Add(row);
                    break;
                }
                case "cover":
                {
                    var row = new UniformGrid { Columns = 3, Margin = new Thickness(0, 12, 0, 0) };
                    foreach (var (action, label) in new[] { ("open", L.T("Open")), ("stop", L.T("Stop")), ("close", L.T("Close")) })
                    {
                        var b = new Button { Content = label, Style = (Style)owner.FindResource("GhostButton"), Height = 30, Margin = new Thickness(0, 0, action == "close" ? 0 : 6, 0) };
                        b.Click += (_, _) => _ = owner.CallAsync(() => HaApi.Cover(_e, action), $"{_e.Name}: {label}");
                        row.Children.Add(b);
                    }
                    stack.Children.Add(row);
                    break;
                }
                case "climate":
                {
                    var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
                    var minus = SmallButton(owner, null, L.T("Lower the target temperature"), "−");
                    var plus = SmallButton(owner, null, L.T("Raise the target temperature"), "+");
                    minus.Click += (_, _) => Nudge(-1);
                    plus.Click += (_, _) => Nudge(+1);
                    DockPanel.SetDock(minus, Dock.Left);
                    DockPanel.SetDock(plus, Dock.Left);
                    _target = new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, Width = 70, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(_target, Dock.Left);
                    row.Children.Add(minus);
                    row.Children.Add(_target);
                    row.Children.Add(plus);
                    _modes = new ComboBox { Height = 30, Margin = new Thickness(10, 0, 0, 0), MinWidth = 90 };
                    foreach (var m in e.HvacModes) _modes.Items.Add(new ComboBoxItem { Content = HvacLabel(m), Tag = m });
                    _modes.SelectionChanged += (_, _) =>
                    {
                        if (_updating || _modes.SelectedItem is not ComboBoxItem { Tag: string mode } || mode == _e.State) return;
                        _ = owner.CallAsync(() => HaApi.SetHvacMode(_e, mode), $"{_e.Name}: {HvacLabel(mode)}");
                    };
                    row.Children.Add(_modes);
                    stack.Children.Add(row);
                    break;
                }
                case "scene":
                case "script":
                {
                    var run = new Button { Style = (Style)owner.FindResource("SmallPillButton"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                    run.Content = e.Domain == "scene" ? L.T("Activate") : L.T("Run");
                    run.Click += (_, _) => _ = owner.CallAsync(() => HaApi.Activate(_e), L.T("{0} started", _e.Name));
                    stack.Children.Add(run);
                    break;
                }
                case "lock":
                {
                    var b = new Button { Style = (Style)owner.FindResource("SmallPillButton"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                    b.Click += (_, _) =>
                    {
                        var unlock = _e.State == "locked";
                        _ = owner.CallAsync(() => HaApi.Toggle(_e, unlock), unlock ? L.T("{0} unlocked", _e.Name) : L.T("{0} locked", _e.Name));
                    };
                    stack.Children.Add(b);
                    _playPause = b;
                    break;
                }
                case "sensor":
                case "binary_sensor":
                    _big = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                    stack.Children.Add(_big);
                    break;
            }
            Update(e);
        }

        private static Button SmallButton(HaDashboardView owner, string? geometry, string tip, string? text = null)
        {
            var b = new Button { Style = (Style)owner.FindResource("IconButton"), Width = 32, Height = 30, ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            if (geometry is not null)
            {
                var p = new System.Windows.Shapes.Path { Style = (Style)owner.FindResource("VectorIcon"), Data = owner.TryFindResource(geometry) as Geometry, Width = 11, Height = 11 };
                b.Content = p;
            }
            else b.Content = new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, -2, 0, 0) };
            return b;
        }

        private static string HvacLabel(string mode) => mode switch
        {
            "off" => L.T("Off"),
            "heat" => L.T("Heat"),
            "cool" => L.T("Cool"),
            "heat_cool" => L.T("Heat / cool"),
            "auto" => L.T("Auto"),
            "dry" => L.T("Dry"),
            "fan_only" => L.T("Fan only"),
            _ => mode,
        };

        private void Nudge(int direction)
        {
            var current = _e.TargetTemperature ?? _e.CurrentTemperature ?? 21;
            var target = current + direction * (_e.TemperatureStep <= 0 ? 0.5 : _e.TemperatureStep);
            _ = _owner.CallAsync(() => HaApi.SetTemperature(_e, target), L.T("{0}: target {1:0.#}°", _e.Name, target));
            if (_target is not null) _target.Text = string.Format(CultureInfo.CurrentCulture, "{0:0.#}°", Math.Clamp(target, _e.MinTemperature, _e.MaxTemperature));
        }

        private void CommitSlider()
        {
            if (_slider is null || _updating) return;
            var value = (int)Math.Round(_slider.Value);
            if (_e.Domain == "light")
            {
                if (_e.BrightnessPercent == value && _e.IsOn) return;
                _ = _owner.CallAsync(() => HaApi.SetBrightness(_e, value), L.T("{0}: brightness {1}%", _e.Name, value));
            }
            else
            {
                if (_e.VolumeLevel is { } v && (int)Math.Round(v * 100) == value) return;
                _ = _owner.CallAsync(() => HaApi.SetVolume(_e, value / 100.0), L.T("{0}: volume {1}%", _e.Name, value));
            }
        }

        public void Update(HaEntity e)
        {
            _e = e;
            _updating = true;
            try
            {
                var on = e.Domain switch
                {
                    "cover" => e.State is "open" or "opening",
                    "lock" => e.State == "unlocked",
                    "scene" or "script" => false,
                    "sensor" or "binary_sensor" => e.State == "on",
                    _ => e.IsOn,
                };
                if (on) _iconTile.SetResourceReference(Border.BackgroundProperty, "AccentGradientBrush");
                else _iconTile.SetResourceReference(Border.BackgroundProperty, "GlassStrongBrush");
                Root.Opacity = e.IsUnavailable ? 0.55 : 1;
                if (_switch is not null) { _switch.IsChecked = e.IsOn; _switch.IsEnabled = !e.IsUnavailable; }
                _state.Text = StateText(e);
                if (_slider is not null && !_slider.IsMouseCaptureWithin)
                {
                    _slider.Value = e.Domain == "light" ? e.BrightnessPercent ?? (e.IsOn ? 100 : 1) : Math.Round((e.VolumeLevel ?? 0) * 100);
                    if (_sliderValue is not null) _sliderValue.Text = e.Domain == "light" && !e.IsOn ? "—" : $"{_slider.Value:0}%";
                    _slider.IsEnabled = !e.IsUnavailable;
                }
                if (_target is not null)
                    _target.Text = e.TargetTemperature is { } t ? string.Format(CultureInfo.CurrentCulture, "{0:0.#}°", t) : "—";
                if (_modes is not null)
                    foreach (ComboBoxItem item in _modes.Items)
                        if ((string)item.Tag == e.State) _modes.SelectedItem = item;
                if (_big is not null) _big.Text = SensorText(e);
                if (e.Domain == "lock" && _playPause is not null) _playPause.Content = e.State == "locked" ? L.T("Unlock") : L.T("Lock");
            }
            finally
            {
                _updating = false;
            }
        }

        private static string SensorText(HaEntity e) => e.Domain == "binary_sensor"
            ? (e.DeviceClass, e.State) switch
            {
                (_, "unavailable" or "unknown") => L.T("Unavailable"),
                ("door" or "window" or "opening" or "garage_door", "on") => L.T("Open"),
                ("door" or "window" or "opening" or "garage_door", _) => L.T("Closed"),
                ("motion" or "occupancy" or "presence", "on") => L.T("Detected"),
                ("motion" or "occupancy" or "presence", _) => L.T("Clear"),
                (_, "on") => L.T("On"),
                _ => L.T("Off"),
            }
            : e.IsUnavailable ? L.T("Unavailable") : HaApi.DisplayState(e);

        private static string StateText(HaEntity e)
        {
            if (e.IsUnavailable) return L.T("Unavailable");
            return e.Domain switch
            {
                "light" => e.IsOn ? e.BrightnessPercent is { } b ? L.T("On · {0}%", b) : L.T("On") : L.T("Off"),
                "switch" or "fan" or "input_boolean" => e.IsOn ? L.T("On") : L.T("Off"),
                "cover" => (e.State switch
                {
                    "open" => L.T("Open"), "closed" => L.T("Closed"), "opening" => L.T("Opening…"), "closing" => L.T("Closing…"), _ => e.State,
                }) + (e.CoverPosition is { } p && e.State == "open" ? $" · {p}%" : ""),
                "climate" => e.CurrentTemperature is { } c ? L.T("Now {0:0.#}° · {1}", c, HvacLabel(e.State)) : HvacLabel(e.State),
                "media_player" => e.State switch
                {
                    "playing" => e.MediaTitle is { Length: > 0 } title ? L.T("Playing · {0}", title) : L.T("Playing"),
                    "paused" => L.T("Paused"), "idle" => L.T("Idle"), "off" => L.T("Off"), "on" => L.T("On"), _ => e.State,
                },
                "scene" => L.T("Scene"),
                "script" => e.State == "on" ? L.T("Running") : L.T("Script"),
                "lock" => e.State switch { "locked" => L.T("Locked"), "unlocked" => L.T("Unlocked"), _ => e.State },
                "binary_sensor" => e.DeviceClass is { } bdc ? DeviceClassLabel(bdc) : L.T("Sensor"),
                _ => e.DeviceClass is { } dc ? DeviceClassLabel(dc) : L.T("Sensor"),
            };
        }

        private static string DeviceClassLabel(string dc) => dc switch
        {
            "temperature" => L.T("Temperature"),
            "humidity" => L.T("Humidity"),
            "power" => L.T("Power"),
            "energy" => L.T("Energy"),
            "battery" => L.T("Battery"),
            "illuminance" => L.T("Light level"),
            "pressure" => L.T("Pressure"),
            "voltage" => L.T("Voltage"),
            "current" => L.T("Current"),
            "carbon_dioxide" => L.T("CO₂"),
            "door" => L.T("Door"),
            "window" => L.T("Window"),
            "motion" => L.T("Motion"),
            "occupancy" => L.T("Occupancy"),
            "moisture" => L.T("Leak"),
            "smoke" => L.T("Smoke"),
            _ => dc.Replace('_', ' '),
        };
    }
}
