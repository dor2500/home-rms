using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Printing;

namespace HomeRms.Controller.Views;

/// <summary>
/// The printer tab of a device session (Printer category): live status over IPP (SNMP fallback), supply gauges, trays,
/// queue, and printing files or a test page over IPP Print-Job. Only the user's own jobs can be cancelled, and every
/// cancel asks first.
/// </summary>
public partial class PrinterView : UserControl
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    private NetworkDeviceProfile? _profile;
    private Action? _save;
    private PrinterStatus? _status;
    private IReadOnlyList<PrintJobInfo> _jobs = [];
    private readonly DispatcherTimer _timer;
    private bool _refreshing;
    private bool _demo;
    private string? _file;
    private CancellationTokenSource? _cts;

    public event Action<string, PaletteTone>? StatusChanged;
    /// <summary>A fresh status was read from the printer (the controller feeds its low-ink / error alerts with it).</summary>
    public event Action<NetworkDeviceProfile, PrinterStatus>? StatusRead;

    public PrinterView()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = RefreshInterval };
        _timer.Tick += (_, _) => { if (IsVisible) _ = RefreshAsync(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _profile is not null && !_demo) { _timer.Start(); _ = RefreshAsync(); }
            else _timer.Stop();
        };
        L.LanguageChanged += () => { if (_status is not null) Render(); };
    }

    public bool IsOpen => _profile is not null;
    public PrinterStatus? Status => _status;

    public async Task OpenAsync(NetworkDeviceProfile profile, Action save)
    {
        Close();
        _profile = profile;
        _save = save;
        _demo = false;
        _cts = new CancellationTokenSource();
        LoadingPanel.Visibility = Visibility.Visible;
        MainPanel.Visibility = Visibility.Collapsed;
        if (IsVisible) _timer.Start();
        await RefreshAsync();
    }

    public void Close()
    {
        _cts?.Cancel();
        _timer.Stop();
        _profile = null;
        _status = null;
        _jobs = [];
        PrintOverlay.Visibility = Visibility.Collapsed;
    }

    // ==================== Status ====================

    public async Task RefreshAsync()
    {
        if (_profile is not { } p || _refreshing || _demo) return;
        _refreshing = true;
        var hadUri = p.PrinterUri;
        try
        {
            var status = await PrinterService.GetStatusAsync(p, _cts?.Token ?? default);
            if (!ReferenceEquals(p, _profile)) return;
            IReadOnlyList<PrintJobInfo> jobs = [];
            if (status?.Source == PrinterStatusSource.Ipp)
            {
                try
                {
                    using var ipp = await PrinterService.ConnectIppAsync(p);
                    if (ipp is not null) jobs = await ipp.GetJobsAsync();
                }
                catch (PrinterException) { /* some printers refuse Get-Jobs without a sign-in */ }
            }
            if (status is null)
            {
                ShowError(L.T("The printer answers neither IPP (port 631) nor SNMP. Check that it is on, or use its Web UI."));
                StatusChanged?.Invoke(L.T("{0} did not answer", p.DisplayTitle), PaletteTone.Danger);
            }
            else
            {
                _status = status;
                _jobs = jobs;
                ErrorText.Visibility = Visibility.Collapsed;
                Render();
                StatusRead?.Invoke(p, status);
            }
        }
        catch (Exception ex)
        {
            ShowError(PrinterService.Describe(ex));
        }
        finally
        {
            _refreshing = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            MainPanel.Visibility = Visibility.Visible;
            if (_profile is not null && hadUri != _profile.PrinterUri) _save?.Invoke();
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
        if (_status is null)
        {
            StateText.Text = L.T("Can't reach the printer");
            SetTone(PaletteTone.Danger);
        }
    }

    private void SetTone(PaletteTone tone)
    {
        StateTile.Background = Palette.Soft(tone);
        StateIcon.Stroke = Palette.Fg(tone == PaletteTone.Neutral ? PaletteTone.Info : tone);
    }

    private static PaletteTone ToneOf(PrinterStatus s) => s.State switch
    {
        PrinterState.Stopped => PaletteTone.Danger,
        _ when s.WorstSeverity == ReasonSeverity.Error => PaletteTone.Danger,
        _ when s.WorstSeverity == ReasonSeverity.Warning || s.Supplies.Any(x => x.Condition is SupplyCondition.Low or SupplyCondition.Empty) => PaletteTone.Warning,
        PrinterState.Printing => PaletteTone.Info,
        PrinterState.Unknown => PaletteTone.Neutral,
        _ => PaletteTone.Success,
    };

    private void Render()
    {
        if (_status is not { } s) return;
        StateText.Text = s.StateText;
        SetTone(ToneOf(s));
        var source = s.Source switch { PrinterStatusSource.Snmp => "SNMP", PrinterStatusSource.Ipp => "IPP", _ => "IPP" };
        ModelText.Text = string.Join(" · ", new[] { s.MakeAndModel, s.Location, L.T("via {0}", source), L.T("checked {0}", s.CheckedUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)) }
            .Where(x => !string.IsNullOrWhiteSpace(x)));

        // Reasons
        ReasonsPanel.Children.Clear();
        foreach (var r in s.Reasons.Where(r => r.Base is not ("none" or "power-save" or "sleep")).Take(6))
            ReasonsPanel.Children.Add(Chip(r.Text, r.Severity switch { ReasonSeverity.Error => PaletteTone.Danger, ReasonSeverity.Warning => PaletteTone.Warning, _ => PaletteTone.Info }));
        foreach (var a in s.Alerts.Take(3)) ReasonsPanel.Children.Add(Chip(a, PaletteTone.Info));
        if (ReasonsPanel.Children.Count == 0 && s.State is PrinterState.Idle or PrinterState.Printing)
            ReasonsPanel.Children.Add(Chip(L.T("No problems reported"), PaletteTone.Success));

        // Supplies
        SuppliesPanel.Children.Clear();
        foreach (var x in s.Supplies) SuppliesPanel.Children.Add(Gauge(x));
        NoSuppliesText.Visibility = s.Supplies.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var low = s.Supplies.Count(x => x.Condition is SupplyCondition.Low or SupplyCondition.Empty);
        SuppliesNote.Text = low > 0 ? L.T("{0} need(s) replacing soon", low) : s.Supplies.Count > 0 ? L.T("Low at {0}% or less", PrinterSupply.DefaultLowLevel) : "";
        SuppliesNote.Foreground = low > 0 ? Palette.Warning : Palette.TextMuted;

        // Trays
        TraysPanel.Children.Clear();
        foreach (var t in s.Trays) TraysPanel.Children.Add(TrayRow(t));
        NoTraysText.Visibility = s.Trays.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (s.Trays.Count == 0 && s.MediaReady.Count > 0)
        {
            NoTraysText.Text = L.T("Paper loaded: {0}", string.Join(", ", s.MediaReady.Select(MediaNames.Display).Distinct()));
        }
        PageCountText.Text = s.PageCount is { } pc ? pc.ToString("N0", CultureInfo.CurrentCulture) : "—";
        QueuedText.Text = (s.QueuedJobs ?? (s.Source == PrinterStatusSource.Ipp ? _jobs.Count(j => j.IsActive) : null))?.ToString(CultureInfo.CurrentCulture) ?? "—";

        // Queue
        JobsPanel.Children.Clear();
        var user = IppClient.DefaultUserName;
        foreach (var j in _jobs.Where(j => j.IsActive).Take(30)) JobsPanel.Children.Add(JobRow(j, j.IsMine(user)));
        NoJobsText.Visibility = JobsPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoJobsText.Text = s.Source == PrinterStatusSource.Snmp ? L.T("The queue is only available over IPP.") : L.T("No jobs waiting.");

        var canPrint = s.Source != PrinterStatusSource.Snmp && s.DocumentFormats.Count > 0;
        PrintBtn.IsEnabled = TestPageBtn.IsEnabled = CancelMineBtn.IsEnabled = canPrint;
        PrintBtn.ToolTip = canPrint ? L.T("Print a PDF, picture or text file") : L.T("Printing needs IPP (port 631), which this printer does not answer.");
        SourceText.Text = s.Source == PrinterStatusSource.Snmp
            ? L.T("Read over SNMP (read-only, community \"public\"). Printing and the queue need IPP.")
            : L.T("Read over IPP · {0}", s.PrinterUri ?? "");
    }

    // ---------------- Visual pieces ----------------

    private static Border Chip(string text, PaletteTone tone)
    {
        var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = Palette.Fg(tone), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Palette.Fg(tone), VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(label);
        return new Border { Child = row, Background = Palette.Soft(tone), CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 3, 12, 3), Margin = new Thickness(0, 0, 8, 6) };
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (hex is { Length: 7 } && hex[0] == '#' && int.TryParse(hex[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            return Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return fallback;
    }

    private static FrameworkElement Gauge(PrinterSupply s)
    {
        const double trackHeight = 118, trackWidth = 46;
        var color = ParseColor(s.DisplayColor, Color.FromRgb(120, 130, 150));
        var light = Color.FromArgb(255, (byte)Math.Min(255, color.R + 60), (byte)Math.Min(255, color.G + 60), (byte)Math.Min(255, color.B + 60));
        var fillBrush = new LinearGradientBrush(light, color, 90);
        var track = new Border { Width = trackWidth, Height = trackHeight, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), ClipToBounds = true };
        track.SetResourceReference(Border.BackgroundProperty, "SunkenBrush");
        track.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        var grid = new Grid();
        double fraction = s.HasPercent ? s.Percent / 100.0 : 1.0;
        var fill = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = Math.Max(s.HasPercent && s.Percent > 0 ? 6 : 0, (trackHeight - 6) * fraction),
            Margin = new Thickness(3),
            CornerRadius = new CornerRadius(11),
            Background = fillBrush,
            Opacity = s.HasPercent ? 1.0 : 0.35,
        };
        if (color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 70)
        {
            // Black ink / toner on a dark track: a light rim keeps the level readable in the dark theme
            fill.BorderThickness = new Thickness(1);
            fill.BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255));
        }
        grid.Children.Add(fill);
        if (!s.HasPercent)
        {
            var q = new TextBlock { Text = s.Level == -3 ? "✓" : "?", FontSize = 18, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            q.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            grid.Children.Add(q);
        }
        track.Child = grid;

        var percent = new TextBlock { Text = s.LevelText, FontSize = 15, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), FlowDirection = FlowDirection.LeftToRight };
        var name = new TextBlock
        {
            Text = s.Name, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 11.5, MaxHeight = 32, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0),
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var stack = new StackPanel { Width = 92, Margin = new Thickness(0, 0, 10, 10), ToolTip = $"{s.Name} · {s.LevelText}{(s.Type.Length > 0 ? " · " + s.Type : "")}" };
        stack.Children.Add(track);
        stack.Children.Add(percent);
        stack.Children.Add(name);
        if (s.Condition is SupplyCondition.Low or SupplyCondition.Empty)
        {
            var tone = s.Condition == SupplyCondition.Empty ? PaletteTone.Danger : PaletteTone.Warning;
            var badge = Chip(s.Condition == SupplyCondition.Empty ? L.T("Empty") : L.T("Low"), tone);
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badge.Margin = new Thickness(0, 4, 0, 0);
            stack.Children.Add(badge);
            percent.Foreground = Palette.Fg(tone);
        }
        return stack;
    }

    private static FrameworkElement TrayRow(PrinterTray t)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var head = new DockPanel();
        var level = new TextBlock { Text = t.LevelText, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight };
        level.Foreground = t.IsEmpty || t.Missing ? Palette.Danger : Palette.TextSecondary;
        DockPanel.SetDock(level, Dock.Right);
        head.Children.Add(level);
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (t.Media is { Length: > 0 } m)
        {
            var media = new TextBlock { Text = "· " + MediaNames.Display(m), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            media.SetResourceReference(StyleProperty, "MetaText");
            title.Children.Add(media);
        }
        head.Children.Add(title);
        panel.Children.Add(head);
        if (t.Percent is { } p)
        {
            var bar = new ProgressBar { Value = p, Maximum = 100, Height = 5, Margin = new Thickness(0, 6, 0, 0) };
            bar.SetResourceReference(StyleProperty, "ThinProgressBar");
            if (p <= 10) bar.Foreground = Palette.Warning;
            panel.Children.Add(bar);
        }
        return panel;
    }

    private FrameworkElement JobRow(PrintJobInfo j, bool mine)
    {
        var row = new Border { Padding = new Thickness(12, 8, 10, 8), CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 6) };
        row.SetResourceReference(Border.BackgroundProperty, "SunkenBrush");
        var dock = new DockPanel();
        if (mine)
        {
            var cancel = new Button { Content = L.T("Cancel"), Height = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(10, 0, 0, 0), Tag = j, VerticalAlignment = VerticalAlignment.Center };
            cancel.SetResourceReference(StyleProperty, "GhostButton");
            cancel.Click += OnCancelJobClick;
            DockPanel.SetDock(cancel, Dock.Right);
            dock.Children.Add(cancel);
        }
        var state = Chip(j.StateText, j.State == "processing" ? PaletteTone.Info : j.State == "processing-stopped" ? PaletteTone.Danger : PaletteTone.Neutral);
        state.Margin = new Thickness(10, 0, 0, 0);
        state.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(state, Dock.Right);
        dock.Children.Add(state);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = j.Name.Length > 0 ? j.Name : L.T("Job {0}", j.Id), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var meta = new TextBlock
        {
            Text = string.Join(" · ", new[]
            {
                "#" + j.Id.ToString(CultureInfo.InvariantCulture),
                j.User.Length > 0 ? (mine ? L.T("{0} (you)", j.User) : j.User) : "",
                j.Pages is { } pg && pg > 0 ? L.T("{0} page(s)", pg) : "",
                j.CreatedUtc is { } c ? c.ToLocalTime().ToString("t", CultureInfo.CurrentCulture) : "",
            }.Where(x => x.Length > 0)),
            Margin = new Thickness(0, 2, 0, 0),
        };
        meta.SetResourceReference(StyleProperty, "MetaText");
        text.Children.Add(meta);
        dock.Children.Add(text);
        row.Child = dock;
        return row;
    }

    // ==================== Actions ====================

    private bool Confirm(string text, string caption) =>
        RtlMessageBox.Show(Window.GetWindow(this)!, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private async void OnCancelJobClick(object sender, RoutedEventArgs e)
    {
        if (_profile is not { } p || (sender as FrameworkElement)?.Tag is not PrintJobInfo job || _demo) return;
        if (!Confirm(L.T("Cancel the print job \"{0}\"?", job.Name.Length > 0 ? job.Name : "#" + job.Id), L.T("Cancel print job"))) return;
        try
        {
            using var ipp = await PrinterService.ConnectIppAsync(p) ?? throw new PrinterException(PrinterErrorCode.Unreachable, "IPP");
            await ipp.CancelJobAsync(job.Id);
            LogBus.Publish(LogBus.Activity, "PRINTER", $"{p.DisplayTitle}: cancelled job {job.Id} ({job.Name}).");
            StatusChanged?.Invoke(L.T("Print job cancelled"), PaletteTone.Success);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(PrinterService.Describe(ex), PaletteTone.Danger);
        }
        await RefreshAsync();
    }

    private async void OnCancelMineClick(object sender, RoutedEventArgs e)
    {
        if (_profile is not { } p || _demo) return;
        if (!Confirm(L.T("Cancel every unfinished print job sent from this PC to {0}?", p.DisplayTitle), L.T("Cancel all my print jobs"))) return;
        try
        {
            using var ipp = await PrinterService.ConnectIppAsync(p) ?? throw new PrinterException(PrinterErrorCode.Unreachable, "IPP");
            var n = await ipp.CancelMyJobsAsync();
            LogBus.Publish(LogBus.Activity, "PRINTER", $"{p.DisplayTitle}: cancelled {n} job(s) of {ipp.UserName}.");
            StatusChanged?.Invoke(n == 0 ? L.T("No print jobs of yours were waiting.") : L.T("{0} print job(s) cancelled.", n), PaletteTone.Success);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(PrinterService.Describe(ex), PaletteTone.Danger);
        }
        await RefreshAsync();
    }

    private async void OnTestPageClick(object sender, RoutedEventArgs e)
    {
        if (_profile is not { } p || _status is not { } s || _demo) return;
        TestPageBtn.IsEnabled = false;
        TestPageText.Text = L.T("Sending…");
        try
        {
            using var ipp = await PrinterService.ConnectIppAsync(p) ?? throw new PrinterException(PrinterErrorCode.Unreachable, "IPP");
            var job = PrintRendering.PrepareTestPage(s, p.DisplayTitle, color: true);
            var id = await ipp.PrintAsync(job.Data, job.Format, new PrintSettings(), job.JobName, s);
            LogBus.Publish(LogBus.Activity, "PRINTER", $"{p.DisplayTitle}: test page sent (job {id}, {job.Format}).", PaletteTone.Success);
            StatusChanged?.Invoke(L.T("Test page sent (job {0}, {1}).", id, job.Description), PaletteTone.Success);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(PrinterService.Describe(ex), PaletteTone.Danger);
        }
        finally
        {
            TestPageBtn.IsEnabled = true;
            TestPageText.Text = L.T("Test page");
        }
        await RefreshAsync();
    }

    // ==================== Print dialog ====================

    private void OnPrintClick(object sender, RoutedEventArgs e) => OpenPrintDialog();

    public void OpenPrintDialog()
    {
        if (_status is not { } s) return;
        _file = null;
        FileText.Text = L.T("No file chosen");
        PrintPrinterText.Text = string.Join(" · ", new[] { _profile?.DisplayTitle, s.MakeAndModel }.Where(x => !string.IsNullOrWhiteSpace(x)));
        PlanText.Text = L.T("PDF, pictures (JPEG, PNG, BMP, GIF, TIFF) and plain text.");
        PlanIcon.Stroke = Palette.TextMuted;
        CopiesInput.Text = "1";
        ColorChip.IsEnabled = s.ColorSupported;
        ColorChip.IsChecked = s.ColorSupported;
        MonoChip.IsChecked = !s.ColorSupported;
        SidesPanel.Visibility = s.SupportsDuplex ? Visibility.Visible : Visibility.Collapsed;
        LongEdgeChip.Visibility = s.SidesSupported.Contains("two-sided-long-edge") ? Visibility.Visible : Visibility.Collapsed;
        ShortEdgeChip.Visibility = s.SidesSupported.Contains("two-sided-short-edge") ? Visibility.Visible : Visibility.Collapsed;
        OneSidedChip.IsChecked = true;
        FormatsText.Text = L.T("This printer accepts: {0}", string.Join(", ", s.DocumentFormats.Where(f => f != PrintPlanner.OctetStream).Select(PrintPlanner.FormatName).Distinct()));
        PrintError.Visibility = Visibility.Collapsed;
        PrintBusy.Visibility = Visibility.Collapsed;
        PrintGoBtn.IsEnabled = false;
        PrintOverlay.Visibility = Visibility.Visible;
        LocalizationService.TranslateTree(PrintOverlay);
    }

    private void OnChooseFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Choose a file to print"),
            Filter = L.T("Printable files") + "|*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.txt;*.log;*.csv;*.md;*.json;*.xml;*.ps|" + L.T("All files") + "|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        SetFile(dlg.FileName);
    }

    private void SetFile(string path)
    {
        if (_status is not { } s) return;
        _file = path;
        FileText.Text = Path.GetFileName(path);
        FileText.ToolTip = path;
        var kind = PrintPlanner.KindOf(path);
        var plan = PrintPlanner.Plan(kind, s.DocumentFormats);
        PlanText.Text = plan.CanPrint ? plan.Description : plan.Reason ?? "";
        PlanIcon.Stroke = plan.CanPrint ? Palette.Success : Palette.Warning;
        PlanIcon.Data = TryFindResource(plan.CanPrint ? "GeoCheckCircle" : "GeoAlert") as Geometry;
        PlanText.Foreground = plan.CanPrint ? Palette.TextSecondary : Palette.Warning;
        PrintGoBtn.IsEnabled = plan.CanPrint;
    }

    private int Copies => int.TryParse(CopiesInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, Math.Max(1, _status?.MaxCopies ?? 99)) : 1;

    private void OnCopiesMinusClick(object sender, RoutedEventArgs e) => CopiesInput.Text = Math.Max(1, Copies - 1).ToString(CultureInfo.InvariantCulture);
    private void OnCopiesPlusClick(object sender, RoutedEventArgs e) => CopiesInput.Text = Math.Min(Math.Max(1, _status?.MaxCopies ?? 99), Copies + 1).ToString(CultureInfo.InvariantCulture);

    private void OnCopiesChanged(object sender, TextChangedEventArgs e)
    {
        if (CopiesInput.Text.Length > 0 && !CopiesInput.Text.All(char.IsAsciiDigit)) CopiesInput.Text = new string(CopiesInput.Text.Where(char.IsAsciiDigit).ToArray());
    }

    private void OnPrintCancelClick(object sender, RoutedEventArgs e) => PrintOverlay.Visibility = Visibility.Collapsed;

    private string? SelectedSides =>
        SidesPanel.Visibility != Visibility.Visible || OneSidedChip.IsChecked == true ? null
        : LongEdgeChip.IsChecked == true ? "two-sided-long-edge"
        : ShortEdgeChip.IsChecked == true ? "two-sided-short-edge" : null;

    private async void OnPrintGoClick(object sender, RoutedEventArgs e)
    {
        if (_profile is not { } p || _status is not { } s || _file is null || _demo) return;
        PrintError.Visibility = Visibility.Collapsed;
        PrintGoBtn.IsEnabled = false;
        PrintBusy.Visibility = Visibility.Visible;
        try
        {
            var color = ColorChip.IsChecked == true && s.ColorSupported;
            var sides = SelectedSides;
            var job = await PrintRendering.PrepareFileAsync(_file, s, color, sides);
            using var ipp = await PrinterService.ConnectIppAsync(p) ?? throw new PrinterException(PrinterErrorCode.Unreachable, "IPP");
            var settings = new PrintSettings
            {
                Copies = Copies,
                ColorMode = s.ColorSupported ? (color ? "color" : "monochrome") : null,
                Sides = sides ?? (s.SupportsDuplex ? "one-sided" : null),
            };
            var id = await ipp.PrintAsync(job.Data, job.Format, settings, job.JobName, s);
            LogBus.Publish(LogBus.Activity, "PRINTER", $"{p.DisplayTitle}: printed {job.JobName} as {job.Format} (job {id}, {settings.Copies} copies).", PaletteTone.Success);
            StatusChanged?.Invoke(L.T("Sent {0} to {1} (job {2}).", job.JobName, p.DisplayTitle, id), PaletteTone.Success);
            PrintOverlay.Visibility = Visibility.Collapsed;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            PrintError.Text = ex is PrinterException pe && pe.Code is PrinterErrorCode.FormatNotSupported or PrinterErrorCode.BadInput ? pe.Message : PrinterService.Describe(ex);
            PrintError.Visibility = Visibility.Visible;
        }
        finally
        {
            PrintBusy.Visibility = Visibility.Collapsed;
            PrintGoBtn.IsEnabled = _file is not null;
        }
    }

    // ==================== Sample data (screenshots) ====================

    public void ShowDemo(NetworkDeviceProfile profile, PrinterStatus status, IReadOnlyList<PrintJobInfo> jobs)
    {
        Close();
        _demo = true;
        _profile = profile;
        _status = status;
        _jobs = jobs;
        LoadingPanel.Visibility = Visibility.Collapsed;
        MainPanel.Visibility = Visibility.Visible;
        ErrorText.Visibility = Visibility.Collapsed;
        Render();
        BodyScroll.ScrollToTop();
    }

    public void ShowDemoScrollToEnd() { UpdateLayout(); BodyScroll.ScrollToEnd(); }

    public void ShowDemoPrintDialog(string file, int copies, bool mono)
    {
        OpenPrintDialog();
        SetFile(file);
        FileText.ToolTip = null;
        CopiesInput.Text = copies.ToString(CultureInfo.InvariantCulture);
        if (mono) MonoChip.IsChecked = true;
        if (SidesPanel.Visibility == Visibility.Visible) LongEdgeChip.IsChecked = true;
    }
}
