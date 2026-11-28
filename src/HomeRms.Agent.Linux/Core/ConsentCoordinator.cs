using System.Text.RegularExpressions;
using HomeRms.Shared.Localization;
namespace HomeRms.Agent.Linux.Core;

/// <summary>
/// Gatekeeper for interactive screen/input control and controller pairing on Linux.
/// <list type="bullet">
/// <item><see cref="RequestGrant"/>: session consent for an ALREADY PINNED controller (every caller passed the
/// pinning interceptor). zenity / kdialog prompt on a desktop; <c>--auto-consent</c> grants it without a prompt.</item>
/// <item><see cref="ApprovePairing"/>: permanently pinning a NEW controller. Never automatic: it needs an on-screen
/// "Allow", 2FA pairing (<c>--enable-2fa</c>) or a pre-pinned fingerprint (<c>--pin</c>).</item>
/// </list>
/// <see cref="RevokeAll"/> (SIGUSR1 / <c>--revoke-sessions</c>) ends every grant and cancels live sessions.
/// </summary>
public sealed class ConsentCoordinator(ActivityLog log, bool autoConsent)
{
    private static readonly TimeSpan GrantDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _promptGate = new(1, 1); // one dialog on screen at a time
    private DateTimeOffset _grantUntil = DateTimeOffset.MinValue;
    private string? _grantedOperator;
    private CancellationTokenSource _sessions = new();

    /// <summary>Cancelled by <see cref="RevokeAll"/>: long-running sessions link their RPC token with it.</summary>
    public CancellationToken SessionToken
    {
        get { lock (_gate) return _sessions.Token; }
    }

    /// <summary>Session consent (view screen / control) for a pinned controller.</summary>
    public bool RequestGrant(string operatorName, string action)
    {
        if (HasActiveGrant(operatorName))
        {
            log.Write($"[consent] reusing active grant for '{operatorName}' ({action})");
            return true;
        }

        if (autoConsent)
        {
            // Only reachable for pinned controllers: auto-consent never pins anybody (see ApprovePairing).
            log.Write($"[consent] auto-consent: '{operatorName}' may {action}");
            Grant(operatorName);
            return true;
        }

        return Prompt(operatorName, action, grantSession: true);
    }

    /// <summary>
    /// Approval to permanently pin a new controller (passed to ControllerPairing.EnsurePairedViaConsent).
    /// Requires a human at the screen; <c>--auto-consent</c> does NOT apply.
    /// </summary>
    public bool ApprovePairing(string operatorName, string action)
    {
        if (!DesktopSession.HasDisplay)
        {
            log.Write($"[pairing] refused to pin '{operatorName}': no desktop to confirm on. " +
                      "Pair headless with 2FA ('HomeRmsAgent --enable-2fa', then enter the code in the controller) " +
                      "or pre-pin the controller ('HomeRmsAgent --pin <sha256>').");
            return false;
        }
        return Prompt(operatorName, action, grantSession: false);
    }

