using System.Net.NetworkInformation;
using System.Net.Sockets;
using HomeRms.Shared;
using HomeRms.Shared.Security;

namespace HomeRms.Agent.Linux.Core;

/// <summary>
/// Local administration commands (run on the device as root, e.g. <c>sudo /opt/homerms-agent/HomeRmsAgent --show-pins</c>).
/// They work on the same files as the running service, which picks up pin changes without a restart.
/// </summary>
public static class AgentCli
{
    public const string ServiceUnit = "homerms-agent.service";
    public const string OtpIssuer = "HomeRMS-Agent";

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--enable-2fa", "--disable-2fa", "--show-2fa", "--pair-code",
        "--pin", "--reset-pins", "--show-pins", "--status", "--revoke-sessions",
    };

    public static bool IsCommand(string[] args) => args.Any(Commands.Contains);

    public static int Run(string[] args, TextWriter o, string? pinStorePath = null)
    {
        var cmd = args.First(Commands.Contains).ToLowerInvariant();
        try
        {
            return cmd switch
            {
                "--enable-2fa" => Enable2Fa(o, show: true),
                "--show-2fa" => Show2Fa(o),
                "--disable-2fa" => Disable2Fa(o),
                "--pair-code" => PairCode(o),
                "--pin" => Pin(args, o, pinStorePath),
                "--reset-pins" => ResetPins(o, pinStorePath),
                "--show-pins" or "--status" => ShowPins(o, pinStorePath),
                "--revoke-sessions" => RevokeSessions(o),
                _ => Help(o),
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            o.WriteLine($"Permission denied ({ex.Message}). Run this command with sudo.");
            return 13;
        }
    }

    public static int Help(TextWriter o)
    {
        o.WriteLine("""
            Home RMS Endpoint Agent (Linux)

            Run the agent:
              HomeRmsAgent [--port 7443] [--auto-consent] [--log-file <path>]
                --auto-consent   grant screen/control sessions to ALREADY PAIRED controllers without a prompt
                                 (headless servers). It never pairs a new controller.

            Pairing (one controller is pinned by its certificate fingerprint; nothing else can connect):
              --enable-2fa       require a 6-digit authenticator code to pair; prints the secret / QR code
              --show-2fa         print the 2FA secret / QR code again
              --disable-2fa      pair only through the on-screen Allow prompt (desktop sessions)
              --pair-code        print the current 6-digit pairing code (no authenticator app needed)
              --pin <sha256> [--label <name>]
                                 pre-pin a controller fingerprint (shown in the controller / About)
              --show-pins        list pinned controllers, 2FA state and file locations
              --reset-pins       unpin every controller and end live sessions (re-pair afterwards)
              --revoke-sessions  end all live screen / control / shell sessions now (sends SIGUSR1 to the service)
            """);
        return 0;
    }

    // ---------------- 2FA ----------------

    private static int Enable2Fa(TextWriter o, bool show)
    {
        var cfg = TwoFactorStore.LoadAgent();
        if (!cfg.RequireOnStartupOrPair)
        {
            cfg = cfg with { RequireOnStartupOrPair = true };
            TwoFactorStore.SaveAgent(cfg);
        }
        o.WriteLine("2FA pairing is ON: a controller can only pair after entering the current 6-digit code.");
        if (show) Print2Fa(o, cfg);
        return 0;
    }

    private static int Show2Fa(TextWriter o)
    {
        var cfg = TwoFactorStore.LoadAgent();
        o.WriteLine(cfg.RequireOnStartupOrPair ? "2FA pairing is ON." : "2FA pairing is OFF (enable it with --enable-2fa).");
        Print2Fa(o, cfg);
        return 0;
    }

    private static int Disable2Fa(TextWriter o)
    {
        var cfg = TwoFactorStore.LoadAgent();
        if (cfg.RequireOnStartupOrPair) TwoFactorStore.SaveAgent(cfg with { RequireOnStartupOrPair = false });
        o.WriteLine("2FA pairing is OFF. New controllers can only pair through the on-screen Allow prompt (needs a desktop),");
        o.WriteLine("or with --pin <sha256>.");
        return 0;
    }

    private static int PairCode(TextWriter o)
    {
        var cfg = TwoFactorStore.LoadAgent();
        if (!cfg.RequireOnStartupOrPair)
        {
            o.WriteLine("2FA pairing is OFF. Run --enable-2fa first.");
            return 2;
        }
        o.WriteLine($"Pairing code: {TotpHelper.ComputeCode(cfg.TotpSecret)}  (valid ~{TotpHelper.SecondsRemaining()} more seconds; each code works once)");
        return 0;
    }

    private static void Print2Fa(TextWriter o, TwoFactorConfig cfg)
    {
        var uri = TotpHelper.BuildOtpAuthUri(OtpIssuer, Environment.MachineName, cfg.TotpSecret);
        o.WriteLine();
        o.WriteLine("Add this to an authenticator app (Google / Microsoft Authenticator, Bitwarden, 1Password):");
        o.WriteLine($"  Secret : {Group(cfg.TotpSecret)}");
        o.WriteLine($"  URI    : {uri}");
        try
        {
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.L);
            o.WriteLine(new QRCoder.AsciiQRCode(data).GetGraphicSmall());
        }
        catch { /* QR is a convenience; the secret above is enough */ }
        o.WriteLine("Keep this secret private (it is stored 0600 under the agent's security directory).");
        o.WriteLine("No authenticator app? 'sudo HomeRmsAgent --pair-code' prints the current code.");
    }

    private static string Group(string s) =>
        string.Join(' ', Enumerable.Range(0, (s.Length + 3) / 4).Select(i => s.Substring(i * 4, Math.Min(4, s.Length - i * 4))));

    // ---------------- Pins ----------------

    /// <summary>
    /// Accepts "AB:CD:...", "abcd..." or space separated hex. Returns the 64-hex-digit form, or null when the
    /// text contains anything else (so a typo can never be "normalized" into some other fingerprint).
    /// </summary>
    public static string? ParseFingerprint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) t = t[7..];
        if (t.Any(c => !Uri.IsHexDigit(c) && c is not (':' or ' ' or '-'))) return null;
        var hex = ControllerIdentity.NormalizeFingerprint(t);
        return hex.Length == 64 ? hex : null;
    }

    private static int Pin(string[] args, TextWriter o, string? storePath)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, "--pin", StringComparison.OrdinalIgnoreCase));
        var fp = i + 1 < args.Length ? ParseFingerprint(args[i + 1]) : null;
        if (fp is null)
        {
            o.WriteLine("Usage: --pin <sha256 fingerprint, 64 hex digits> [--label <name>]");
            return 2;
        }
        var li = Array.FindIndex(args, a => string.Equals(a, "--label", StringComparison.OrdinalIgnoreCase));
        var label = li >= 0 && li + 1 < args.Length ? args[li + 1].Trim() : "pinned from the command line";
        if (label.Length > 64) label = label[..64];
        TrustedControllerStore.AddPinned(fp, label, storePath);
        o.WriteLine($"Pinned controller {fp[..16]}... ('{label}'). It can connect now; no restart needed.");
        return 0;
    }

    private static int ResetPins(TextWriter o, string? storePath)
    {
        var count = TrustedControllerStore.Load(storePath).Count;
        TrustedControllerStore.ClearAll(storePath);
        o.WriteLine($"Removed {count} pinned controller(s). The next controller must pair again (2FA code or on-screen Allow).");
        if (storePath is null) RevokeSessions(o);
        return 0;
    }

    private static int ShowPins(TextWriter o, string? storePath)
    {
        var path = storePath ?? TrustedControllerStore.DefaultStorePath;
        var pins = TrustedControllerStore.Load(storePath);
        o.WriteLine($"Pin store      : {path}");
        o.WriteLine($"Security dir   : {ControllerIdentity.SecurityDir}  (2FA secret: agent-2fa.dpapi)");
        o.WriteLine($"Certificates   : {RmsPaths.CertDir}");
        if (storePath is null)
        {
            try { o.WriteLine($"2FA pairing    : {(TwoFactorStore.LoadAgent().RequireOnStartupOrPair ? "ON" : "OFF")}"); }
            catch (Exception ex) { o.WriteLine($"2FA pairing    : unreadable ({ex.Message})"); }
        }
        if (TrustedControllerStore.LastLoadError is { } err) o.WriteLine($"WARNING        : {err} (every controller is refused; --reset-pins recovers)");
        o.WriteLine(pins.Count == 0 ? "Pinned         : none (waiting for the first controller to pair)" : $"Pinned         : {pins.Count}");
        foreach (var p in pins)
            o.WriteLine($"  {p.Sha256}  {p.Label}  (since {p.PinnedAt.ToLocalTime():yyyy-MM-dd HH:mm})");
        return 0;
    }

    // ---------------- Sessions ----------------

    private static int RevokeSessions(TextWriter o)
    {
        var code = DesktopSession.Run("systemctl", ["kill", "--kill-whom=main", "--signal=SIGUSR1", ServiceUnit], TimeSpan.FromSeconds(10));
        if (code == 0)
        {
            o.WriteLine($"Sent SIGUSR1 to {ServiceUnit}: all live sessions and grants are revoked.");
            return 0;
        }
        o.WriteLine($"Could not signal {ServiceUnit} (not running as a systemd service?). For a manual run: kill -USR1 <agent pid>");
        return 1;
    }

    // ---------------- Startup hints (service mode) ----------------

    /// <summary>Logs where state lives and, while nothing is pinned, how to pair this agent.</summary>
    public static void LogStartupHints(ActivityLog log, int port, bool autoConsent)
    {
        log.Write($"[security] pin store: {TrustedControllerStore.DefaultStorePath}; 2FA/identity: {ControllerIdentity.SecurityDir}");
        if (autoConsent)
            log.Write("[consent] --auto-consent: screen/control sessions of PAIRED controllers are granted without a prompt (pairing is never automatic)");

        if (TrustedControllerStore.HasPinned()) return;
        bool twoFa;
        try { twoFa = TwoFactorStore.LoadAgent().RequireOnStartupOrPair; }
        catch { twoFa = false; }

        var addr = string.Join(", ", LanAddresses().Select(a => $"{a}:{port}"));
        if (twoFa)
            log.Write($"[pairing] no controller paired yet. In the controller connect to {addr} and enter the 6-digit code " +
                      "from your authenticator app (or run 'sudo HomeRmsAgent --pair-code' on this device).");
        else if (DesktopSession.HasDisplay)
            log.Write($"[pairing] no controller paired yet. Connect from the controller to {addr} and click Allow on this screen.");
        else
            log.Write("[pairing] no controller paired yet and this agent is headless with 2FA pairing OFF: nobody can pair. " +
                      "Run 'sudo HomeRmsAgent --enable-2fa' (recommended) or 'sudo HomeRmsAgent --pin <controller sha256>'.");
    }

    public static IEnumerable<string> LanAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>
    /// When running as root, use root's home from /etc/passwd regardless of how we were started (systemd,
    /// sudo, sudo -E) so the service and these commands always share the same pin store / 2FA files.
    /// </summary>
    public static void NormalizeRootHome()
    {
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess) return;
        string? home = null;
        try
        {
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var f = line.Split(':');
                if (f.Length >= 6 && f[2] == "0") { home = f[5]; break; }
            }
        }
        catch { /* keep the environment as is */ }
        if (string.IsNullOrWhiteSpace(home)) return;
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", null);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
    }

}
