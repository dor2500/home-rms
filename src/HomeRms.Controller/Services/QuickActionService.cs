using System.Diagnostics;
using HomeRms.Controller.Models;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Network;
using HomeRms.Shared.Printing;

namespace HomeRms.Controller.Services;

/// <summary>
/// Runs a device's quick actions: network checks and device APIs through <see cref="QuickCommandRunner"/>, printer
/// actions over IPP, Wake-on-LAN, and custom SSH commands through the existing SSH stack (<see cref="SshApplianceService"/>:
/// key or password sign-in, host key pinned on first use). Every run is written to the activity log; secrets never are.
/// </summary>
public static class QuickActionService
{
    private static readonly SshApplianceService Ssh = new();

    /// <summary>Screenshot runs: canned results, nothing is sent.</summary>
    public static Func<NetworkDeviceProfile, string, QuickResult?>? Demo { get; set; }

    public static async Task<QuickResult> RunAsync(NetworkDeviceProfile device, QuickAction action, Action save, CancellationToken ct = default)
    {
        if (Demo?.Invoke(device, action.Id) is { } demo) return demo;
        var sw = Stopwatch.StartNew();
        QuickResult result;
        try
        {
            result = action.Kind switch
            {
                QuickActionKind.Ping => await QuickCommandRunner.PingAsync(device.Host, action.Title, ct: ct),
                QuickActionKind.WebPort => await new QuickCommandRunner().WebPortAsync(device, action.Title, ct),
                QuickActionKind.WakeOnLan => await WakeAsync(device, action.Title),
                QuickActionKind.Printer => await PrinterAsync(device, action, save, ct),
                QuickActionKind.DeviceApi => await new QuickCommandRunner().RunPresetAsync(device, action, ct),
                _ => new QuickResult(false, action.Title, L.T("Unknown action.")),
            };
        }
        catch (OperationCanceledException)
        {
            result = new QuickResult(false, action.Title, L.T("Cancelled."));
        }
        catch (Exception ex)
        {
            result = new QuickResult(false, action.Title, ex is PrinterException ? PrinterService.Describe(ex) : ex.Message);
        }
        if (result.Elapsed == default) result = result with { Elapsed = sw.Elapsed };
        Log(device, result);
        return result;
    }

    public static async Task<QuickResult> RunCustomAsync(NetworkDeviceProfile device, CustomQuickCommand command, Action save, CancellationToken ct = default)
    {
        if (Demo?.Invoke(device, "custom:" + command.Id) is { } demo) return demo;
        var result = command.Kind == QuickCommandKind.Ssh
            ? await RunSshAsync(device, command, save, ct)
            : await new QuickCommandRunner().RunCustomHttpAsync(device, command, ct);
        Log(device, result);
        return result;
    }

    private static void Log(NetworkDeviceProfile device, QuickResult r) =>
        LogBus.Publish(LogBus.Activity, "QUICK", $"{device.DisplayTitle}: {r.Title} — {(r.Ok ? "OK" : "failed")}: {r.Summary} ({r.Elapsed.TotalMilliseconds:0} ms)",
            r.Ok ? Themes.PaletteTone.Success : Themes.PaletteTone.Warning);

    private static async Task<QuickResult> WakeAsync(NetworkDeviceProfile d, string title)
    {
        if (!d.CanWake) return new QuickResult(false, title, L.T("This device's network address (MAC) is not known: add it in Edit device, or scan while the device is on."));
        await WakeOnLan.SendAsync(d.Mac);
        return new QuickResult(true, title, L.T("Wake-on-LAN sent to {0}", d.DisplayTitle), d.Mac);
    }

