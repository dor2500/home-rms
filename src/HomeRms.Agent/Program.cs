using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Agent.Features;
using HomeRms.Agent.Server;
using HomeRms.Agent.Ui;
using HomeRms.Shared;
using HomeRms.Shared.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent;

[SupportedOSPlatform("windows")]
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // UI language: --lang en|he|auto (or HOMERMS_LANG) for this run, else the tray choice, else Windows' language.
        var langArg = ParseStringArg(args, "--lang") ?? Environment.GetEnvironmentVariable("HOMERMS_LANG");
        if (!string.IsNullOrWhiteSpace(langArg)) L.SetLanguage(langArg);
        else LanguagePreference.Apply(TrayApplicationContext.LanguageApp);

        if (ParseStringArg(args, "--pin") is { } pinFp && !string.IsNullOrWhiteSpace(pinFp))
        {
            TrustedControllerStore.AddPinned(pinFp, "Pinned Controller");
        }
        if (args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase) || a.Equals("--install-service", StringComparison.OrdinalIgnoreCase)))
        {
            InstallAgent(args);
            return;
        }
        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("--uninstall-service", StringComparison.OrdinalIgnoreCase)))
        {
            UninstallAgent(args);
            return;
        }

        // Opt-in elevation: "HomeRmsAgent.exe --elevate" relaunches itself via the UAC prompt so
        // system-level controls (services, Windows Update, registry HKLM...) work. By default the
        // agent stays un-elevated (least privilege).
        if (args.Any(a => string.Equals(a, "--elevate", StringComparison.OrdinalIgnoreCase)) && !SystemOps.IsElevated())
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath!,
                    Arguments = string.Join(" ", args.Where(a => !string.Equals(a, "--elevate", StringComparison.OrdinalIgnoreCase))),
                    UseShellExecute = true,
                    Verb = "runas"
                });
            }
            catch { /* user cancelled the UAC prompt */ }
            return;
        }

        // UI-only preview: opens the main window without the gRPC host, discovery, firewall or
        // certificate changes. Update checks work; installing is refused. Used for screenshots/QA.
        if (args.Any(a => string.Equals(a, "--ui-preview", StringComparison.OrdinalIgnoreCase)))
        {
            RunUiPreview(args);
            return;
        }

        // First-run bootstrap: automatically deploy/sync the embedded deployment PKI
        // into %ProgramData%\HomeRMS\certs so the end-user PC trusts and presents the
        // exact same CA chain as the Controller with zero manual setup.
        DevCertificates.EnsureDeploymentCertificates(RmsPaths.CertDir, RmsPaths.CertPassword);

        var port = ParsePort(args, RmsPaths.DefaultPort);
        var autoConsent = args.Any(a => string.Equals(a, "--auto-consent", StringComparison.OrdinalIgnoreCase));
        var showWindow = args.Any(a => string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase));
        var screenshotPath = ParseStringArg(args, "--screenshot");

        // Ensure Windows Firewall allows incoming LAN connections on the Agent port (best-effort)
        EnsureFirewallRules(port);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        var log = new ActivityLog();
        var consent = new ConsentCoordinator(log);

        using var updater = new AgentUpdater(log, args);
        var host = AgentHost.Build(consent, log, port, updater: updater);
        try
        {
            host.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.T("Home RMS agent could not start listening:\n\n{0}", ex.Message),
                L.T("Home RMS"), MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1, HomeRms.Agent.Ui.Theme.MessageOptions);
            return;
        }

        using var discovery = new DiscoveryResponder(port, log);
        discovery.Start();

        updater.Start();

        log.Write("[agent] started (PKI certificates synced)");
        Application.Run(new TrayApplicationContext(consent, log, port, updater, autoConsent, screenshotPath, showWindow));

        log.Write("[agent] shutting down");
        host.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }

    private static void RunUiPreview(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        var log = new ActivityLog();
        // --preview-version 2.1.0 pretends to be an older build so the "update available" state can be reviewed
        Version? fakeVersion = ParseStringArg(args, "--preview-version") is { } pv && Version.TryParse(pv, out var v) ? v : null;
        using var updater = new AgentUpdater(log, args, fakeVersion, applyDisabledReason: "Installing updates is disabled in UI preview mode.");
        log.Write("[agent] UI preview mode (no gRPC host, discovery or firewall changes)");

        using var form = new MainForm(log, RmsPaths.DefaultPort, updater, preview: true);
        var shot = ParseStringArg(args, "--screenshot-updates");
        // --preview-session "<operator>": render the main window with an active remote session (and the
        // floating session panel; --screenshot-session-panel <png> captures that panel).
        // --preview-waiting "<operator>": the "Waiting for your approval" state. --preview-page 0|1|2: the tab.
        var previewOperator = ParseStringArg(args, "--preview-session");
        if (previewOperator is not null) form.SetSession(previewOperator);
        if (ParseStringArg(args, "--preview-waiting") is { } waitingOperator) form.SetWaiting(waitingOperator);
        if (int.TryParse(ParseStringArg(args, "--preview-page"), out var page)) form.ShowPage(Math.Clamp(page, 0, 2));
        var panelShot = ParseStringArg(args, "--screenshot-session-panel");
        if (panelShot is not null)
        {
            using var panel = new SessionPanel(() => { });
            panel.ShowFor(previewOperator ?? "Dor (Office-PC)");
            var until = DateTime.UtcNow.AddMilliseconds(1300);
            while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
            Theme.CaptureForm(panel, panelShot);
            if (shot is null) return;
        }
        // --screenshot-consent / --screenshot-pairing <png>: render the consent prompts with sample data.
        // --screenshot-consent-arming <png>: the access prompt while Allow is still disarmed.
        // --screenshot-banner / --screenshot-2fa / --screenshot-about / --screenshot-tray <png>: the other surfaces.
        var consentShot = ParseStringArg(args, "--screenshot-consent");
        var armingShot = ParseStringArg(args, "--screenshot-consent-arming");
        var pairingShot = ParseStringArg(args, "--screenshot-pairing");
        var bannerShot = ParseStringArg(args, "--screenshot-banner");
        var twoFaShot = ParseStringArg(args, "--screenshot-2fa");
        var aboutShot = ParseStringArg(args, "--screenshot-about");
        var trayShot = ParseStringArg(args, "--screenshot-tray");
        if (consentShot is not null || armingShot is not null || pairingShot is not null || bannerShot is not null ||
            twoFaShot is not null || aboutShot is not null || trayShot is not null)
        {
            if (consentShot is not null)
            {
                ConsentPrompt.PreviewScreenshotPath = consentShot;
                ConsentPrompt.Show(new ConsentRequest("Dor (Office-PC)", "view your screen", "192.168.1.20:52114"));
            }
            if (armingShot is not null)
            {
                ConsentPrompt.PreviewScreenshotPath = armingShot;
                ConsentPrompt.PreviewCaptureDelay = TimeSpan.FromMilliseconds(500);
                ConsentPrompt.Show("Dor (Office-PC)", "view your screen");
            }
            if (pairingShot is not null)
            {
                ConsentPrompt.PreviewScreenshotPath = pairingShot;
                ConsentPrompt.ShowPairing("HOMERMS-CONTROLLER", "3F:A1:9C:42:7B:D0:5E:11:88:C3:0A:6F:B2:94:E7:1D:" +
                    "50:2C:AF:63:D8:47:19:BE:05:7A:C1:3E:92:F4:6B:08", "192.168.1.20:52114");
            }
            if (bannerShot is not null)
            {
                using var banner = new ViewingBanner(() => { });
                banner.ShowFor("Dor (Office-PC)");
                var until = DateTime.UtcNow.AddMilliseconds(900);
                while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
                Theme.CaptureForm(banner, bannerShot);
            }
            if (twoFaShot is not null)
            {
                // Sample secret: the stored 2FA configuration is never read or written in preview mode.
                TrayApplicationContext.Show2FaDialog(new TwoFactorConfig("JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", true, false), twoFaShot);
            }
            if (aboutShot is not null) TrayApplicationContext.ShowAbout(aboutShot);
            if (trayShot is not null)
            {
                using var ctx = new TrayApplicationContext(new ConsentCoordinator(log), log, RmsPaths.DefaultPort, updater, preview: true);
                ctx.CaptureTrayMenu(trayShot);
            }
            if (shot is null) return;
        }
        form.Shown += async (_, _) =>
        {
            try { await updater.CheckAsync(); }
            catch (Exception ex) { log.Write($"[updater] preview check failed: {ex.Message}"); }
            if (shot is null) return;
            await Task.Delay(800); // let the BeginInvoke'd status update paint
            form.SaveScreenshot(shot);
            form.ForceClose();
        };
        Application.Run(form);
    }

    private static void EnsureFirewallRules(int port)
    {
        try
        {
            var markerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HomeRMS", $"fw-v2-{port}.done");
            if (File.Exists(markerPath)) return;

            // v2: accept the mTLS port from every private / VPN range (other subnets, VLANs, Tailscale's
            // 100.64.0.0/10), not just the local subnet, on any network profile (VPN adapters are often
            // "Public"). Every call is still mutually authenticated and limited to pinned Controllers.
            const string privateRanges = "LocalSubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,100.64.0.0/10,fc00::/7,fe80::/10";
            var tcpRule = $"Home RMS Agent (mTLS TCP {port})";
            RunNetsh($"advfirewall firewall delete rule name=\"{tcpRule}\"");
            RunNetsh($"advfirewall firewall add rule name=\"{tcpRule}\" dir=in action=allow protocol=TCP localport={port} remoteip={privateRanges} profile=any");
            RunNetsh($"advfirewall firewall delete rule name=\"Home RMS Agent (Discovery UDP {DiscoveryResponder.DiscoveryUdpPort})\"");
            RunNetsh($"advfirewall firewall add rule name=\"Home RMS Agent (Discovery UDP {DiscoveryResponder.DiscoveryUdpPort})\" dir=in action=allow protocol=UDP localport={DiscoveryResponder.DiscoveryUdpPort} remoteip=LocalSubnet profile=private,domain");

            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(markerPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch
        {
            // Non-fatal if running without elevation
        }
    }

    private static void RunNetsh(string arguments) => RunCommand("netsh", arguments);

    private static void RunCommand(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        proc?.WaitForExit(3000);
    }

    private static int ParsePort(string[] args, int fallback)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p))
                return p;
        return fallback;
    }

    private static string? ParseStringArg(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private static void InstallAgent(string[] args)
    {
        var silent = args.Any(a => a is "--silent" or "/S");
        // Elevated: %ProgramFiles% (only administrators can modify it), because the SYSTEM boot task and
        // the RL-HIGHEST logon task run this exe. Installing those tasks for an exe in the user-writable
        // %LOCALAPPDATA% would let any unprivileged process replace it and run as SYSTEM.
        // --dir <folder> (used by HomeRmsAgent-Setup.exe) overrides the folder; a custom folder that ordinary users
        // can write to never gets the elevated tasks (IsAdminOnlyInstallDir below falls back to the per-user Run key).
        var elevated = SystemOps.IsElevated();
        var installDir = ParseStringArg(args, "--dir") is { Length: > 0 } customDir
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(customDir.Trim('"')))
            : DefaultInstallDir(elevated);
        var targetExe = Path.Combine(installDir, "HomeRmsAgent.exe");

        foreach (var p in Process.GetProcessesByName("HomeRmsAgent"))
        {
            if (p.Id != Environment.ProcessId)
                try { p.Kill(); p.WaitForExit(3000); } catch { }
        }

        Directory.CreateDirectory(installDir);
        var srcExe = Environment.ProcessPath!;
        if (!string.Equals(srcExe, targetExe, StringComparison.OrdinalIgnoreCase))
            File.Copy(srcExe, targetExe, overwrite: true);

        // Register Windows Startup: when installed as Administrator, use an elevated Scheduled Task
        // (RL HIGHEST) so SendInput can control elevated windows (Task Manager, Admin PowerShell, Settings)
        // without being blocked by Windows UIPI.
        var noAutoStart = args.Any(a => string.Equals(a, "--no-autostart", StringComparison.OrdinalIgnoreCase));
        if (!noAutoStart)
        {
            if (elevated && IsAdminOnlyInstallDir(installDir))
            {
                RunCommand("schtasks.exe", $"/Create /TN \"HomeRmsAgent\" /TR \"\\\"{targetExe}\\\"\" /SC ONLOGON /RL HIGHEST /F");
                RunCommand("schtasks.exe", $"/Create /TN \"HomeRmsAgentBoot\" /TR \"\\\"{targetExe}\\\"\" /SC ONSTART /RU SYSTEM /RL HIGHEST /F");
                using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                runKey?.DeleteValue("HomeRmsAgent", throwOnMissingValue: false);
            }
            else
            {
                if (elevated)
                {
                    // Never leave an elevated / SYSTEM task pointing at a folder users can write to
                    RunCommand("schtasks.exe", "/Delete /TN \"HomeRmsAgent\" /F");
                    RunCommand("schtasks.exe", "/Delete /TN \"HomeRmsAgentBoot\" /F");
                }
                using var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                runKey.SetValue("HomeRmsAgent", $"\"{targetExe}\"");
            }
        }
        else if (elevated)
        {
            // An old install may have registered SYSTEM tasks for a user-writable copy
            RunCommand("schtasks.exe", "/Delete /TN \"HomeRmsAgentBoot\" /F");
        }

        // Register in Apps & Features
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        var verStr = ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.2.0";
        using (var uninst = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
        {
            uninst.SetValue("DisplayName", "Home RMS Endpoint Agent");
            uninst.SetValue("DisplayVersion", verStr);
            uninst.SetValue("Publisher", "Home RMS (dor2500)");
            uninst.SetValue("DisplayIcon", $"{targetExe},0");
            uninst.SetValue("InstallLocation", installDir);
            uninst.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            uninst.SetValue("URLInfoAbout", "https://github.com/dor2500/home-rms");
            uninst.SetValue("UninstallString", $"\"{targetExe}\" --uninstall");
            uninst.SetValue("QuietUninstallString", $"\"{targetExe}\" --uninstall --silent");
            uninst.SetValue("EstimatedSize", (int)(new FileInfo(targetExe).Length / 1024), RegistryValueKind.DWord);
            uninst.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninst.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        EnsureFirewallRules(RmsPaths.DefaultPort);
        // --no-launch: the setup wizard starts the agent itself (or not, if "Launch agent now" is off)
        if (!args.Any(a => string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase)))
            Process.Start(new ProcessStartInfo { FileName = targetExe, UseShellExecute = true });

        if (!silent)
            MessageBox.Show(L.T("Home RMS Agent installed to:\n{0}\n\nIt will start automatically with Windows and auto-update from GitHub.", installDir),
                L.T("Home RMS Agent — Installed"), MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, HomeRms.Agent.Ui.Theme.MessageOptions);
    }

    /// <summary>True when unprivileged users cannot write to <paramref name="dir"/> (e.g. under %ProgramFiles%).</summary>
    private static bool IsAdminOnlyInstallDir(string dir)
    {
        try
        {
            var sec = new DirectoryInfo(dir).GetAccessControl();
            var users = new System.Security.Principal.SecurityIdentifier[]
            {
                new(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                new(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null),
                new(System.Security.Principal.WellKnownSidType.WorldSid, null),
                new(System.Security.Principal.WellKnownSidType.InteractiveSid, null),
            };
            const System.Security.AccessControl.FileSystemRights write =
                System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.AppendData |
                System.Security.AccessControl.FileSystemRights.Delete | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles |
                System.Security.AccessControl.FileSystemRights.ChangePermissions | System.Security.AccessControl.FileSystemRights.TakeOwnership;
            foreach (System.Security.AccessControl.FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
            {
                if (r.AccessControlType != System.Security.AccessControl.AccessControlType.Allow) continue;
                if (users.Contains(r.IdentityReference) && (r.FileSystemRights & write) != 0) return false;
            }
            return true;
        }
        catch { return false; }
    }

    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\HomeRmsAgent";

    /// <summary>%ProgramFiles%\HomeRMS\Agent when elevated, else %LocalAppData%\Programs\HomeRMS\Agent.</summary>
    private static string DefaultInstallDir(bool elevated) => elevated
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HomeRMS", "Agent")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HomeRMS", "Agent");

    /// <summary>
    /// --uninstall [--silent]: stops the agent, removes the startup task / Run entry, the Apps &amp; Features entry,
    /// the firewall rules (when elevated) and the installed files. Settings, pinned controllers and certificates
    /// (%ProgramData%\HomeRMS, %LocalAppData%\HomeRMS) are kept for a reinstall.
    /// </summary>
    private static void UninstallAgent(string[] args)
    {
        var silent = args.Any(a => a is "--silent" or "/S");
        string? installDir;
        using (var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath))
            installDir = key?.GetValue("InstallLocation") as string;
        var self = Path.GetFullPath(Environment.ProcessPath!);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            // Not registered: only clean a default install folder this exe runs from (never e.g. a download folder)
            var selfDir = Path.GetDirectoryName(self)!;
            installDir = new[] { DefaultInstallDir(true), DefaultInstallDir(false) }
                .FirstOrDefault(d => string.Equals(Path.GetFullPath(d), selfDir, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var p in Process.GetProcessesByName("HomeRmsAgent"))
        {
            if (p.Id != Environment.ProcessId)
                try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
        RunCommand("schtasks.exe", "/Delete /TN \"HomeRmsAgent\" /F");
        RunCommand("schtasks.exe", "/Delete /TN \"HomeRmsAgentBoot\" /F");
        using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            runKey?.DeleteValue("HomeRmsAgent", throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);

        // Firewall rules need administrator rights (as when they were added); the markers make a reinstall add them again.
        if (SystemOps.IsElevated())
        {
            RunNetsh($"advfirewall firewall delete rule name=\"Home RMS Agent (mTLS TCP {RmsPaths.DefaultPort})\"");
            RunNetsh($"advfirewall firewall delete rule name=\"Home RMS Agent (Discovery UDP {DiscoveryResponder.DiscoveryUdpPort})\"");
        }
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS");
            if (Directory.Exists(dataDir))
                foreach (var marker in Directory.EnumerateFiles(dataDir, "fw-v2-*.done")) File.Delete(marker);
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
            DeleteInstalledFiles(Path.GetFullPath(installDir), self);

        if (!silent)
            MessageBox.Show(L.T("Home RMS Agent has been uninstalled from this computer."),
                L.T("Home RMS Agent — Uninstalled"), MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, HomeRms.Agent.Ui.Theme.MessageOptions);
    }

    /// <summary>
    /// Deletes HomeRmsAgent.exe (+ update leftovers) from <paramref name="installDir"/>, then the folder and its
    /// "HomeRMS" parent when empty. The running exe cannot delete itself, so that part is finished by a hidden
    /// PowerShell that waits for this process to exit.
    /// </summary>
    private static void DeleteInstalledFiles(string installDir, string self)
    {
        var exe = Path.Combine(installDir, "HomeRmsAgent.exe");
        var files = new List<string> { exe, Path.Combine(installDir, "HomeRmsAgent.pdb") };
        files.AddRange(Directory.EnumerateFiles(installDir, "HomeRmsAgent.exe.*")
            .Where(f => Path.GetExtension(f) is ".bak" or ".new" || Path.GetFileName(f).Contains(".exe.old", StringComparison.OrdinalIgnoreCase)));
        var dirs = new List<string> { installDir };
        var parent = Path.GetDirectoryName(installDir);
        if (parent is not null && Path.GetFileName(parent).Equals("HomeRMS", StringComparison.OrdinalIgnoreCase)) dirs.Add(parent);

        var deferred = new List<string>();
        foreach (var f in files)
        {
            if (string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) { deferred.Add(f); continue; }
            try { if (File.Exists(f)) File.Delete(f); } catch { deferred.Add(f); }
        }
        if (deferred.Count == 0)
        {
            foreach (var d in dirs)
                try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
            return;
        }

        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var script =
            $"$p = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; if ($p) {{ [void]$p.WaitForExit(60000) }}\n" +
            $"foreach ($f in @({string.Join(",", deferred.Select(Q))})) {{ for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $f); $i++) {{ Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; if (Test-Path -LiteralPath $f) {{ Start-Sleep -Milliseconds 250 }} }} }}\n" +
            $"foreach ($d in @({string.Join(",", dirs.Select(Q))})) {{ if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force)) {{ Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue }} }}\n";
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " +
                            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)),
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(), // never hold the install folder open
            })?.Dispose();
        }
        catch { /* the files stay; uninstalling still unregistered everything */ }
    }
}
