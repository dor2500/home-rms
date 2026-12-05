using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

public partial class MainWindow
{
    private readonly AgentlessService _agentless = new();
    private readonly SshApplianceService _ssh = new();
    private readonly AlertCenterService _alerts = new();
    private Window? _detachedMonitorWindow;
    private CancellationTokenSource? _detachedMonitorCts;
    private int _selectedMonitorIndex; // -1 = All-in-One (every display side by side)
    private bool _suppressMonitorRestart;

    private MachineProfile? SelectedMachine => MachinesList.SelectedItem as MachineProfile;

    private void InitializeOverhaulServices()
    {
        AlertsListBox.ItemsSource = _alerts.Alerts;
        _alerts.AlertsChanged += RefreshAlertBadge;
        _alerts.AlertRaised += OnAlertRaised;
        RefreshAlertBadge();

        var t = _alerts.Thresholds;
        CpuThresholdBox.Text = t.CpuThresholdPercent.ToString("0");
        RamThresholdBox.Text = t.RamThresholdPercent.ToString("0");
        DiskThresholdBox.Text = t.DiskFreeMinPercent.ToString("0");
        TempThresholdBox.Text = t.TempThresholdC.ToString("0");

        AlertBlockedSiteCheck.IsChecked = t.AlertOnBlockedSite;
        AlertOfflineCheck.IsChecked = t.AlertOnOffline;
        AlertCpuCheck.IsChecked = t.AlertOnHighCpu;
        AlertRamCheck.IsChecked = t.AlertOnHighRam;
        AlertDiskCheck.IsChecked = t.AlertOnLowDisk;
        AlertTempCheck.IsChecked = t.AlertOnThermal;
        AlertAgentWarnCheck.IsChecked = t.AlertOnAgentWarning;
        AlertControllerUpdateCheck.IsChecked = t.AlertOnControllerUpdate;
        AlertPrinterCheck.IsChecked = t.AlertOnPrinter;

        AlertToastCheck.IsChecked = t.DesktopToastEnabled;
        AlertSoundCheck.IsChecked = t.SoundEnabled;
        AutoScanLanCheck.IsChecked = t.AutoScanLanEnabled;
        AutoScanIntervalBox.Text = Math.Clamp(t.AutoScanIntervalSeconds, 10, 3600).ToString();
        AutoConnectAlertsCheck.IsChecked = t.AutoConnectForAlerts;

        InitializeDeploy(); // MainWindow.Deploy.cs
    }

    private CancellationTokenSource? _toastHideCts;

