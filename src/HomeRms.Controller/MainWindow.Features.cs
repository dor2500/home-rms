using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Views;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

/// <summary>
/// v2.1 feature views (file manager, services &amp; tasks, script library, live telemetry, power bar).
/// Each view is a self-contained UserControl under Views\; this partial only wires them into the
/// shell (host ContentControls + nav RadioButtons declared in MainWindow.xaml).
/// </summary>
public partial class MainWindow
{
    private AgentConnectionPool _pool = null!;
    private TelemetryHub _telemetry = null!;
    private AgentEventWatcher _eventWatcher = null!;
    private ScriptExecutor _scriptExecutor = null!;
    private FeatureContext _features = null!;
    private DispatcherTimer? _telemetrySyncTimer;
    private DispatcherTimer? _autoScanTimer;

    private readonly TelemetryOverviewView _telemetryView = new();
    private readonly FileManagerView _fileManagerView = new();
    private readonly ServicesTasksView _servicesView = new();
    private readonly ScriptLibraryView _scriptLibraryView = new();
    private readonly HostsBlockerView _hostsView = new();
    private readonly AiAgentView _aiAgentView = new();
    private readonly EndpointActionBar _fleetActionBar = new();

    private void InitializeFeatureViews()
    {
        _pool = new AgentConnectionPool { TwoFactorPrompt = PromptAgent2FaAsync };
        _telemetry = new TelemetryHub(_pool, _alerts, Dispatcher);
        _telemetry.SampleReceived += OnTelemetrySample;
        _eventWatcher = new AgentEventWatcher(_pool, _alerts, AddActivity, Dispatcher);
        _scriptExecutor = new ScriptExecutor(_pool, _agentless, Dispatcher);
        _features = new FeatureContext
        {
            Machines = _machines,
            Pool = _pool,
            Alerts = _alerts,
            Agentless = _agentless,
            Telemetry = _telemetry,
            Scripts = _scriptExecutor,
            Log = AddActivity,
            SaveMachines = () => MachineStore.Save(_machines),
            FocusedEndpoint = () => _connectedProfile ?? SelectedMachine,
            SelectedEndpoints = SelectedFleetEndpoints,
            OpenAiDiagnose = OpenAiDiagnose,
        };

        // Browser web console (Central Hub /api/v2): same pairing-aware pool, live telemetry, winget index.
        _centralHub.Console = new HubConsoleServices
        {
            Pool = _pool,
            WingetIndex = _wingetIndex,
            AllowWingetIndexRefresh = true,
            Telemetry = m => Dispatcher.Invoke(() => _telemetry.Find(m) is { } et ? WebTelemetry.From(et) : null,
                System.Windows.Threading.DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromSeconds(3)),
            // TODO(UpgradeAll): set UpgradeAll = (m, log, ct) => ... once the UpgradeAll RPC client is merged.
        };

        _telemetryView.Initialize(_features);
        _fileManagerView.Initialize(_features);
        _servicesView.Initialize(_features);
        _scriptLibraryView.Initialize(_features);
        _hostsView.Initialize(_features);
        _aiAgentView.Initialize(_features, NavigateFromAiAgent, ProbeAllMachinesAsync);
        _fleetActionBar.Context = _features;
        _fleetActionBar.TargetsProvider = SelectedFleetEndpoints;

        TelemetryHost.Content = _telemetryView;
        FilesHost.Content = _fileManagerView;
        ServicesHost.Content = _servicesView;
        ScriptsHost.Content = _scriptLibraryView;
        HostsHost.Content = _hostsView;
        AiAgentHost.Content = _aiAgentView;
        FleetPowerHost.Content = _fleetActionBar;

        // Telemetry & agent-event streams follow the fleet's online state (probes run on their own schedule).
        _telemetrySyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _telemetrySyncTimer.Tick += (_, _) =>
        {
            _telemetry.Sync(_machines);
            _eventWatcher.Sync(_machines);
        };
        _telemetrySyncTimer.Start();
        _machines.CollectionChanged += OnMachinesChangedForFeatures;

        ConfigureAutoScanTimer();

        Closed += (_, _) =>
        {
            _telemetrySyncTimer?.Stop();
            _autoScanTimer?.Stop();
            _telemetry.Dispose();
            _eventWatcher.Dispose();
            _pool.Dispose();
        };
    }

