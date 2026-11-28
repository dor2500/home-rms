using System.Windows;
using System.Windows.Controls;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Views;

/// <summary>
/// Power &amp; Wake-on-LAN action bar. Acts on every endpoint returned by <see cref="TargetsProvider"/>
/// (the multi-selection in Endpoints, or the endpoint picked in a feature view).
/// </summary>
public partial class EndpointActionBar : UserControl
{
    public EndpointActionBar()
    {
        InitializeComponent();
    }

    public FeatureContext? Context { get; set; }
    public Func<IReadOnlyList<MachineProfile>>? TargetsProvider { get; set; }

    private IReadOnlyList<MachineProfile> Targets() => TargetsProvider?.Invoke() ?? [];

    private void SetResult(string text, bool error)
    {
        ResultText.Text = text;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "MutedBrush");
    }

    private bool EnsureMac(MachineProfile m)
    {
        if (PowerActions.NormalizeMac(m.MacAddress) is not null) return true;
        var mac = InputDialog.Prompt(this, L.T("Wake-on-LAN"),
            L.T("'{0}' has no MAC address saved. Enter it (e.g. 00-11-22-33-44-55) to enable Wake-on-LAN:", m.DisplayTitle),
            m.MacAddress, v => PowerActions.NormalizeMac(v) is null ? "Enter 12 hex digits (separators optional)." : null);
        if (mac is null) return false;
        m.MacAddress = PowerActions.NormalizeMac(mac)!;
        Context?.SaveMachines();
        return true;
    }

    private void OnAiDiagnoseClick(object sender, RoutedEventArgs e)
    {
        if (Context?.OpenAiDiagnose is null) return;
        var target = Targets().FirstOrDefault();
        Context.OpenAiDiagnose(target, AiDiagnosticFocus.Full, target is null);
    }

    private void OnEditMacClick(object sender, RoutedEventArgs e)
    {
        var targets = Targets();
        if (targets.Count != 1)
        {
            SetResult(L.T("Select exactly one endpoint to edit its MAC address."), error: true);
            return;
        }
        var m = targets[0];
        var mac = InputDialog.Prompt(this, L.T("Wake-on-LAN MAC address"), L.T("MAC address of '{0}':", m.DisplayTitle), m.MacAddress,
            v => v.Length == 0 || PowerActions.NormalizeMac(v) is not null ? null : "Enter 12 hex digits (separators optional).");
        if (mac is null) return;
        m.MacAddress = mac.Length == 0 ? "" : PowerActions.NormalizeMac(mac)!;
        Context?.SaveMachines();
        SetResult(mac.Length == 0 ? $"MAC address of {m.DisplayTitle} cleared." : $"MAC address of {m.DisplayTitle} set to {m.MacAddress}.", error: false);
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (Context is null || sender is not Button { Tag: string id } btn || PowerActions.Find(id) is not { } action) return;

        var targets = Targets();
        if (targets.Count == 0)
        {
            SetResult(L.T("Select one or more endpoints first."), error: true);
            return;
        }

        if (action == PowerActions.Wake)
        {
            targets = targets.Where(EnsureMac).ToList();
            if (targets.Count == 0) return;
        }

        if (action.Destructive)
        {
            var names = string.Join("\n", targets.Take(12).Select(t => $"  • {t.DisplayTitle} ({t.Address})"));
            if (targets.Count > 12) names += "\n  " + L.T("… and {0} more", targets.Count - 12);
            if (RtlMessageBox.Show(Window.GetWindow(this)!,
                    L.T("{0}: this will {1} {2} endpoint(s):\n\n{3}\n\nContinue?", L.T(action.Label), L.T(action.ConfirmVerb), targets.Count, names),
                    L.T("Home RMS — Confirm {0}", L.T(action.Label)), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        btn.IsEnabled = false;
        SetResult(L.T("{0}: sending to {1} endpoint(s)…", L.T(action.Label), targets.Count), error: false);
        var results = await Task.WhenAll(targets.Select(async m =>
        {
            try
            {
                var msg = await PowerActions.ExecuteAsync(action, m, Context.Pool, Context.Agentless);
                Context.Log("POWER", $"{action.Label} → {m.DisplayTitle}: {msg}");
                return (m, ok: true, msg);
            }
            catch (Exception ex)
            {
                var msg = AgentErrors.Describe(ex);
                Context.Log("ALERT", $"{action.Label} failed for {m.DisplayTitle}: {msg}");
                return (m, ok: false, msg);
            }
        }));
        btn.IsEnabled = true;

        var failed = results.Where(r => !r.ok).ToList();
        if (failed.Count == 0)
            SetResult(targets.Count == 1 ? $"{L.T(action.Label)}: {results[0].msg}" : L.T("{0}: OK on {1} endpoint(s).", L.T(action.Label), targets.Count), error: false);
        else if (failed.Count == 1)
            SetResult(L.T("{0} failed on {1}: {2}", L.T(action.Label), failed[0].m.DisplayTitle, failed[0].msg), error: true);
        else
            SetResult(L.T("{0} failed on {1}/{2} endpoints (see audit log).", L.T(action.Label), failed.Count, targets.Count), error: true);
    }
}
