using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Themes;
using HomeRms.Shared.Hosts;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

public partial class HostsBlockerView : UserControl
{
    private sealed class PushTarget : INotifyPropertyChanged
    {
        private bool _isChecked;
        public required MachineProfile Profile { get; init; }
        public string Label => $"{Profile.DisplayTitle} ({(Profile.IsConnected ? "connected" : Profile.IsOnline ? "online" : "offline")})";
        public bool IsChecked
        {
            get => _isChecked;
            set { _isChecked = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private FeatureContext? _ctx;
    private readonly ObservableCollection<string> _domains = new();
    private readonly ObservableCollection<PushTarget> _targets = new();
    private string _loadedHash = "";
    private bool _busy;

    public HostsBlockerView()
    {
        InitializeComponent();
        DomainsList.ItemsSource = _domains;
        TargetsList.ItemsSource = _targets;
    }

    public void Initialize(FeatureContext ctx)
    {
        _ctx = ctx;
        RefreshEndpointChoices();
    }

    public void OnShown()
    {
        RefreshEndpointChoices();
        if (EndpointCombo.SelectedItem is MachineProfile && string.IsNullOrEmpty(_loadedHash))
            _ = LoadConfigAsync();
    }

    private void RefreshEndpointChoices()
    {
        if (_ctx is null) return;
        var prev = EndpointCombo.SelectedItem as MachineProfile;
        var agents = _ctx.AgentEndpoints.ToList();
        EndpointCombo.ItemsSource = agents;

        var focused = _ctx.FocusedEndpoint();
        if (prev is not null && agents.Contains(prev))
            EndpointCombo.SelectedItem = prev;
        else if (focused is not null && agents.Contains(focused))
            EndpointCombo.SelectedItem = focused;
        else if (agents.Count > 0)
            EndpointCombo.SelectedIndex = 0;

        var checkedSet = _targets.Where(t => t.IsChecked).Select(t => t.Profile).ToHashSet();
        _targets.Clear();
        foreach (var a in agents)
            _targets.Add(new PushTarget { Profile = a, IsChecked = checkedSet.Contains(a) });
    }

    private MachineProfile? CurrentTarget => EndpointCombo.SelectedItem as MachineProfile;

    private void OnEndpointComboChanged(object sender, SelectionChangedEventArgs e)
    {
        _loadedHash = "";
    }

    private void OnLoadClick(object sender, RoutedEventArgs e) => _ = LoadConfigAsync();

    private async Task LoadConfigAsync()
    {
        if (_ctx is null || CurrentTarget is not { } m || _busy) return;
        SetBusy(true, L.T("Loading hosts configuration from {0}...", m.DisplayTitle));
        try
        {
            var cfg = await _ctx.Pool.CallAsync(m, interactive: true,
                c => c.GetHostsConfigAsync(new Empty()).ResponseAsync);
            ApplyConfig(cfg);
            StatusText.Text = L.T("Loaded {0} from {1}.", cfg.Path, m.DisplayTitle);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Load failed: {0}", AgentErrors.Describe(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ApplyConfig(HostsConfig cfg)
    {
        _loadedHash = cfg.RawHash ?? "";
        HostsPathText.Text = L.T("Path: {0} ({1})", cfg.Path, cfg.OsFamily);
        EncodingText.Text = $"{cfg.Encoding} · {cfg.Newline}";

        ElevationText.Text = cfg.IsElevated ? "Elevated (admin/root)" : "Not elevated (read-only)";
        ElevationBadge.Background = cfg.IsElevated ? Palette.Soft(PaletteTone.Success) : Palette.Soft(PaletteTone.Warning);
        ElevationText.Foreground = cfg.IsElevated ? Palette.Fg(PaletteTone.Success) : Palette.Fg(PaletteTone.Warning);

        ListenerEnabledCheck.IsChecked = cfg.ListenerEnabled;
        if (!string.IsNullOrWhiteSpace(cfg.LoopbackIp))
            LoopbackIpBox.Text = cfg.LoopbackIp;

        ListenerSummaryText.Text = cfg.Listener?.Summary is { Length: > 0 } s
            ? s
            : L.T("Listener off (blocked domains map to 0.0.0.0; ports 80/443 are not bound).");
        if (cfg.Listener?.Warnings.Count > 0)
            ListenerSummaryText.Text += "  ⚠ " + string.Join(" ", cfg.Listener.Warnings);

        BackupPathText.Text = string.IsNullOrWhiteSpace(cfg.LastBackupPath) ? "" : L.T("Last backup: {0}", cfg.LastBackupPath);

        _domains.Clear();
        foreach (var d in cfg.Domains) _domains.Add(d);
        IncludeWwwCheck.IsChecked = cfg.IncludeWww;
        RawHostsBox.Text = cfg.RawText ?? "";

        if (!string.IsNullOrWhiteSpace(cfg.BlockError))
            StatusText.Text = L.T("⚠ Managed block warning: {0}", cfg.BlockError);
    }

    private void OnNewDomainKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnAddDomainClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnAddDomainClick(object sender, RoutedEventArgs e)
    {
        var raw = NewDomainBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        var tokens = raw.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var (normalized, errors) = HostsFile.NormalizeDomains(tokens);
        if (errors.Count > 0)
        {
            StatusText.Text = string.Join(" ", errors);
            return;
        }
        var added = 0;
        foreach (var d in normalized)
        {
            if (!_domains.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                _domains.Add(d);
                added++;
            }
        }
        NewDomainBox.Text = "";
        StatusText.Text = added > 0 ? L.T("Added {0} domain(s) to the list (click Save blocklist to apply).", added) : L.T("Domain(s) already in the list.");
    }

    private void OnRemoveDomainClick(object sender, RoutedEventArgs e)
    {
        var selected = DomainsList.SelectedItems.Cast<string>().ToList();
        if (selected.Count == 0) return;
        foreach (var s in selected) _domains.Remove(s);
        StatusText.Text = L.T("Removed {0} domain(s) (click Save blocklist to apply).", selected.Count);
    }

    private static readonly Dictionary<string, string[]> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["social"] = ["facebook.com", "instagram.com", "tiktok.com", "x.com", "twitter.com", "reddit.com", "snapchat.com"],
        ["streaming"] = ["youtube.com", "netflix.com", "twitch.tv", "disneyplus.com", "hulu.com"],
        ["gaming"] = ["steampowered.com", "store.steampowered.com", "epicgames.com", "roblox.com", "battle.net"],
    };

    private void OnAddPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || !Presets.TryGetValue(key, out var list)) return;
        var added = 0;
        foreach (var d in list)
        {
            if (!_domains.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                _domains.Add(d);
                added++;
            }
        }
        StatusText.Text = added > 0
            ? L.T("Added {0} '{1}' preset domain(s) (click Save blocklist to apply).", added, key)
            : $"All '{key}' preset domains are already in the list.";
    }

    private void OnExportBlocklistClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON files (*.json)|*.json|Text files (*.txt)|*.txt",
            FileName = "homerms-blocklist.json",
        };
        if (dlg.ShowDialog() != true) return;
        var text = dlg.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? string.Join(Environment.NewLine, _domains)
            : System.Text.Json.JsonSerializer.Serialize(_domains.ToList(), new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        System.IO.File.WriteAllText(dlg.FileName, text);
        StatusText.Text = L.T("Exported {0} domain(s) to {1}.", _domains.Count, dlg.FileName);
    }