    private void OnAlertRaised(AlertItem item)
    {
        if (_alerts.Thresholds.SoundEnabled)
        {
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        }
        var showToast = _alerts.Thresholds.DesktopToastEnabled ||
                        (item.Category == AlertCategory.ControllerUpdate && _alerts.Thresholds.AlertOnControllerUpdate);
        ShowTrayAlertBalloon(item);
        if (!showToast) return;

        AlertToastTitle.Text = $"{item.Title} — {item.EndpointName}";
        AlertToastTitle.Foreground = item.SeverityBrush;
        AlertToastDetail.Text = item.Detail;
        AlertToastBorder.Visibility = Visibility.Visible;

        _toastHideCts?.Cancel();
        _toastHideCts = new CancellationTokenSource();
        var ct = _toastHideCts.Token;
        _ = Task.Delay(6000, ct).ContinueWith(
            _ => Dispatcher.BeginInvoke(() => AlertToastBorder.Visibility = Visibility.Collapsed),
            ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void OnDismissAlertToastClick(object sender, RoutedEventArgs e)
    {
        _toastHideCts?.Cancel();
        AlertToastBorder.Visibility = Visibility.Collapsed;
    }

    private void RefreshAlertBadge()
    {
        Dispatcher.BeginInvoke(() =>
        {
            var count = _alerts.UnreadCount;
            AlertBadgeText.Text = count.ToString();
            AlertBadgeBorder.Background = count > 0 ? Themes.Palette.DangerSoft : Themes.Palette.NeutralSoft;
            AlertBadgeText.Foreground = count > 0 ? Themes.Palette.Danger : Themes.Palette.TextSecondary;
            if (OverviewAlertsPill is not null)
            {
                OverviewAlertsPill.Content = count == 1 ? "1 active alert" : $"{count} active alerts";
                OverviewAlertsPill.Foreground = count > 0 ? Themes.Palette.Danger : Themes.Palette.TextSecondary;
            }
            UpdateNavBadges(); // MainWindow.Shell.cs
        });
    }

    private void UpdateDynamicTabVisibility(MachineProfile? m)
    {
        if (m is null)
        {
            NavInventory.Visibility = Visibility.Visible;
            NavShell.Visibility = Visibility.Visible;
            NavDeploy.Visibility = Visibility.Visible;
            NavUpdates.Visibility = Visibility.Visible;
            NavSystem.Visibility = Visibility.Visible;
            NavWebUi.Visibility = Visibility.Collapsed;
            LaunchRdpBtn.Visibility = Visibility.Collapsed;
            UpdateSessionTab(); // MainWindow.Home.cs: the session tab follows the connection, not the selection
            return;
        }

        if (m.IsAppliance)
        {
            NavInventory.Visibility = Visibility.Collapsed;
            NavDeploy.Visibility = Visibility.Collapsed;
            NavUpdates.Visibility = Visibility.Collapsed;
            NavSystem.Visibility = Visibility.Collapsed;
            NavShell.Visibility = string.IsNullOrWhiteSpace(m.Username) && m.Kind is EndpointKind.HomeAssistant or EndpointKind.WebService
                ? Visibility.Collapsed : Visibility.Visible;
            NavLabelShell.Text = "SSH Terminal";
            NavWebUi.Visibility = Visibility.Visible;
            WebUiTitleText.Text = $"{m.DisplayTitle} — {m.ModeBadge}";
            WebUiUrlText.Text = $"http://localhost:{_centralHub.Port}/proxy/{m.Host}/";
            LaunchRdpBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            NavInventory.Visibility = Visibility.Visible;
            NavShell.Visibility = Visibility.Visible;
            NavLabelShell.Text = "PowerShell";
            NavDeploy.Visibility = Visibility.Visible;
            NavUpdates.Visibility = Visibility.Visible;
            NavSystem.Visibility = Visibility.Visible;
            NavWebUi.Visibility = string.IsNullOrWhiteSpace(m.WebUrl) ? Visibility.Collapsed : Visibility.Visible;
            LaunchRdpBtn.Visibility = m.IsAgentless ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSessionTab(); // MainWindow.Home.cs
    }

    // ---------------- Mobile Hub & Alert Center ----------------
    private void OnOpenMobileHubClick(object sender, RoutedEventArgs e)
    {
        var url = $"http://localhost:{_centralHub.Port}/"; // web console (the old /mobile page redirects here)
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { StatusText.Text = L.T("Web console URL: {0}", url); }
    }

    private void OnOpenAlertCenterClick(object sender, RoutedEventArgs e)
    {
        AlertDrawerOverlay.Visibility = Visibility.Visible;
    }

    private void OnCloseAlertCenterClick(object sender, RoutedEventArgs e)
    {
        AlertDrawerOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnAckAllAlertsClick(object sender, RoutedEventArgs e) => _alerts.AcknowledgeAll();
    private void OnClearAlertsClick(object sender, RoutedEventArgs e) => _alerts.ClearAll();

    private void OnSaveAlertThresholdsClick(object sender, RoutedEventArgs e)
    {
        var t = _alerts.Thresholds;
        // '.' or ',' as decimal separator, whatever the Windows region ("85,5" must not become 855).
        if (Util.UiParsing.TryParseDouble(CpuThresholdBox.Text, out var cpu)) t.CpuThresholdPercent = Math.Clamp(cpu, 10, 100);
        if (Util.UiParsing.TryParseDouble(RamThresholdBox.Text, out var ram)) t.RamThresholdPercent = Math.Clamp(ram, 10, 100);
        if (Util.UiParsing.TryParseDouble(DiskThresholdBox.Text, out var dsk)) t.DiskFreeMinPercent = Math.Clamp(dsk, 1, 90);
        if (Util.UiParsing.TryParseDouble(TempThresholdBox.Text, out var tmp)) t.TempThresholdC = Math.Clamp(tmp, 40, 115);

        t.AlertOnBlockedSite = AlertBlockedSiteCheck.IsChecked == true;
        t.AlertOnOffline = AlertOfflineCheck.IsChecked == true;
        t.AlertOnHighCpu = AlertCpuCheck.IsChecked == true;
        t.AlertOnHighRam = AlertRamCheck.IsChecked == true;
        t.AlertOnLowDisk = AlertDiskCheck.IsChecked == true;
        t.AlertOnThermal = AlertTempCheck.IsChecked == true;
        t.AlertOnAgentWarning = AlertAgentWarnCheck.IsChecked == true;
        t.AlertOnControllerUpdate = AlertControllerUpdateCheck.IsChecked == true;
        t.AlertOnPrinter = AlertPrinterCheck.IsChecked == true;

        t.DesktopToastEnabled = AlertToastCheck.IsChecked == true;
        t.SoundEnabled = AlertSoundCheck.IsChecked == true;
        t.AutoScanLanEnabled = AutoScanLanCheck.IsChecked == true;
        if (int.TryParse(AutoScanIntervalBox.Text, out var sec))
            t.AutoScanIntervalSeconds = Math.Clamp(sec, 10, 3600);
        AutoScanIntervalBox.Text = t.AutoScanIntervalSeconds.ToString();
        t.AutoConnectForAlerts = AutoConnectAlertsCheck.IsChecked == true;

        _alerts.SaveThresholds();
        ConfigureAutoScanTimer();
        AddActivity("ALERT", "Alert Center settings saved.");
        StatusText.Text = L.T("Alert settings updated.");
    }

    // ---------------- Multi-Monitor 3 Modes & Agentless RDP ----------------
    private async void OnQuickMonitorSwitchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out var idx)) return;
        if (idx >= 0 && idx < MonitorCombo.Items.Count)
        {
            // This handler restarts the stream itself: the combo's own restart would start a second one.
            _suppressMonitorRestart = true;
            try { MonitorCombo.SelectedIndex = idx; }
            finally { _suppressMonitorRestart = false; }
        }
        _selectedMonitorIndex = idx;

        if (_streamCts is not null)
        {
            StopStream();
            await Task.Delay(120);
            await StartStreamCoreAsync();
        }
        StatusText.Text = idx == -1 ? L.T("All-in-One multi-monitor view selected.") : L.T("Switched to Display {0}.", idx + 1);
    }

    private void OnDetachSecondMonitorClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMachine is { IsAgentless: true } am)
        {
            _agentless.LaunchRdpSession(am, multimon: true);
            return;
        }

