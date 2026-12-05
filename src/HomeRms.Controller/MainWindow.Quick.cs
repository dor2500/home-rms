using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Controller.Views;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Printing;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller;

/// <summary>
/// Quick actions from Home tiles (devices and TVs) and the printer monitor: every few minutes the saved printers are
/// read (IPP, else SNMP; read-only) and low ink, empty trays, jams and other errors are raised once per change in the
/// alert center (Printers category). The open printer's own refreshes feed the same tracker.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan PrinterCheckInterval = TimeSpan.FromMinutes(5);
    private readonly PrinterAlertTracker _printerAlerts = new();
    private DispatcherTimer? _printerTimer;
    private bool _printerCheckRunning;

    private void InitializeQuickActions()
    {
        DeviceView.PrinterStatusRead += OnPrinterStatusRead;
        foreach (var d in _devices.Where(d => d.IsPrinter)) _printerAlerts.Restore(d.Id, d.PrinterAlertState);
        if (IsScreenshotRun) return;
        _printerTimer = new DispatcherTimer { Interval = PrinterCheckInterval };
        _printerTimer.Tick += (_, _) => _ = CheckPrintersAsync();
        _printerTimer.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _ = CheckPrintersAsync());
        Closed += (_, _) => _printerTimer?.Stop();
    }

    // ---------------- Device tiles ----------------
    private void OnDeviceTileQuickOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || sender is not MenuItem item || DeviceTile(sender) is not { } device) return;
        DeviceSessionView.FillQuickMenu(item.Items, device,
            action => RunDeviceQuickFromTile(device, view => view.RunQuickActionAsync(action)),
            command => RunDeviceQuickFromTile(device, view => view.RunCustomAsync(command)),
            kind => RunDeviceQuickFromTile(device, view => { view.OpenEditor(kind); return Task.CompletedTask; }));
        LocalizationService.TranslateTree(item);
    }

    /// <summary>Opens the device's tab (the result panel lives there), then runs the action once the tab is shown.</summary>
    private void RunDeviceQuickFromTile(NetworkDeviceProfile device, Func<DeviceSessionView, Task> run)
    {
        if (!ReferenceEquals(DeviceView.Profile, device)) OpenDevice(device);
        else NavDevice.IsChecked = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _ = run(DeviceView));
    }

    // ---------------- TV tiles ----------------
    private void OnTvTileStatusClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is { } tv) _ = RunTvQuickAsync(tv, L.T("Status"), null, async d =>
        {
            var info = await d.GetInfoAsync();
            var model = info.Model ?? info.Product ?? tv.Model;
            return string.IsNullOrWhiteSpace(model) ? L.T("{0} is on and answering.", tv.DisplayTitle) : L.T("{0} is on and answering ({1}).", tv.DisplayTitle, model);
        });
    }

    private void OnTvTileScreenOffClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is { } tv) _ = RunTvQuickAsync(tv, L.T("Screen off"),
            L.T("Turn off the screen of {0}? Sound keeps playing; press any button on its remote to turn the screen back on.", tv.DisplayTitle),
            async d => { await d.ScreenOffAsync(); return L.T("The screen of {0} is off.", tv.DisplayTitle); });
    }

    private void OnTvTilePowerOffClick(object sender, RoutedEventArgs e)
    {
        if (TvTile(sender) is { } tv) _ = RunTvQuickAsync(tv, L.T("Power off"),
            L.T("Turn off {0}? Whatever is playing stops.", tv.DisplayTitle),
            async d => { await d.PowerOffAsync(); return L.T("{0} was turned off.", tv.DisplayTitle); });
    }

    /// <summary>
    /// A TV action without opening the remote: reuses the open remote's connection, else connects with the stored
    /// pairing key just for this. A TV that asks to be paired is left alone (open the remote to pair).
    /// </summary>
    private async Task RunTvQuickAsync(TvProfile tv, string title, string? confirm, Func<ITvDriver, Task<string>> run)
    {
        if (confirm is not null &&
            RtlMessageBox.Show(this, confirm, L.T("Confirm"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        StatusText.Text = $"{tv.DisplayTitle}: {title}…";
        string text;
        var ok = false;
        try
        {
            if (TvView.DriverFor(tv) is { } live) { text = await run(live); ok = true; }
            else if (!tv.IsPaired) text = L.T("{0} is not paired yet: open its remote once to pair.", tv.DisplayTitle);
            else
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await using var driver = TvDrivers.Create(tv.Brand, tv.Host, tv.GetSecret());
                driver.PairingRequested += _ => cts.Cancel(); // never prompt on the TV from a tile
                await driver.ConnectAsync(null, cts.Token);
                text = await run(driver);
                ok = true;
            }
        }
        catch (OperationCanceledException)
        {
            text = L.T("{0} asked to be paired again, or did not answer: open its remote.", tv.DisplayTitle);
        }
        catch (Exception ex)
        {
            text = TvRemoteView.Describe(ex);
        }
        StatusText.Text = text;
        AddActivity("QUICK", $"{tv.DisplayTitle}: {title} — {(ok ? "OK" : "failed")}: {text}");
    }

    // ---------------- Printer alerts ----------------
    private async Task CheckPrintersAsync()
    {
        if (_printerCheckRunning || !_alerts.Thresholds.AlertOnPrinter) return;
        var printers = _devices.Where(d => d.IsPrinter).ToList();
        if (printers.Count == 0) return;
        _printerCheckRunning = true;
        try
        {
            foreach (var p in printers)
            {
                if (ReferenceEquals(DeviceView.Profile, p) && DeviceView.IsPrinterOpen) continue; // its tab refreshes itself
                PrinterStatus? status = null;
                try { status = await PrinterService.GetStatusAsync(p); }
                catch { /* off or unreachable: the online dot already says so */ }
                if (status is not null) OnPrinterStatusRead(p, status);
            }
        }
        finally { _printerCheckRunning = false; }
    }

    private void OnPrinterStatusRead(NetworkDeviceProfile printer, PrinterStatus status)
    {
        if (IsScreenshotRun) return;
        var raised = _printerAlerts.Update(printer.Id, printer.DisplayTitle, status);
        foreach (var a in raised)
            _alerts.Raise(printer.DisplayTitle, printer.Host, a.Critical ? AlertSeverity.Critical : AlertSeverity.Warning, a.Title, a.Detail,
                cooldownMinutes: 0, category: AlertCategory.Printer);
        var snapshot = _printerAlerts.Snapshot(printer.Id);
        if (snapshot != printer.PrinterAlertState)
        {
            printer.PrinterAlertState = snapshot;
            SaveDevices();
        }
    }
}
