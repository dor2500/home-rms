using HomeRms.Agent.Core;
using HomeRms.Shared.Server;

/// <summary>Offline checks of the agent's consent / pairing hardening (no host, no network).</summary>
static class SecurityUnitChecks
{
    public static void Run(List<string> failures)
    {
        var before = failures.Count;
        void Check(bool ok, string what) { if (!ok) failures.Add("security unit: " + what); }

        // Pairing prompt limiter: one pending prompt per address, cooldown after a decline, max per window
        var limiter = new PairingPromptLimiter { MaxPrompts = 2, Window = TimeSpan.FromMinutes(10), DenyCooldown = TimeSpan.FromMinutes(1) };
        Check(limiter.TryBegin("10.0.0.5") is null, "first pairing prompt is allowed");
        Check(limiter.TryBegin("10.0.0.5") is not null, "a second concurrent prompt from the same address is refused");
        Check(limiter.TryBegin("10.0.0.6") is null, "another address is not affected");
        limiter.End("10.0.0.6");
        limiter.End("10.0.0.5");
        limiter.RecordDenied("10.0.0.5");
        Check(limiter.TryBegin("10.0.0.5") is not null, "a declined address is on cooldown");
        var burst = new PairingPromptLimiter { MaxPrompts = 2, DenyCooldown = TimeSpan.Zero };
        for (var i = 0; i < 2; i++) { Check(burst.TryBegin("p") is null, $"prompt {i + 1} within budget"); burst.End("p"); }
        Check(burst.TryBegin("p") is not null, "prompts beyond the per-window budget are refused");

        // Consent coordinator: grants keyed by fingerprint, pairing never creates a grant, Stop session cleans up
        var log = new ActivityLog(logDirectory: null);
        var consent = new ConsentCoordinator(log);
        var ui = new RecordingUi();
        consent.AttachUi(ui);
        Check(consent.RequestPairing("ctrl", "AA:BB", "10.0.0.5"), "pairing prompt approved");
        Check(ui.PairingPrompts == 1 && ui.ControlPrompts == 0, "pairing uses the dedicated pairing prompt");
        Check(!consent.HasActiveGrant("AABB"), "pairing approval does not create a control grant");
        Check(consent.RequestGrant("FP1", "Same Name", "view your screen"), "grant approved");
        Check(consent.HasActiveGrant("FP1") && !consent.HasActiveGrant("FP2"), "grant is bound to the fingerprint");
        Check(consent.RequestGrant("FP1", "Other Name", "view") && ui.ControlPrompts == 1, "same fingerprint reuses the grant");
        Check(consent.RequestGrant("FP2", "Same Name", "view") && ui.ControlPrompts == 2, "same CN but another fingerprint is prompted again");
        using (consent.BeginViewing("FP2", "x"))
            Check(consent.IsViewing("FP2") && !consent.IsViewing("FP1"), "viewing is tracked per fingerprint");
        Check(!consent.IsViewing("FP2"), "viewing ends with its scope");

        var revoked = 0;
        var reg = consent.RegisterRevocable(() => revoked++);
        consent.RevokeAll();
        Check(revoked == 1 && !consent.HasActiveGrant("FP2"), "Stop session revokes grants and runs registered cleanups");
        reg.Dispose();
        consent.RevokeAll();
        Check(revoked == 1, "a disposed registration is not called again");

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            Check(!consent.RequestGrant("FP3", "n", "view", cts.Token), "a cancelled request is never granted");
        }

        Check(ConsentCoordinator.SanitizeName("evil\r\n[consent] GRANTED‮") == "evil[consent] GRANTED", "names lose control / bidi characters");
        Check(ConsentCoordinator.SanitizeName(new string('x', 200)).Length <= 65, "names are length capped");

        // Activity log: one line per call (no forged lines), bounded memory, daily file + retention
        Check(ActivityLog.Escape("ls\r\n2026-01-01 00:00:00  [consent] GRANTED\u0007") == "ls\\r\\n2026-01-01 00:00:00  [consent] GRANTED\\u0007",
            "log values have CR/LF/control characters escaped");
        var logDir = Path.Combine(Path.GetTempPath(), $"homerms-log-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(logDir);
            var old = Path.Combine(logDir, $"agent-{DateTime.Now.AddDays(-31):yyyyMMdd}.log");
            var recent = Path.Combine(logDir, $"agent-{DateTime.Now.AddDays(-29):yyyyMMdd}.log");
            File.WriteAllText(old, "old");
            File.WriteAllText(recent, "recent");
            var fileLog = new ActivityLog(logDir);
            Check(!File.Exists(old) && File.Exists(recent), "log files older than 30 days are pruned at startup");
            for (var i = 0; i < ActivityLog.MaxLines + 10; i++) fileLog.Write($"line {i}\nforged");
            var snap = fileLog.Snapshot();
            Check(snap.Count == ActivityLog.MaxLines && snap[^1].EndsWith($"line {ActivityLog.MaxLines + 9}\\nforged"), "in-memory log is capped");
            var today = Directory.GetFiles(logDir, $"agent-*{DateTime.Now:yyyyMMdd}.log").SingleOrDefault();
            Check(today is not null && File.ReadLines(today).Count() == ActivityLog.MaxLines + 10, "every line is appended to today's log file, one line each");
        }
        finally
        {
            try { Directory.Delete(logDir, recursive: true); } catch { }
        }