        if (_detachedMonitorWindow is not null)
        {
            CloseDetachedMonitor();
            return;
        }

        if (_conn is null)
        {
            StatusText.Text = L.T("Connect to an Agent endpoint first to detach Screen 2.");
            return;
        }

        var hasSecondMonitor = SystemParameters.VirtualScreenWidth > SystemParameters.PrimaryScreenWidth + 100;
        var img = new Image { Stretch = Stretch.Uniform };
        var win = new Window
        {
            Title = L.T("Home RMS — Screen 2 ({0})", SelectedMachine?.DisplayTitle),
            Background = Themes.Palette.Get("StreamCanvasBrush"),
            Width = 1280,
            Height = 720,
            Left = hasSecondMonitor ? SystemParameters.PrimaryScreenWidth + 40 : 80,
            Top = 40,
            WindowStyle = hasSecondMonitor ? WindowStyle.None : WindowStyle.SingleBorderWindow,
            WindowState = hasSecondMonitor ? WindowState.Maximized : WindowState.Normal,
            Content = img,
        };
        var cts = new CancellationTokenSource();
        _detachedMonitorCts = cts;
        _detachedMonitorWindow = win;
        win.Closed += (_, _) =>
        {
            cts.Cancel();
            if (ReferenceEquals(_detachedMonitorWindow, win)) _detachedMonitorWindow = null;
        };
        win.Show();

