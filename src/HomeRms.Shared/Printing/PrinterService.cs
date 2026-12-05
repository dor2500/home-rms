using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Shared.Printing;

/// <summary>
/// Reads a network printer's status: IPP Get-Printer-Attributes on the saved (or discovered) printer URI, else a
/// read-only SNMP walk of the Printer-MIB (community "public"). Nothing is changed on the printer.
/// </summary>
public static class PrinterService
{
    /// <summary>The printer host of a saved device (from its web address).</summary>
    public static string HostOf(NetworkDeviceProfile device) => device.Host;

    /// <summary>An IPP client for the device: its saved printer URI, else a probe of port 631 (the URI found is saved on the profile).</summary>
    public static async Task<IppClient?> ConnectIppAsync(NetworkDeviceProfile device, CancellationToken ct = default)
    {
        if (Uri.TryCreate(device.PrinterUri, UriKind.Absolute, out var saved) && saved.Scheme is "ipp" or "ipps")
            return new IppClient(saved, null, device.PinnedCertificates);
        var found = await IppClient.FindAsync(device.Host, device.PinnedCertificates, ct: ct).ConfigureAwait(false);
        if (found is not null) device.PrinterUri = found.PrinterUri.AbsoluteUri;
        return found;
    }

    /// <summary>Status over IPP, falling back to SNMP; null when the printer answers neither.</summary>
    public static async Task<PrinterStatus?> GetStatusAsync(NetworkDeviceProfile device, CancellationToken ct = default)
    {
        try
        {
            using var ipp = await ConnectIppAsync(device, ct).ConfigureAwait(false);
            if (ipp is not null) return await ipp.GetStatusAsync(ct).ConfigureAwait(false);
        }
        catch (PrinterException)
        {
            // a stale saved URI: forget it so the next check probes again, then try SNMP
            device.PrinterUri = "";
        }
        return await PrinterMib.ReadAsync(device.Host, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Translated message for a printer error.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        PrinterException { Code: PrinterErrorCode.Unreachable } => L.T("The printer did not answer. Check that it is on and on this network."),
        PrinterException { Code: PrinterErrorCode.Timeout } => L.T("The printer did not answer in time."),
        PrinterException { Code: PrinterErrorCode.NotAuthorized } => L.T("The printer refused the request (it may need a sign-in in its web page)."),
        PrinterException { Code: PrinterErrorCode.FormatNotSupported } => L.T("The printer does not accept this type of document."),
        PrinterException { Code: PrinterErrorCode.CertificateNotTrusted } => L.T("The printer's certificate is not trusted. Open its Web UI once and trust the certificate."),
        PrinterException p => L.T("The printer refused the request ({0}).", p.Message),
        _ => ex.Message,
    };
}

/// <summary>One printer alert to raise (low ink, empty, jam…).</summary>
public sealed record PrinterAlert(string Key, bool Critical, string Title, string Detail);

/// <summary>
/// Turns successive printer statuses into alerts, only when something changes: a supply that becomes low (≤ 15 %) or
/// empty, or a new error / warning reason. A condition that stays the same is not repeated; one that clears and comes
/// back is reported again.
/// </summary>
public sealed class PrinterAlertTracker
{
    private readonly Dictionary<string, HashSet<string>> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The alerts new since the last status of this printer. The first status of a printer reports what is already wrong.</summary>
    public IReadOnlyList<PrinterAlert> Update(string printerId, string printerName, PrinterStatus status)
    {
        var now = new Dictionary<string, PrinterAlert>(StringComparer.Ordinal);
        foreach (var s in status.Supplies)
        {
            switch (s.Condition)
            {
                case SupplyCondition.Empty:
                    now[$"empty:{s.Name}"] = new PrinterAlert($"empty:{s.Name}", true, L.T("Printer supply empty"), L.T("{0}: {1} is empty.", printerName, s.Name));
                    break;
                case SupplyCondition.Low:
                    now[$"low:{s.Name}"] = new PrinterAlert($"low:{s.Name}", false, L.T("Printer supply low"), L.T("{0}: {1} is at {2}.", printerName, s.Name, s.LevelText));
                    break;
            }
        }
        foreach (var r in status.Reasons.Where(r => r.Severity != ReasonSeverity.Info))
        {
            // supply reasons are already covered by the levels above when the printer reports them
            if (status.Supplies.Count > 0 && r.Base is "toner-low" or "toner-empty" or "marker-supply-low" or "marker-supply-empty") continue;
            if (r.Base is "power-save" or "sleep" or "connecting-to-device") continue;
            now[$"reason:{r.Base}"] = new PrinterAlert($"reason:{r.Base}", r.Severity == ReasonSeverity.Error,
                r.Severity == ReasonSeverity.Error ? L.T("Printer needs attention") : L.T("Printer warning"), $"{printerName}: {r.Text}");
        }

        _active.TryGetValue(printerId, out var before);
        before ??= [];
        var fresh = now.Values.Where(a => !before.Contains(a.Key)).ToList();
        _active[printerId] = [.. now.Keys];
        return fresh;
    }

    public void Forget(string printerId) => _active.Remove(printerId);

    /// <summary>The conditions currently reported for a printer (saved with the device, so a restart does not repeat them).</summary>
    public string Snapshot(string printerId) => _active.TryGetValue(printerId, out var set) ? string.Join("|", set.Order(StringComparer.Ordinal)) : "";

    /// <summary>Restores <see cref="Snapshot"/> after a restart.</summary>
    public void Restore(string printerId, string? snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot) || _active.ContainsKey(printerId)) return;
        _active[printerId] = [.. snapshot.Split('|', StringSplitOptions.RemoveEmptyEntries)];
    }
}