    private static async Task<QuickResult> PrinterAsync(NetworkDeviceProfile d, QuickAction action, Action save, CancellationToken ct)
    {
        var hadUri = d.PrinterUri;
        try
        {
            switch (action.Id)
            {
                case QuickPresets.PrinterStatus:
                {
                    var s = await PrinterService.GetStatusAsync(d, ct) ?? throw new PrinterException(PrinterErrorCode.Unreachable, "no answer");
                    return new QuickResult(true, action.Title, s.Summary, Describe(s));
                }
                case QuickPresets.PrinterCancelMine:
                {
                    using var ipp = await PrinterService.ConnectIppAsync(d, ct) ?? throw NoIpp();
                    var n = await ipp.CancelMyJobsAsync(ct);
                    return new QuickResult(true, action.Title, n == 0 ? L.T("No print jobs of yours were waiting.") : L.T("{0} print job(s) cancelled.", n));
                }
                case QuickPresets.PrinterTestPage:
                {
                    using var ipp = await PrinterService.ConnectIppAsync(d, ct) ?? throw NoIpp();
                    var status = await ipp.GetStatusAsync(ct);
                    var job = PrintRendering.PrepareTestPage(status, d.DisplayTitle, color: true);
                    var id = await ipp.PrintAsync(job.Data, job.Format, new PrintSettings(), job.JobName, status, ct);
                    return new QuickResult(true, action.Title, L.T("Test page sent (job {0}, {1}).", id, job.Description));
                }
                default:
                    return new QuickResult(false, action.Title, L.T("Unknown action."));
            }
        }
        finally
        {
            if (hadUri != d.PrinterUri) save();
        }
    }

    private static PrinterException NoIpp() =>
        new(PrinterErrorCode.Unreachable, L.T("The printer does not answer IPP on port 631, so Home RMS cannot send jobs to it."));

    /// <summary>The status as text lines for the result panel.</summary>
    public static string Describe(PrinterStatus s)
    {
        var lines = new List<string> { $"{s.StateText} ({(s.Source == PrinterStatusSource.Snmp ? "SNMP" : "IPP")})" };
        if (s.MakeAndModel is { } mm) lines.Add(mm);
        lines.AddRange(s.Reasons.Select(r => "• " + r.Text));
        lines.AddRange(s.Alerts.Select(a => "• " + a));
        lines.AddRange(s.Supplies.Select(x => $"{x.Name}: {x.LevelText}"));
        lines.AddRange(s.Trays.Select(t => $"{t.Name}: {t.LevelText}{(t.Media is { Length: > 0 } m ? " · " + m : "")}"));
        if (s.PageCount is { } pc) lines.Add(L.T("{0} pages printed", pc.ToString("N0")));
        return string.Join(Environment.NewLine, lines);
    }

    // ---------------- SSH ----------------

    private static async Task<QuickResult> RunSshAsync(NetworkDeviceProfile d, CustomQuickCommand c, Action save, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(c.SshCommand)) return new QuickResult(false, c.Name, L.T("The SSH command is empty."));
        if (string.IsNullOrWhiteSpace(d.SshUser)) return new QuickResult(false, c.Name, L.T("Set the SSH user name first (custom commands > SSH sign-in)."));
        // A throw-away endpoint profile so the SSH stack's key handling and host-key pinning are reused as they are.
        var temp = new MachineProfile
        {
            Name = d.DisplayTitle,
            Host = d.Host,
            Kind = EndpointKind.Linux,
            Username = d.SshUser,
            SshPort = d.SshPort,
            SshKeyPath = d.SshKeyPath,
            SshHostKeyFingerprint = d.SshHostKey,
        };
        var password = d.GetSshPassword();
        if (!string.IsNullOrEmpty(password)) temp.SetPlainPassword(password);
        var (ok, output) = await Ssh.ExecuteSshAsync(temp, c.SshCommand, ct);
        if (!string.Equals(temp.SshHostKeyFingerprint, d.SshHostKey, StringComparison.Ordinal) && string.IsNullOrEmpty(d.SshHostKey))
        {
            d.SshHostKey = temp.SshHostKeyFingerprint; // pinned on first use
            save();
        }
        var text = QuickCommandRunner.Trim(output);
        var firstLine = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return new QuickResult(ok, c.Name, ok ? (firstLine.Length > 0 ? firstLine : L.T("Done (no output).")) : L.T("The command failed: {0}", firstLine), text, Elapsed: sw.Elapsed);
    }
}