        var conn = _conn;
        // Same preset as the main view, but full frames at native size (GDI capture: at most 30 fps)
        var settings = CurrentStreamSettings();
        var request = StreamPresets.ToRequest(settings with { Fps = Math.Min(settings.Fps, 30), MaxWidth = 0 },
            Environment.UserName, monitorIndex: 1, supportsTiles: false);
        var slot = new DetachedFrameSlot();
        _ = Task.Run(async () =>
        {
            try
            {
                using var call = conn.Client.StreamScreen(request, cancellationToken: cts.Token);

                while (await call.ResponseStream.MoveNext(cts.Token))
                {
                    var jpeg = call.ResponseStream.Current.Jpeg;
                    if (jpeg.IsEmpty) continue;

                    // Decode on this worker thread (frozen bitmaps can cross to the UI thread)...
                    BitmapSource bmp;
                    try
                    {
                        using var ms = new MemoryStream(jpeg.ToByteArray(), writable: false);
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.StreamSource = ms;
                        bi.EndInit();
                        bi.Freeze();
                        bmp = bi;
                    }
                    catch (Exception decodeEx) when (decodeEx is not OperationCanceledException)
                    {
                        continue; // one corrupt frame: wait for the next one
                    }

                    // ...and paint latest-frame-wins: at most one paint is queued on the dispatcher; frames that
                    // arrive while it waits replace each other instead of piling up.
                    Interlocked.Exchange(ref slot.Latest, bmp);
                    if (Interlocked.CompareExchange(ref slot.PaintQueued, 1, 0) != 0) continue;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        Volatile.Write(ref slot.PaintQueued, 0);
                        var latest = Interlocked.Exchange(ref slot.Latest, null);
                        if (latest is not null && !cts.IsCancellationRequested) img.Source = latest;
                    });
                }
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                LogBus.Publish(LogBus.Activity, "SCREEN 2", $"Detached second-monitor stream stopped: {AgentErrors.Describe(ex)}", Themes.PaletteTone.Warning);
            }
            catch
            {
                // Window closed / console locked / disconnected: the stream was cancelled on purpose.
            }
        }, cts.Token);
    }

    /// <summary>Hand-off between the detached-window stream worker and the UI thread.</summary>
    private sealed class DetachedFrameSlot
    {
        public BitmapSource? Latest;
        public int PaintQueued;
    }

    /// <summary>Stops the detached "Screen 2" stream and closes its window (Disconnect, toggle, lock).</summary>
    private void CloseDetachedMonitor()
    {
        _detachedMonitorCts?.Cancel();
        _detachedMonitorCts = null;
        var win = _detachedMonitorWindow;
        _detachedMonitorWindow = null;
        try { win?.Close(); }
        catch (InvalidOperationException) { /* already closing */ }
    }

    private void OnLaunchAgentlessRdpClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMachine is not { IsAgentless: true } m) return;
        _agentless.LaunchRdpSession(m, m.UseRdpMultimon);
        AddActivity("RDP", $"Launched RDP session to {m.Host} (multimon={m.UseRdpMultimon})");
    }

    // ---------------- Endpoint Drawer: Dual Mode / Appliances / Prep Script ----------------
    private void OnEndpointKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EndpointKindCombo?.SelectedItem is not ComboBoxItem item) return;
        var tag = item.Tag?.ToString() ?? "WindowsAgent";
        var isAgent = tag == "WindowsAgent";
        var isAgentless = tag == "WindowsAgentless";
        var isAppliance = !isAgent && !isAgentless;

        if (CredentialsPanel is not null)
            CredentialsPanel.Visibility = isAgent ? Visibility.Collapsed : Visibility.Visible;
        if (SshFieldsGrid is not null)
            SshFieldsGrid.Visibility = tag is "Linux" or "Nas" ? Visibility.Visible : Visibility.Collapsed;
        if (WebUrlPanel is not null)
            WebUrlPanel.Visibility = isAppliance ? Visibility.Visible : Visibility.Collapsed;
        if (AgentlessActionsGrid is not null)
            AgentlessActionsGrid.Visibility = isAgentless ? Visibility.Visible : Visibility.Collapsed;
        if (UseMultimonCheck is not null)
            UseMultimonCheck.Visibility = isAgentless ? Visibility.Visible : Visibility.Collapsed;

        if (PortBox is not null)
        {
            if (isAgentless && PortBox.Text == "7443") PortBox.Text = "5985";
            else if (tag == "HomeAssistant" && PortBox.Text == "7443") PortBox.Text = "8123";
            else if (tag == "Linux" && PortBox.Text == "7443") PortBox.Text = "22";
            else if (isAgent && PortBox.Text is "5985" or "8123" or "22") PortBox.Text = "7443";
        }
    }

    private void OnCopyPrepScriptClick(object sender, RoutedEventArgs e)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "Prepare-AgentlessHost.ps1"));
        var cmd = File.Exists(path)
            ? $"powershell -ExecutionPolicy Bypass -File \"{path}\""
            : "irm https://raw.githubusercontent.com/dor2500/home-rms/master/tools/Prepare-AgentlessHost.ps1 | iex";
        Clipboard.SetText(cmd);
        StatusText.Text = L.T("Copied Agentless Prep Script command to clipboard.");
    }

    private async void OnInstallAgentRemotelyClick(object sender, RoutedEventArgs e)
    {
        var m = BuildProfileFromDrawer();
        if (string.IsNullOrWhiteSpace(m.Host) || string.IsNullOrWhiteSpace(m.Username))
        {
            StatusText.Text = L.T("Enter Host and WinRM Admin Username/Password first.");
            return;
        }
        StatusText.Text = L.T("Installing Home RMS Agent remotely on {0}...", m.Host);
        var fp = AboutFingerprintBox?.Text ?? "";
        var (ok, msg) = await _agentless.InstallAgentRemotelyAsync(m, fp, line => AddActivity("DEPLOY", line));
        StatusText.Text = msg;
        if (ok)
        {
            EndpointKindCombo.SelectedIndex = 0; // Switch to Agent (mTLS)
            PortBox.Text = "7443";
        }
    }

    private MachineProfile BuildProfileFromDrawer()
    {
        var tag = (EndpointKindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "WindowsAgent";
        var kind = Enum.TryParse<EndpointKind>(tag, out var k) ? k : EndpointKind.WindowsAgent;
        var p = new MachineProfile
        {
            Name = NameBox.Text.Trim(),
            Host = HostBox.Text.Trim(),
            Port = int.TryParse(PortBox.Text.Trim(), out var port) ? port : 7443,
            MacAddress = MacBox.Text.Trim(),
            Kind = kind,
            Username = UsernameBox.Text.Trim(),
            SshPort = int.TryParse(SshPortBox.Text.Trim(), out var sp) ? sp : 22,
            SshKeyPath = SshKeyBox.Text.Trim(),
            WebUrl = WebUrlBox.Text.Trim(),
            UseRdpMultimon = UseMultimonCheck.IsChecked == true,
        };
        if (!string.IsNullOrEmpty(EndpointPasswordBox.Password))
            p.SetPlainPassword(EndpointPasswordBox.Password);
        return p;
    }

    // Winget catalog, packs, import, queue and deployment live in MainWindow.Deploy.cs.

    // ---------------- Reverse-Proxied Web UI & Appliance Health ----------------
    private void OnOpenProxiedWebUiClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMachine is null) return;
        var url = $"http://localhost:{_centralHub.Port}/proxy/{SelectedMachine.Host}/";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void OnRefreshApplianceHealthClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMachine is null) return;
        ApplianceMetricsText.Text = L.T("Probing {0}...", SelectedMachine.Host);
        var m = await _ssh.ProbeAsync(SelectedMachine);
        SelectedMachine.IsOnline = m.Online;
        SelectedMachine.LatencyMs = m.LatencyMs;
        SelectedMachine.CpuPercent = m.CpuPercent;
        SelectedMachine.RamPercent = m.RamPercent;
        SelectedMachine.StatusLabel = m.StatusText;
        ApplianceMetricsText.Text =
            $"Status:   {m.StatusText} ({m.LatencyMs} ms)\n" +
            $"CPU:      {m.CpuPercent:0.0}%\n" +
            $"RAM:      {m.RamPercent:0.0}%\n" +
            $"Disk:     {m.DiskSummary}\n" +
            $"Services: {m.ServicesSummary}";
    }

    // ---------------- Optional 2FA Backup Codes ----------------
    private void OnRegenerateBackupCodesClick(object sender, RoutedEventArgs e)
    {
        var cfg = TwoFactorStore.LoadController() with
        {
            BackupCodes = TwoFactorStore.GenerateBackupCodes(),
            RememberDays = int.TryParse(RememberDaysBox.Text, out var d) ? Math.Clamp(d, 1, 365) : 30,
        };
        TwoFactorStore.SaveController(cfg);
        AboutBackupCodesBox.Text = string.Join("   ", cfg.BackupCodes ?? []);
        StatusText.Text = L.T("Generated 8 new one-time 2FA backup codes.");
    }
}