    private void OnMachinesChangedForFeatures(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _telemetry.Sync(_machines);
        _eventWatcher.Sync(_machines);
    }

    private void ConfigureAutoScanTimer()
    {
        _autoScanTimer?.Stop();
        if (IsScreenshotRun || !_alerts.Thresholds.AutoScanLanEnabled) return;

        var sec = Math.Clamp(_alerts.Thresholds.AutoScanIntervalSeconds, 10, 3600);
        _autoScanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(sec) };
        _autoScanTimer.Tick += async (_, _) => await AutoScanAndConnectForAlertsAsync();
        _autoScanTimer.Start();
    }

    private void OnTelemetrySample()
    {
        foreach (var et in _telemetry.Endpoints.Where(t => t.IsLive))
        {
            et.Profile.LastSeenUtc = et.LastSampleUtc;
            et.Profile.UptimeSeconds = et.UptimeSeconds;
        }
        RecordTrendSample(throttled: true);
        UpdateOverviewMetrics();
    }

    /// <summary>All endpoints selected in the Endpoints card grid (multi-select).</summary>
    private IReadOnlyList<MachineProfile> SelectedFleetEndpoints()
    {
        var list = MachinesList.SelectedItems.OfType<MachineProfile>().ToList();
        if (list.Count == 0 && SelectedMachine is { } m) list.Add(m);
        return list;
    }

    /// <summary>Shows / hides the feature views; called at the end of <c>OnNavTabChanged</c>.</summary>
    private void UpdateFeatureViewVisibility()
    {
        if (FilesHost is null || ServicesHost is null || ScriptsHost is null || HostsHost is null || AiAgentHost is null) return;
        Show(FilesHost, NavFiles.IsChecked == true, _fileManagerView.OnShown);
        Show(ServicesHost, NavServices.IsChecked == true, _servicesView.OnShown);
        Show(ScriptsHost, NavScripts.IsChecked == true, _scriptLibraryView.OnShown);
        Show(HostsHost, NavHosts.IsChecked == true, _hostsView.OnShown);
        Show(AiAgentHost, NavAiAgent.IsChecked == true, _aiAgentView.OnShown);

        static void Show(ContentControl host, bool visible, Action onShown)
        {
            var was = host.Visibility == Visibility.Visible;
            host.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible && !was) onShown();
        }
    }

    private void UpdateFeatureNavLabels()
    {
        var vis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        NavLabelFiles.Visibility = vis;
        NavLabelServices.Visibility = vis;
        NavLabelHosts.Visibility = vis;
        NavLabelScripts.Visibility = vis;
        NavLabelAiAgent.Visibility = vis;
    }

    private void OpenAiDiagnose(MachineProfile? target, AiDiagnosticFocus focus, bool scanAll)
    {
        NavAiAgent.IsChecked = true;
        _ = _aiAgentView.DiagnoseFromOutsideAsync(target, focus, scanAll);
    }

    private void OnHeaderAiClick(object sender, RoutedEventArgs e)
    {
        var target = _connectedProfile ?? SelectedMachine;
        if (target is not null && !target.IsOnline && !target.IsConnected)
            OpenAiDiagnose(target, AiDiagnosticFocus.Full, false);
        else
            NavAiAgent.IsChecked = true;
    }

    private void OnInventoryAiAnalyzeClick(object sender, RoutedEventArgs e)
        => OpenAiDiagnose(_connectedProfile ?? SelectedMachine, AiDiagnosticFocus.Performance, false);

    private void OnShellAiErrorsClick(object sender, RoutedEventArgs e)
        => OpenAiDiagnose(_connectedProfile ?? SelectedMachine, AiDiagnosticFocus.Events, false);

    private void NavigateFromAiAgent(string tab, MachineProfile? target)
    {
        if (target is not null)
        {
            MachinesList.SelectedItem = target;
        }
        switch (tab)
        {
            case "Fleet": NavFleet.IsChecked = true; break;
            case "Services": NavServices.IsChecked = true; break;
            case "Shell": NavShell.IsChecked = true; break;
            case "Desktop": NavDesktop.IsChecked = true; break;
            case "Files": NavFiles.IsChecked = true; break;
        }
    }

    /// <summary>Interactive 2FA pairing prompt for the feature views (reuses the connect overlay).</summary>
    private Task<string?> PromptAgent2FaAsync(string target) =>
        Dispatcher.InvokeAsync(async () =>
        {
            if (IsConsoleLocked) return null; // never prompt over the lock screen
            _agent2FaTcs?.TrySetResult(null); // a superseded prompt must not hang its caller
            _agent2FaTcs = new TaskCompletionSource<string?>();
            Agent2FaCodeBox.Text = "";
            AgentPairPromptText.Text = L.T("Enter the 6-digit 2FA code shown on {0} to pair and pin this Controller:", target);
            AgentPair2FaOverlay.Visibility = Visibility.Visible;
            Agent2FaCodeBox.Focus();
            return await _agent2FaTcs.Task;
        }).Task.Unwrap();

    /// <summary>Mass Run: the broadcast command runs through the Script Library executor (pairing-aware, max 4 in parallel).</summary>
    private async Task MassRunAsync(string command)
    {
        var targets = _machines.Where(m => (m.IsOnline || m.IsConnected) && (m.IsWindows || m.IsLinuxAgent)).ToList();
        if (targets.Count == 0)
        {
            AddActivity("MASS RUN", "No online Windows or Linux agent endpoints found. Run Scan LAN first.");
            return;
        }

        // The same command line runs with PowerShell on Windows and with bash on Linux agents.
        var linux = targets.Where(m => m.IsLinuxAgent).ToList();
        var windows = targets.Except(linux).ToList();
        AddActivity("MASS RUN", $"Executing on {targets.Count} online endpoint(s) ({windows.Count} PowerShell, {linux.Count} bash): {command}");
        var (winRuns, winDone) = _scriptExecutor.Start(windows, ScriptShell.PowerShell, command, "Mass Run",
            TimeSpan.FromMinutes(3), CancellationToken.None);
        var (linuxRuns, linuxDone) = _scriptExecutor.Start(linux, ScriptShell.Bash, command, "Mass Run",
            TimeSpan.FromMinutes(3), CancellationToken.None);
        await Task.WhenAll(winDone, linuxDone);
        var runs = winRuns.Concat(linuxRuns).ToList();
        foreach (var r in runs)
        {
            if (r.State == ScriptRunState.Succeeded)
            {
                var last = r.Output.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "OK";
                AddActivity("MASS RUN", $"[{r.EndpointName}] -> {last}");
            }
            else
            {
                AddActivity("ALERT", $"[{r.EndpointName}] Mass Run {r.StateText.ToLowerInvariant()}: {r.Summary}");
            }
        }
    }

    private async void OnUpdateAllAgentsClick(object sender, RoutedEventArgs e)
    {
        var targets = _machines
            .Where(m => m.IsWindowsAgent && (m.IsOnline || m.IsConnected))
            .ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = L.T("No online Windows agent endpoints found. Run Scan LAN first.");
            return;
        }

        UpdateAllAgentsBtn.IsEnabled = false;
        StatusText.Text = L.T("Checking & updating Home RMS Agent on {0} online endpoint(s)...", targets.Count);
        var updated = 0;
        var current = 0;
        var failed = 0;

        try
        {
            await Task.WhenAll(targets.Select(async m =>
            {
                try
                {
                    var res = await _pool.CallAsync(m, interactive: false,
                        c => c.SystemOpAsync(new HomeRms.Shared.Protocol.SystemOpRequest
                        {
                            Area = "agent",
                            Action = "update-apply",
                        }).ResponseAsync);
                    if (res.Success)
                    {
                        if (res.Message.Contains("already", StringComparison.OrdinalIgnoreCase) ||
                            res.Message.Contains("up to date", StringComparison.OrdinalIgnoreCase))
                            Interlocked.Increment(ref current);
                        else
                            Interlocked.Increment(ref updated);
                        AddActivity("UPDATE", $"[{m.DisplayTitle}] {res.Message}");
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                        AddActivity("ALERT", $"[{m.DisplayTitle}] Agent update: {res.Message}");
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    AddActivity("ALERT", $"[{m.DisplayTitle}] Agent update failed: {AgentErrors.Describe(ex)}");
                }
            }));
            StatusText.Text = L.T("Agent updates complete: {0} updating, {1} up to date, {2} failed.", updated, current, failed);
        }
        finally
        {
            UpdateAllAgentsBtn.IsEnabled = true;
        }
    }

    private async void OnWakeAllOfflineClick(object sender, RoutedEventArgs e)
    {
        var targets = _machines
            .Where(m => !m.IsOnline && !m.IsConnected && PowerActions.NormalizeMac(m.MacAddress) is not null)
            .ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = L.T("No offline endpoints with a known MAC address were found.");
            return;
        }

        WakeAllOfflineBtn.IsEnabled = false;
        var sent = 0;
        try
        {
            foreach (var m in targets)
            {
                try
                {
                    var mac = PowerActions.NormalizeMac(m.MacAddress)!;
                    await HomeRms.Shared.Network.WakeOnLan.SendAsync(mac);
                    sent++;
                    AddActivity("WAKE", $"Sent Wake-on-LAN magic packet to {m.DisplayTitle} ({mac}).");
                }
                catch (Exception ex)
                {
                    AddActivity("ALERT", $"Wake-on-LAN failed for {m.DisplayTitle}: {ex.Message}");
                }
            }
            StatusText.Text = L.T("Sent Wake-on-LAN to {0} of {1} offline endpoint(s).", sent, targets.Count);
        }
        finally
        {
            WakeAllOfflineBtn.IsEnabled = true;
        }
    }

    private void OnExportFleetReportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV Report (*.csv)|*.csv|Markdown Report (*.md)|*.md",
            FileName = $"homerms-fleet-report-{DateTime.Now:yyyyMMdd-HHmm}.csv",
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new System.Text.StringBuilder();
        if (dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"# Home RMS Fleet Health Report ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
            sb.AppendLine();
            sb.AppendLine("| Endpoint | Host | OS | Status | CPU % | RAM % | MAC | Last Seen |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var m in _machines)
            {
                var st = m.IsConnected ? L.T("Connected") : m.IsOnline ? L.T("Online") : L.T("Offline");
                sb.AppendLine($"| {m.DisplayTitle} | {m.Address} | {m.OsTag} | {st} | {m.CpuPercent:0} | {m.RamPercent:0} | {m.MacAddress} | {m.LastSeenUtc?.ToLocalTime():yyyy-MM-dd HH:mm} |");
            }
        }
        else
        {
            sb.AppendLine("Endpoint,Host,OS,Status,CpuPercent,RamPercent,MacAddress,LastSeenLocal");
            foreach (var m in _machines)
            {
                var st = m.IsConnected ? L.T("Connected") : m.IsOnline ? L.T("Online") : L.T("Offline");
                var name = m.DisplayTitle.Replace("\"", "\"\"");
                sb.AppendLine($"\"{name}\",\"{m.Address}\",\"{m.OsTag}\",{st},{m.CpuPercent:0},{m.RamPercent:0},\"{m.MacAddress}\",\"{m.LastSeenUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}\"");
            }
        }
        System.IO.File.WriteAllText(dlg.FileName, sb.ToString());
        StatusText.Text = L.T("Exported fleet report ({0} endpoints) to {1}.", _machines.Count, dlg.FileName);
        AddActivity("FLEET", $"Exported fleet report: {dlg.FileName}");
    }
}