    private bool Prompt(string operatorName, string action, bool grantSession)
    {
        if (!DesktopSession.HasDisplay)
        {
            log.Write($"[consent] denied '{operatorName}' ({action}): headless session without --auto-consent");
            return false;
        }

        // Serialize prompts: concurrent requests wait instead of stacking dialogs (or spawning a second tool).
        if (!_promptGate.Wait(PromptTimeout + TimeSpan.FromSeconds(10)))
        {
            log.Write($"[consent] denied '{operatorName}' ({action}): another prompt is still open");
            return false;
        }
        try
        {
            if (grantSession && HasActiveGrant(operatorName)) return true; // approved while we waited

            log.Write($"[consent] prompting user: '{operatorName}' requests {action}");
            var allowed = AskViaGuiDialog(operatorName, action, grantSession);
            if (allowed && grantSession) Grant(operatorName);
            log.Write(allowed ? $"[consent] user ALLOWED '{operatorName}' ({action})" : $"[consent] DENIED for '{operatorName}' ({action})");
            return allowed;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    private void Grant(string operatorName)
    {
        DateTimeOffset until;
        lock (_gate)
        {
            _grantUntil = until = DateTimeOffset.UtcNow + GrantDuration;
            _grantedOperator = operatorName;
        }
        log.Write($"[consent] GRANTED to '{operatorName}' until {until.ToLocalTime():HH:mm}");
    }

    public bool HasActiveGrant(string operatorName)
    {
        lock (_gate)
            return DateTimeOffset.UtcNow < _grantUntil &&
                   string.Equals(_grantedOperator, operatorName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Raised by <see cref="RevokeAll"/> after live sessions were cancelled (e.g. restores a changed resolution).</summary>
    public event Action? Revoked;

    /// <summary>Ends every grant and cancels live screen / input / shell / clipboard sessions.</summary>
    public void RevokeAll()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            _grantUntil = DateTimeOffset.MinValue;
            _grantedOperator = null;
            old = _sessions;
            _sessions = new CancellationTokenSource();
        }
        // Not disposed: live sessions still hold linked registrations on its token (revokes are rare).
        try { old.Cancel(); } catch (AggregateException) { /* a session callback threw: still revoked */ }
        try { Revoked?.Invoke(); } catch (Exception ex) { log.Write($"[consent] revoke cleanup failed: {ex.Message}"); }
        log.Write("[consent] all grants revoked and live sessions ended");
    }

    private static bool AskViaGuiDialog(string operatorName, string action, bool grantSession)
    {
        var (title, msg, allow, deny) = BuildDialogText(operatorName, action, grantSession, PromptLanguage.Current);
        var seconds = (int)PromptTimeout.TotalSeconds;

        // zenity: 0 = Allow, 1 = Deny, 5 = timed out. A tool that ran (whatever the answer) is final:
        // only a missing tool falls through to the next one, so the user never sees two prompts.
        var zenity = DesktopSession.Run("zenity",
            ["--question", $"--title={title}", $"--text={msg}", $"--ok-label={allow}", $"--cancel-label={deny}", $"--timeout={seconds}"],
            PromptTimeout + TimeSpan.FromSeconds(5));
        if (zenity is not null) return zenity == 0;

        // kdialog has no timeout of its own: Run() kills it after PromptTimeout (= deny).
        var kdialog = DesktopSession.Run("kdialog", ["--title", title, "--yes-label", allow, "--no-label", deny, "--yesno", msg], PromptTimeout);
        return kdialog == 0;
    }

    /// <summary>
    /// Dialog title, text and button labels in <paramref name="language"/> ("en" / "he"). Operator name and
    /// action are passed through <see cref="DesktopSession.SafeText"/> (no markup, shell or option characters).
    /// </summary>
    public static (string Title, string Message, string Allow, string Deny) BuildDialogText(
        string operatorName, string action, bool grantSession, string language)
    {
        var safeOp = DesktopSession.SafeText(operatorName);
        string msg;
        if (grantSession)
        {
            msg = L.In(language, "Home RMS Access Request: '{0}' wants to {1} on this computer. Allow for 1 hour?",
                safeOp, DesktopSession.SafeText(L.In(language, action)));
        }
        else
        {
            // Pairing: "pair & permanently pin this Controller\n(<fingerprint>)"
            var fp = Regex.Match(action, @"\(([0-9A-Fa-f:]{16,})\)") is { Success: true } m ? m.Groups[1].Value : null;
            msg = fp is null
                ? L.In(language, "Home RMS Pairing Request: '{0}' wants to {1}. Only allow a controller you recognise.", safeOp, DesktopSession.SafeText(action))
                : L.In(language, "Home RMS Pairing Request: '{0}' wants to pair with this computer and be trusted permanently.\nController fingerprint:\n{1}\nOnly allow a controller you recognise.", safeOp, fp);
        }
        return (L.In(language, grantSession ? "Home RMS Access Request" : "Home RMS Pairing Request"), msg,
            L.In(language, "Allow"), L.In(language, "Deny"));
    }
}
