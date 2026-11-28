using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using HomeRms.Controller.Models;
using HomeRms.Controller.Themes;
using HomeRms.Shared;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Protocol;

namespace HomeRms.Controller.Services;

public enum AiDiagnosisSeverity { Info, Healthy, Warning, Critical, Offline }

public enum AiDiagnosticFocus { Full, Network, Performance, Services, Events, Disk }

public enum AiActionKind
{
    WakeOnLan,
    StartService,
    RunQuickScript,
    OpenTab,
    RestartEndpoint,
    RescanLan,
}

public sealed class AiSuggestedAction
{
    public required string Label { get; init; }
    public required AiActionKind Kind { get; init; }
    public MachineProfile? Target { get; init; }
    public string? Argument { get; init; }
    public bool IsDanger { get; init; }
}

public sealed class AiChatMessage
{
    public required bool IsUser { get; init; }
    public required string Sender { get; init; }
    public required string Timestamp { get; init; }
    public required string Body { get; init; }
    public AiDiagnosisSeverity Severity { get; init; } = AiDiagnosisSeverity.Info;
    public string StatusBadge { get; init; } = "";
    public System.Windows.Media.Brush BadgeBg => Severity switch
    {
        AiDiagnosisSeverity.Healthy => Palette.SuccessSoft,
        AiDiagnosisSeverity.Warning => Palette.WarningSoft,
        AiDiagnosisSeverity.Critical or AiDiagnosisSeverity.Offline => Palette.DangerSoft,
        _ => Palette.AccentSoft,
    };
    public System.Windows.Media.Brush BadgeFg => Severity switch
    {
        AiDiagnosisSeverity.Healthy => Palette.Success,
        AiDiagnosisSeverity.Warning => Palette.Warning,
        AiDiagnosisSeverity.Critical or AiDiagnosisSeverity.Offline => Palette.Danger,
        _ => Palette.Accent,
    };
    public bool HasBadge => !string.IsNullOrWhiteSpace(StatusBadge);
    public List<AiSuggestedAction> Actions { get; init; } = [];
    public bool HasActions => Actions.Count > 0;
}