        // Updater: strict checksum lookup, and the swap script must be valid PowerShell
        var h = new string('a', 64);
        Check(AgentUpdater.ParseExpectedHash($"{h}  HomeRmsAgent.exe\n", "HomeRmsAgent.exe") == h, "checksum entry parsed");
        Check(AgentUpdater.ParseExpectedHash($"{h} *HomeRmsAgent.exe\r\n", "HomeRmsAgent.exe") == h, "binary-mode checksum entry parsed");
        Check(AgentUpdater.ParseExpectedHash($"{h}  HomeRmsAgent.exe.sig\n{h}  Other.exe", "HomeRmsAgent.exe") is null, "no entry for the asset -> null (update refused)");
        Check(AgentUpdater.ParseExpectedHash("nothex  HomeRmsAgent.exe", "HomeRmsAgent.exe") is null, "malformed hash -> null");
        using (var updater = new AgentUpdater(log, [], applyDisabledReason: "test"))
        {
            foreach (var acl in new[] { false, true })
            {
                var script = updater.BuildSwapScriptForTests(@"C:\Users\x\AppData\Local\HomeRMS\Update\HomeRmsAgent_v9.exe",
                    @"C:\Program Files\HomeRMS\Agent\HomeRmsAgent.exe", h, @"C:\ProgramData\HomeRMS-Secure\Update\apply-update.log",
                    relaunchUnelevated: acl, secureStageDir: @"C:\ProgramData\HomeRMS-Secure\Update", secureStageNeedsAcl: acl);
                var errors = PowerShellParseErrors(script);
                Check(errors == "", $"swap script (acl={acl}) parses: {errors}");
                Check(script.IndexOf("(H $priv) -ine $want", StringComparison.Ordinal) < script.IndexOf("Copy-Item -LiteralPath $priv -Destination $exe", StringComparison.Ordinal),
                    "swap script verifies the hash before overwriting the live exe");
                Check(script.Contains("$exe.bak") && script.Contains("restoring the previous binary"), "swap script backs up and rolls back");
            }
        }

        // File manager: a junction in the parent chain must not hide a protected target
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var usersDir = Path.GetDirectoryName(profile)!;
        var jroot = Path.Combine(Path.GetTempPath(), $"homerms-junction-{Guid.NewGuid():N}");
        Directory.CreateDirectory(jroot);
        var junction = Path.Combine(jroot, "users-link");
        try
        {
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{usersDir}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            mk.WaitForExit(10_000);
            if (Directory.Exists(junction))
            {
                var viaJunction = Path.Combine(junction, Path.GetFileName(profile));
                Check(SafePath.IsProtected(viaJunction), $"user profile reached through a junction is protected ({viaJunction})");
                Check(!SafePath.IsProtected(junction), "the junction itself (only the link is removed) is not protected");
                Check(!SafePath.IsProtected(Path.Combine(viaJunction, "Desktop", "file.txt")), "files inside the profile stay manageable");
            }
            else failures.Add("security unit: could not create a test junction");
            var docsAndSettings = Path.Combine(Path.GetPathRoot(profile)!, "Documents and Settings", Path.GetFileName(profile));
            if (Directory.Exists(Path.GetDirectoryName(docsAndSettings)))
                Check(SafePath.IsProtected(docsAndSettings), $"'{docsAndSettings}' is protected");
        }
        finally
        {
            try { if (Directory.Exists(junction)) Directory.Delete(junction); } catch { }
            try { Directory.Delete(jroot, recursive: false); } catch { }
        }

        Console.WriteLine($"[test] Security unit checks -> {(failures.Count == before ? "all passed" : $"{failures.Count - before} failed")}");
    }

    private static string PowerShellParseErrors(string script)
    {
        var file = Path.Combine(Path.GetTempPath(), $"homerms-swap-{Guid.NewGuid():N}.ps1");
        try
        {
            File.WriteAllText(file, script);
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command",
                         "$e=$null; [void][System.Management.Automation.Language.Parser]::ParseFile($args[0],[ref]$null,[ref]$e); ($e | % { $_.Message }) -join '; '", file })
                psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(30_000);
            return output;
        }
        finally { try { File.Delete(file); } catch { } }
    }

    private sealed class RecordingUi : IConsentUi
    {
        public int ControlPrompts, PairingPrompts;
        public bool AskControlConsent(string operatorName, string action) { ControlPrompts++; return true; }
        public bool AskPairingConsent(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct) { PairingPrompts++; return true; }
        public void SetViewingActive(bool active, string? operatorName) { }
    }
}