    private void OnImportBlocklistClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Blocklist (*.json;*.txt)|*.json;*.txt|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        var raw = System.IO.File.ReadAllText(dlg.FileName);
        IEnumerable<string> tokens;
        if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            tokens = System.Text.Json.JsonSerializer.Deserialize<List<string>>(raw) ?? [];
        else
            tokens = raw.Split(['\r', '\n', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var (normalized, errors) = HostsFile.NormalizeDomains(tokens);
        var added = 0;
        foreach (var d in normalized)
        {
            if (!_domains.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                _domains.Add(d);
                added++;
            }
        }
        StatusText.Text = errors.Count > 0
            ? $"Imported {added} domain(s); {errors.Count} invalid entry(s) skipped."
            : L.T("Imported {0} domain(s) (click Save blocklist to apply).", added);
    }

    private void OnDryRunBlocklistClick(object sender, RoutedEventArgs e) => _ = SaveBlocklistAsync(dryRun: true);
    private void OnSaveBlocklistClick(object sender, RoutedEventArgs e) => _ = SaveBlocklistAsync(dryRun: false);

    private async Task SaveBlocklistAsync(bool dryRun)
    {
        if (_ctx is null || CurrentTarget is not { } m || _busy) return;
        SetBusy(true, dryRun ? L.T("Checking blocklist changes...") : L.T("Saving blocklist to {0}...", m.DisplayTitle));
        try
        {
            var req = new HostsBlocklistRequest
            {
                IncludeWww = IncludeWwwCheck.IsChecked == true,
                DryRun = dryRun,
            };
            req.Domains.AddRange(_domains);
            var res = await _ctx.Pool.CallAsync(m, interactive: true,
                c => c.SetHostsBlocklistAsync(req).ResponseAsync);
            if (res.Config is not null) ApplyConfig(res.Config);
            StatusText.Text = FormatResult(res);
            if (!dryRun && res.Success)
                _ctx.Log("HOSTS", $"[{m.DisplayTitle}] {res.Message}");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Save failed: {0}", AgentErrors.Describe(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnApplyListenerClick(object sender, RoutedEventArgs e)
    {
        if (_ctx is null || CurrentTarget is not { } m || _busy) return;
        var enabled = ListenerEnabledCheck.IsChecked == true;
        var ip = LoopbackIpBox.Text.Trim();
        SetBusy(true, $"{(enabled ? "Enabling" : "Disabling")} blocked-access listener on {m.DisplayTitle}...");
        try
        {
            var res = await _ctx.Pool.CallAsync(m, interactive: true,
                c => c.SetBlockListenerAsync(new BlockListenerRequest { Enabled = enabled, LoopbackIp = ip }).ResponseAsync);
            if (res.Config is not null) ApplyConfig(res.Config);
            StatusText.Text = FormatResult(res);
            _ctx.Log("HOSTS", $"[{m.DisplayTitle}] Listener {(enabled ? "enabled" : "disabled")}: {res.Message}");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Listener update failed: {0}", AgentErrors.Describe(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnValidateRawClick(object sender, RoutedEventArgs e)
    {
        if (_ctx is null || CurrentTarget is not { } m || _busy) return;
        SetBusy(true, L.T("Validating hosts file syntax..."));
        try
        {
            var res = await _ctx.Pool.CallAsync(m, interactive: true,
                c => c.SetHostsRawAsync(new HostsRawRequest
                {
                    Text = RawHostsBox.Text,
                    ExpectedHash = _loadedHash,
                    ValidateOnly = true,
                }).ResponseAsync);
            StatusText.Text = FormatResult(res);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Validation failed: {0}", AgentErrors.Describe(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSaveRawClick(object sender, RoutedEventArgs e)
    {
        if (_ctx is null || CurrentTarget is not { } m || _busy) return;
        SetBusy(true, L.T("Saving raw hosts file on {0}...", m.DisplayTitle));
        try
        {
            var res = await _ctx.Pool.CallAsync(m, interactive: true,
                c => c.SetHostsRawAsync(new HostsRawRequest
                {
                    Text = RawHostsBox.Text,
                    ExpectedHash = _loadedHash,
                    ValidateOnly = false,
                }).ResponseAsync);
            if (res.Config is not null) ApplyConfig(res.Config);
            StatusText.Text = FormatResult(res);
            if (res.Success) _ctx.Log("HOSTS", $"[{m.DisplayTitle}] {res.Message}");
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Save raw failed: {0}", AgentErrors.Describe(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnPushToTargetsClick(object sender, RoutedEventArgs e)
    {
        if (_ctx is null || _busy) return;
        var checkedTargets = _targets.Where(t => t.IsChecked).Select(t => t.Profile).ToList();
        if (checkedTargets.Count == 0)
        {
            StatusText.Text = L.T("Check one or more endpoints in the Multi-endpoint push list first.");
            return;
        }

        var includeWww = IncludeWwwCheck.IsChecked == true;
        var pushListener = PushListenerTooCheck.IsChecked == true;
        var listenerOn = ListenerEnabledCheck.IsChecked == true;
        var loopback = LoopbackIpBox.Text.Trim();
        var domains = _domains.ToList();

        SetBusy(true, L.T("Pushing blocklist ({0} domains) to {1} endpoint(s)...", domains.Count, checkedTargets.Count));
        var ok = 0;
        var fail = 0;
        foreach (var target in checkedTargets)
        {
            try
            {
                var req = new HostsBlocklistRequest { IncludeWww = includeWww };
                req.Domains.AddRange(domains);
                var res = await _ctx.Pool.CallAsync(target, interactive: true,
                    c => c.SetHostsBlocklistAsync(req).ResponseAsync);
                if (!res.Success)
                {
                    fail++;
                    _ctx.Log("ALERT", $"[{target.DisplayTitle}] Hosts push failed: {res.Message}");
                    continue;
                }
                if (pushListener)
                {
                    await _ctx.Pool.CallAsync(target, interactive: true,
                        c => c.SetBlockListenerAsync(new BlockListenerRequest { Enabled = listenerOn, LoopbackIp = loopback }).ResponseAsync);
                }
                ok++;
                _ctx.Log("HOSTS", $"[{target.DisplayTitle}] {res.Message}");
            }
            catch (Exception ex)
            {
                fail++;
                _ctx.Log("ALERT", $"[{target.DisplayTitle}] Hosts push failed: {AgentErrors.Describe(ex)}");
            }
        }
        StatusText.Text = L.T("Multi-endpoint push finished: {0} succeeded, {1} failed.", ok, fail);
        SetBusy(false);
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        SaveBlocklistBtn.IsEnabled = !busy;
        SaveRawBtn.IsEnabled = !busy;
        ApplyListenerBtn.IsEnabled = !busy;
        PushMultiBtn.IsEnabled = !busy;
        if (status is not null) StatusText.Text = status;
    }

    private static string FormatResult(HostsOpResult res)
    {
        var parts = new List<string> { res.Message };
        if (res.Errors.Count > 0) parts.Add("Errors: " + string.Join("; ", res.Errors));
        if (res.Steps.Count > 0) parts.Add(string.Join(" | ", res.Steps));
        return string.Join("  —  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}