/// <summary>
/// 100% local, API-free diagnostic reasoning agent. Parses natural-language queries in English or Hebrew,
/// probes target endpoints over LAN / mTLS / WinRM / TelemetryHub, identifies root causes, and proposes
/// one-click remediation actions.
/// </summary>
public sealed class AiDiagnosticsService
{
    private static readonly HashSet<string> BenignStoppedAutoServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "RemoteRegistry", "MapsBroker", "sppsvc", "edgeupdate", "gupdate", "WbioSrvc",
        "CDPSvc", "OneSyncSvc", "StateRepository", "tiledatamodelsvc", "DoSvc",
    };

    private readonly FeatureContext _ctx;

    public AiDiagnosticsService(FeatureContext ctx) => _ctx = ctx;

    public static bool ContainsHebrew(string text)
        => text.Any(c => c is >= '\u0590' and <= '\u05FF');

    public (IReadOnlyList<MachineProfile> Targets, AiDiagnosticFocus Focus, bool ScanAllUnhealthy) ParseIntent(
        string prompt, MachineProfile? explicitTarget)
    {
        var p = prompt.Trim();
        var lower = p.ToLowerInvariant();

        var focus = AiDiagnosticFocus.Full;
        if (ContainsAny(lower, "network", "ping", "offline", "connect", "port", "dns", "רשת", "פינג", "אופליין", "מתחבר", "חיבור", "מנותק"))
            focus = AiDiagnosticFocus.Network;
        else if (ContainsAny(lower, "cpu", "ram", "memory", "slow", "lag", "מעבד", "זיכרון", "איטי", "עומס", "תקוע"))
            focus = AiDiagnosticFocus.Performance;
        else if (ContainsAny(lower, "disk", "space", "storage", "full", "דיסק", "מקום", "אחסון", "מלא"))
            focus = AiDiagnosticFocus.Disk;
        else if (ContainsAny(lower, "service", "spooler", "task", "שירות", "שירותים", "מדפסת", "משימה"))
            focus = AiDiagnosticFocus.Services;
        else if (ContainsAny(lower, "error", "event", "crash", "bsod", "log", "שגיאה", "שגיאות", "אירועים", "קריסה", "לוג"))
            focus = AiDiagnosticFocus.Events;

        var scanAll = ContainsAny(lower, "all", "fleet", "every", "unhealthy", "offline", "כולם", "כל המחשבים", "מחשבים", "לא עובדים", "תקולים");

        if (explicitTarget is not null && !scanAll)
            return ([explicitTarget], focus, false);

        // Fuzzy match endpoint by DisplayTitle, Name, Host, or Id mentioned inside the prompt.
        var matched = new List<MachineProfile>();
        foreach (var m in _ctx.Machines)
        {
            if (MatchesEndpoint(lower, m))
                matched.Add(m);
        }

        if (matched.Count > 0)
            return (matched, focus, false);

        if (scanAll)
        {
            var unhealthy = _ctx.Machines
                .Where(m => !m.IsOnline && !m.IsConnected || (_ctx.Telemetry.Find(m)?.IsHot ?? false))
                .ToList();
            return (unhealthy.Count > 0 ? unhealthy : _ctx.Machines.Take(5).ToList(), focus, true);
        }

        var fallback = explicitTarget ?? _ctx.FocusedEndpoint();
        return fallback is not null ? ([fallback], focus, false) : ([], focus, false);
    }

    public async Task<AiChatMessage> DiagnoseEndpointAsync(
        MachineProfile target,
        AiDiagnosticFocus focus,
        bool preferHebrew,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string Tr(string en, string he) => preferHebrew ? he : en;

        var findings = new List<(AiDiagnosisSeverity Sev, string Text)>();
        var actions = new List<AiSuggestedAction>();
        var worst = AiDiagnosisSeverity.Healthy;

        void AddFinding(AiDiagnosisSeverity sev, string text)
        {
            findings.Add((sev, text));
            if (sev > worst) worst = sev;
        }

        // 1. Network / Port reachability probe
        progress?.Report(Tr($"Probing {target.DisplayTitle} ({target.Host})...", $"בודק נגישות אל {target.DisplayTitle} ({target.Host})..."));
        var pingMs = await PingAsync(target.Host, 1400);
        var primaryPort = target.Kind == EndpointKind.WindowsAgentless ? 5985 : target.Port;
        var portOpen = await TcpOpenAsync(target.Host, primaryPort, 1500, ct);

        if (pingMs is null && !portOpen)
        {
            target.IsOnline = false;
            AddFinding(AiDiagnosisSeverity.Offline, Tr(
                $"Host {target.Host} did not respond to ICMP Ping and port {primaryPort} is closed/filtered.",
                $"המחשב {target.Host} לא עונה ל-Ping ופורט {primaryPort} סגור או חסום."));

            var mac = PowerActions.NormalizeMac(target.MacAddress);
            if (mac is not null)
            {
                AddFinding(AiDiagnosisSeverity.Info, Tr(
                    $"Known MAC address: {mac}. The machine is likely powered off or sleeping.",
                    $"כתובת MAC שמורה: {mac}. כנראה שהמחשב כבוי או במצב שינה."));
                actions.Add(new AiSuggestedAction
                {
                    Label = Tr($"Wake-on-LAN ({target.DisplayTitle})", $"הדלק מרחוק WoL ({target.DisplayTitle})"),
                    Kind = AiActionKind.WakeOnLan,
                    Target = target,
                });
            }
            else
            {
                AddFinding(AiDiagnosisSeverity.Warning, Tr(
                    "No MAC address saved — cannot send Wake-on-LAN. Check power cable, Wi-Fi/LAN link, or firewall.",
                    "אין כתובת MAC שמורה — לא ניתן לשלוח Wake-on-LAN. בדוק חשמל, כבל רשת/Wi-Fi או חומת אש."));
            }

            actions.Add(new AiSuggestedAction
            {
                Label = Tr("Scan LAN", "סרוק רשת LAN"),
                Kind = AiActionKind.RescanLan,
            });

            return BuildMessage(target, AiDiagnosisSeverity.Offline,
                Tr("Offline / Unreachable", "מנותק / לא זמין"),
                findings, actions, preferHebrew);
        }

        target.IsOnline = true;
        if (pingMs is not null) target.LatencyMs = (int)pingMs.Value;

        if (!portOpen)
        {
            AddFinding(AiDiagnosisSeverity.Critical, Tr(
                $"Ping succeeded ({pingMs} ms), but management port {primaryPort} is unreachable. The Home RMS Agent service may be stopped or blocked by Windows Firewall.",
                $"ה-Ping הצליח ({pingMs} ms), אבל פורט הניהול {primaryPort} לא מגיב. ייתכן ששירות Home RMS Agent עצור או חסום בחומת האש."));
            actions.Add(new AiSuggestedAction
            {
                Label = Tr("Open Endpoints", "פתח רשימת מחשבים"),
                Kind = AiActionKind.OpenTab,
                Argument = "Fleet",
                Target = target,
            });
            return BuildMessage(target, AiDiagnosisSeverity.Critical,
                Tr("Agent Unreachable", "הסוכן לא מגיב"),
                findings, actions, preferHebrew);
        }

        AddFinding(AiDiagnosisSeverity.Healthy, Tr(
            $"Network reachable (Ping: {(pingMs is not null ? $"{pingMs} ms" : "ICMP blocked")}, Port {primaryPort}: Open).",
            $"רשת תקינה (Ping: {(pingMs is not null ? $"{pingMs} ms" : "ICMP חסום")}, פורט {primaryPort}: פתוח)."));

        // 2. Telemetry & Active Alerts
        var et = _ctx.Telemetry.Find(target);
        TelemetryPoint? latestOpt = et?.Latest;
        if (et is not null && et.IsLive && latestOpt is { } latest)
        {
            var th = _ctx.Alerts.Thresholds;
            if (latest.Cpu >= th.CpuThresholdPercent)
                AddFinding(AiDiagnosisSeverity.Critical, Tr(
                    $"High CPU usage: {latest.Cpu:0}% (threshold {th.CpuThresholdPercent:0}%).",
                    $"עומס מעבד גבוה: {latest.Cpu:0}% (סף התראה {th.CpuThresholdPercent:0}%)."));
            else
                AddFinding(AiDiagnosisSeverity.Healthy, Tr(
                    $"CPU: {latest.Cpu:0}% | RAM: {latest.Ram:0}% | Disk max: {latest.DiskMax:0}%.",
                    $"מעבד: {latest.Cpu:0}% | זיכרון: {latest.Ram:0}% | דיסק מרבי: {latest.DiskMax:0}%."));

            if (latest.Ram >= th.RamThresholdPercent)
                AddFinding(AiDiagnosisSeverity.Critical, Tr(
                    $"High memory pressure: {latest.Ram:0}% RAM used.",
                    $"עומס זיכרון גבוה: {latest.Ram:0}% בשימוש."));

            if (et.UptimeSeconds > 14 * 86400)
                AddFinding(AiDiagnosisSeverity.Warning, Tr(
                    $"Long uptime: {et.UptimeSeconds / 86400} days without reboot — may cause pending updates or instability.",
                    $"זמן פעולה רצוף ארוך: {et.UptimeSeconds / 86400} ימים ללא הפעלה מחדש — מומלץ אתחול."));
        }

        // 3. Deep Agent RPC Checks (Inventory, Services, Event Log)
        if (target.IsWindowsAgent || target.IsLinuxAgent)
        {
            // 3a. Inventory (Disks + Top Processes)
            if (focus is AiDiagnosticFocus.Full or AiDiagnosticFocus.Performance or AiDiagnosticFocus.Disk)
            {
                progress?.Report(Tr($"Inspecting inventory & processes on {target.DisplayTitle}...", $"בודק דיסקים ותהליכים ב-{target.DisplayTitle}..."));
                try
                {
                    var inv = await _ctx.Pool.CallAsync(target, interactive: false,
                        c => c.GetInventoryAsync(new Empty(), cancellationToken: ct).ResponseAsync);

                    if (inv.Hardware is not null)
                    {
                        foreach (var d in inv.Hardware.Disks)
                        {
                            if (d.TotalBytes <= 0) continue;
                            var freePct = 100.0 * d.FreeBytes / d.TotalBytes;
                            var freeGb = d.FreeBytes / (1024.0 * 1024 * 1024);
                            if (freePct < 10 || freeGb < 8)
                            {
                                AddFinding(freePct < 5 || freeGb < 3 ? AiDiagnosisSeverity.Critical : AiDiagnosisSeverity.Warning, Tr(
                                    $"Low disk space on {d.Name}: {freeGb:0.1} GB free ({freePct:0.0}% remaining).",
                                    $"מקום נמוך בדיסק {d.Name}: נותרו {freeGb:0.1} GB פנויים ({freePct:0.0}%)."));
                            }
                        }
                    }

                    var topMem = inv.Processes.OrderByDescending(p => p.WorkingSetBytes).Take(3).ToList();
                    if (topMem.Count > 0 && (focus == AiDiagnosticFocus.Performance || worst >= AiDiagnosisSeverity.Warning || (latestOpt?.Ram ?? 0) >= 75))
                    {
                        var summary = string.Join(", ", topMem.Select(p => $"{p.Name} ({p.WorkingSetBytes / (1024 * 1024)} MB)"));
                        AddFinding(AiDiagnosisSeverity.Info, Tr(
                            $"Top memory consumers: {summary}.",
                            $"תהליכים צורכי זיכרון מובילים: {summary}."));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AddFinding(AiDiagnosisSeverity.Warning, Tr(
                        $"Could not read inventory/pairing state: {AgentErrors.Describe(ex)}",
                        $"לא ניתן לקרוא מלאי/צימוד מהמחשב: {AgentErrors.Describe(ex)}"));
                }
            }

            // 3b. Stopped Auto-Start Services
            if (focus is AiDiagnosticFocus.Full or AiDiagnosticFocus.Services)
            {
                progress?.Report(Tr($"Checking services on {target.DisplayTitle}...", $"בודק שירותי מערכת ב-{target.DisplayTitle}..."));
                try
                {
                    var svcRes = await _ctx.Pool.CallAsync(target, interactive: false,
                        c => c.SystemOpAsync(new SystemOpRequest { Area = "services", Action = "list" }, cancellationToken: ct).ResponseAsync);
                    if (svcRes.Success)
                    {
                        var table = SystemCatalog.ParseTable(svcRes.JsonData);
                        var stoppedAuto = table.Rows.Where(r =>
                        {
                            var name = r.GetValueOrDefault("Name", "");
                            var state = r.GetValueOrDefault("State", "");
                            var start = r.GetValueOrDefault("StartMode", "");
                            return start.Contains("Auto", StringComparison.OrdinalIgnoreCase) &&
                                   state.Equals("Stopped", StringComparison.OrdinalIgnoreCase) &&
                                   !BenignStoppedAutoServices.Contains(name);
                        }).ToList();

                        if (stoppedAuto.Count > 0)
                        {
                            var sample = stoppedAuto.Take(4).ToList();
                            var names = string.Join(", ", sample.Select(r => r.GetValueOrDefault("Name", "")));
                            AddFinding(AiDiagnosisSeverity.Warning, Tr(
                                $"{stoppedAuto.Count} automatic service(s) are currently Stopped: {names}{(stoppedAuto.Count > 4 ? "..." : "")}.",
                                $"{stoppedAuto.Count} שירותים אוטומטיים עצורים כרגע: {names}{(stoppedAuto.Count > 4 ? "..." : "")}."));

                            foreach (var r in sample.Take(3))
                            {
                                var svcName = r.GetValueOrDefault("Name", "");
                                actions.Add(new AiSuggestedAction
                                {
                                    Label = Tr($"Start service: {svcName}", $"הפעל שירות: {svcName}"),
                                    Kind = AiActionKind.StartService,
                                    Target = target,
                                    Argument = svcName,
                                });
                            }
                        }
                        else
                        {
                            AddFinding(AiDiagnosisSeverity.Healthy, Tr(
                                "All critical automatic services are running normally.",
                                "כל השירותים האוטומטיים הקריטיים פועלים כרגיל."));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AddFinding(AiDiagnosisSeverity.Warning, Tr(
                        $"Service check failed: {AgentErrors.Describe(ex)}",
                        $"בדיקת שירותים נכשלה: {AgentErrors.Describe(ex)}"));
                }
            }

            // 3c. Recent System/Application Errors (last 24h)
            if (focus is AiDiagnosticFocus.Full or AiDiagnosticFocus.Events)
            {
                progress?.Report(Tr($"Scanning recent error logs on {target.DisplayTitle}...", $"סורק שגיאות אחרונות ביומן האירועים של {target.DisplayTitle}..."));
                try
                {
                    var cmd = target.IsLinuxAgent
                        ? "journalctl -p err -n 5 --no-pager --since '24 hours ago' 2>/dev/null || true"
                        : "Get-WinEvent -FilterHashtable @{LogName='System','Application'; Level=1,2; StartTime=(Get-Date).AddHours(-24)} -MaxEvents 5 -ErrorAction SilentlyContinue | ForEach-Object { \"[$($_.TimeCreated.ToString('HH:mm'))] $($_.ProviderName): $(($_.Message -split \"`r?`n\")[0])\" }";
                    var shellType = target.IsLinuxAgent ? ScriptShell.Bash : ScriptShell.PowerShell;
                    var (runs, done) = _ctx.Scripts.Start([target], shellType, cmd, "AI Event Scan", TimeSpan.FromSeconds(20), ct);
                    await done;
                    var run = runs.FirstOrDefault();
                    if (run is not null && run.State == ScriptRunState.Succeeded)
                    {
                        var errLines = run.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Where(l => !l.StartsWith("-- ", StringComparison.Ordinal))
                            .Take(5)
                            .ToList();
                        if (errLines.Count > 0)
                        {
                            AddFinding(AiDiagnosisSeverity.Warning, Tr(
                                $"Recent Critical/Error events (last 24h):\n  • " + string.Join("\n  • ", errLines),
                                $"שגיאות קריטיות אחרונות ב-24 השעות האחרונות:\n  • " + string.Join("\n  • ", errLines)));
                        }
                        else
                        {
                            AddFinding(AiDiagnosisSeverity.Healthy, Tr(
                                "No critical or error events recorded in the last 24 hours.",
                                "לא נמצאו שגיאות קריטיות ביומן האירועים ב-24 השעות האחרונות."));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AddFinding(AiDiagnosisSeverity.Info, Tr(
                        $"Event log scan skipped: {ex.Message}",
                        $"סריקת יומן האירועים דולגה: {ex.Message}"));
                }
            }
        }

        // Standard helpful remediation actions
        if (target.IsWindowsAgent)
        {
            actions.Add(new AiSuggestedAction { Label = Tr("Flush DNS", "ניקוי DNS"), Kind = AiActionKind.RunQuickScript, Target = target, Argument = "ipconfig /flushdns" });
            if (worst >= AiDiagnosisSeverity.Warning)
            {
                actions.Add(new AiSuggestedAction { Label = Tr("Clear Temp Files", "ניקוי קבצים זמניים"), Kind = AiActionKind.RunQuickScript, Target = target, Argument = "Remove-Item \"$env:TEMP\\*\" -Recurse -Force -ErrorAction SilentlyContinue; 'Temp cleared'" });
                actions.Add(new AiSuggestedAction { Label = Tr("Restart PC", "הפעל מחדש"), Kind = AiActionKind.RestartEndpoint, Target = target, IsDanger = true });
            }
        }
        actions.Add(new AiSuggestedAction { Label = Tr("Open Services", "פתח שירותים"), Kind = AiActionKind.OpenTab, Argument = "Services", Target = target });
        actions.Add(new AiSuggestedAction { Label = Tr("Open PowerShell", "פתח PowerShell"), Kind = AiActionKind.OpenTab, Argument = "Shell", Target = target });

        var badge = worst switch
        {
            AiDiagnosisSeverity.Healthy => Tr("Healthy", "תקין"),
            AiDiagnosisSeverity.Warning => Tr("Warnings Found", "נמצאו אזהרות"),
            AiDiagnosisSeverity.Critical => Tr("Issues Detected", "נמצאו תקלות"),
            _ => Tr("Status", "סטטוס"),
        };

        return BuildMessage(target, worst, badge, findings, actions, preferHebrew);
    }

    private static AiChatMessage BuildMessage(
        MachineProfile target,
        AiDiagnosisSeverity severity,
        string badge,
        List<(AiDiagnosisSeverity Sev, string Text)> findings,
        List<AiSuggestedAction> actions,
        bool preferHebrew)
    {
        var sb = new StringBuilder();
        sb.AppendLine(preferHebrew
            ? $"סיכום אבחון עבור {target.DisplayTitle} ({target.Host}):"
            : $"Diagnosis summary for {target.DisplayTitle} ({target.Host}):");

        foreach (var (sev, text) in findings)
        {
            var icon = sev switch
            {
                AiDiagnosisSeverity.Healthy => "✓",
                AiDiagnosisSeverity.Warning => "⚠",
                AiDiagnosisSeverity.Critical or AiDiagnosisSeverity.Offline => "✖",
                _ => "•",
            };
            sb.AppendLine($"{icon} {text}");
        }

        return new AiChatMessage
        {
            IsUser = false,
            Sender = preferHebrew ? "סוכן AI (מקומי ללא API)" : "AI Diagnostics Agent (Local / No API)",
            Timestamp = DateTime.Now.ToString("HH:mm:ss"),
            Body = sb.ToString().TrimEnd(),
            Severity = severity,
            StatusBadge = badge,
            Actions = actions,
        };
    }

    private static bool MatchesEndpoint(string lowerPrompt, MachineProfile m)
    {
        if (!string.IsNullOrWhiteSpace(m.Host) && lowerPrompt.Contains(m.Host.ToLowerInvariant())) return true;
        if (!string.IsNullOrWhiteSpace(m.Name) && m.Name.Length >= 2 && lowerPrompt.Contains(m.Name.ToLowerInvariant())) return true;
        if (!string.IsNullOrWhiteSpace(m.DisplayTitle) && m.DisplayTitle.Length >= 2 && lowerPrompt.Contains(m.DisplayTitle.ToLowerInvariant())) return true;
        return false;
    }

    private static bool ContainsAny(string text, params string[] tokens)
        => tokens.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

    private static async Task<long?> PingAsync(string host, int timeoutMs)
    {
        try
        {
            using var p = new Ping();
            var reply = await p.SendPingAsync(host, timeoutMs);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch { return null; }
    }

    private static async Task<bool> TcpOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch { return false; }
    }
}
