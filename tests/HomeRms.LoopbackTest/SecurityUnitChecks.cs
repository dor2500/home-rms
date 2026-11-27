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

        Console.WriteLine($"[test] Security unit checks -> {(failures.Count == before ? "all passed" : $"{failures.Count - before} failed")}");
    }

    private sealed class RecordingUi : IConsentUi
    {
        public int ControlPrompts, PairingPrompts;
        public bool AskControlConsent(string operatorName, string action) { ControlPrompts++; return true; }
        public bool AskPairingConsent(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct) { PairingPrompts++; return true; }
        public void SetViewingActive(bool active, string? operatorName) { }
    }
}
