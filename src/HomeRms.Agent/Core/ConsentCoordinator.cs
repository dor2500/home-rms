namespace HomeRms.Agent.Core;

/// <summary>
/// One view/control request as shown in the accept dialog. <paramref name="RemoteAddress"/> ("192.168.1.20:52114")
/// and <paramref name="ControllerKey"/> (the caller's certificate SHA-256) are informational only.
/// </summary>
public sealed record ConsentRequest(string OperatorName, string Action, string? RemoteAddress = null, string? ControllerKey = null);

/// <summary>UI surface the tray provides so the coordinator can prompt and signal the user.</summary>
public interface IConsentUi
{
    /// <summary>
    /// Shows the accept dialog for <paramref name="request"/>; closed (= denied) when <paramref name="ct"/> is
    /// cancelled. Defaults to the name + action prompt for UIs that do not show the extra details.
    /// </summary>
    bool AskControlConsent(ConsentRequest request, CancellationToken ct) => AskControlConsent(request.OperatorName, request.Action, ct);

    /// <summary>Shows a modal prompt in the user's session. Returns true only on explicit Allow.</summary>
    bool AskControlConsent(string operatorName, string action);

    /// <summary>
    /// Same as <see cref="AskControlConsent(string,string)"/>, but the prompt is closed (= denied) when
    /// <paramref name="ct"/> is cancelled, e.g. because the requesting RPC went away.
    /// </summary>
    bool AskControlConsent(string operatorName, string action, CancellationToken ct) => AskControlConsent(operatorName, action);

    /// <summary>
    /// Asks whether a NEW controller may be paired (permanently pinned). Implementations must always
    /// show the prompt: pairing is never auto-approved, whatever the "auto-approve" setting says.
    /// </summary>
    bool AskPairingConsent(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct) =>
        AskControlConsent(operatorName, $"pair & permanently pin this Controller ({fingerprint}) from {remoteAddress}", ct);

    /// <summary>Raises/clears the persistent "your screen is being viewed" banner.</summary>
    void SetViewingActive(bool active, string? operatorName);
}

/// <summary>
/// Gatekeeper for every interactive-control action (screen view, input injection, clipboard).
/// A grant is obtained by an explicit on-machine Allow, is bound to the controller's certificate
/// fingerprint (not its self-chosen name) and lasts a bounded time; while anyone is viewing, a
/// visible banner is shown. "Stop session" (<see cref="RevokeAll"/>) ends grants and everything
/// registered through <see cref="RegisterRevocable"/> (open shells, the privacy curtain...).
/// </summary>
public sealed class ConsentCoordinator
{
    private static readonly TimeSpan GrantDuration = TimeSpan.FromHours(1);

    private readonly ActivityLog _log;
    private readonly object _gate = new();
    private IConsentUi? _ui;
    private DateTimeOffset _grantUntil = DateTimeOffset.MinValue;
    private string? _grantedKey;
    private readonly Dictionary<string, int> _viewers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action> _revocables = [];

    public ConsentCoordinator(ActivityLog log) => _log = log;

    public void AttachUi(IConsentUi ui) => _ui = ui;

    /// <summary>
    /// Ensures an active control grant for the controller identified by <paramref name="controllerKey"/>
    /// (its SHA-256 certificate fingerprint), prompting the user if none exists. Returns false if denied,
    /// cancelled, timed out or no UI is available.
    /// </summary>
    public bool RequestGrant(string controllerKey, string operatorName, string action, CancellationToken ct = default, string? remoteAddress = null)
    {
        operatorName = SanitizeName(operatorName);
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow < _grantUntil && string.Equals(_grantedKey, controllerKey, StringComparison.OrdinalIgnoreCase))
            {
                _log.Write($"[consent] reusing active grant for '{operatorName}' ({action})");
                return true;
            }
        }

        var ui = _ui;
        if (ui is null)
        {
            _log.Write("[consent] denied — no interactive session to confirm with");
            return false;
        }

        _log.Write($"[consent] prompting user: '{operatorName}' requests {action}");
        bool allowed;
        try { allowed = !ct.IsCancellationRequested && ui.AskControlConsent(new ConsentRequest(operatorName, action, remoteAddress, controllerKey), ct) && !ct.IsCancellationRequested; }
        catch (Exception ex) { _log.Write($"[consent] prompt failed: {ex.Message}"); allowed = false; }

        if (allowed)
        {
            DateTimeOffset until;
            lock (_gate)
            {
                _grantUntil = until = DateTimeOffset.UtcNow + GrantDuration;
                _grantedKey = controllerKey;
            }
            _log.Write($"[consent] GRANTED to '{operatorName}' until {until.ToLocalTime():HH:mm}");
        }
        else
        {
            _log.Write($"[consent] DENIED for '{operatorName}'{(ct.IsCancellationRequested ? " (request cancelled)" : "")}");
        }
        return allowed;
    }

    /// <summary>
    /// Asks the user to pair (pin) a new controller. Always prompts — never reuses a grant and never
    /// creates one: pairing only establishes trust; viewing/control still needs its own Allow.
    /// </summary>
    public bool RequestPairing(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct = default)
    {
        operatorName = SanitizeName(operatorName);
        var ui = _ui;
        if (ui is null)
        {
            _log.Write("[consent] pairing denied — no interactive session to confirm with");
            return false;
        }

        _log.Write($"[consent] prompting user: '{operatorName}' ({remoteAddress}) asks to be paired, fingerprint {fingerprint}");
        bool allowed;
        try { allowed = !ct.IsCancellationRequested && ui.AskPairingConsent(operatorName, fingerprint, remoteAddress, ct) && !ct.IsCancellationRequested; }
        catch (Exception ex) { _log.Write($"[consent] pairing prompt failed: {ex.Message}"); allowed = false; }
        _log.Write(allowed ? $"[consent] pairing APPROVED for '{operatorName}'" : $"[consent] pairing DENIED for '{operatorName}'");
        return allowed;
    }

    public bool HasActiveGrant(string controllerKey)
    {
        lock (_gate)
            return DateTimeOffset.UtcNow < _grantUntil &&
                   string.Equals(_grantedKey, controllerKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True while <paramref name="controllerKey"/> has a screen stream open (the red banner is up).</summary>
    public bool IsViewing(string controllerKey)
    {
        lock (_gate) return _viewers.TryGetValue(controllerKey, out var n) && n > 0;
    }

    /// <summary>"Stop session": ends every grant and runs every registered revocation callback.</summary>
    public void RevokeAll()
    {
        Action[] callbacks;
        lock (_gate)
        {
            _grantUntil = DateTimeOffset.MinValue;
            _grantedKey = null;
            callbacks = _revocables.ToArray();
        }
        foreach (var cb in callbacks)
        {
            try { cb(); }
            catch (Exception ex) { _log.Write($"[consent] stop-session cleanup failed: {ex.Message}"); }
        }
        _log.Write("[consent] all grants revoked by user");
    }

    /// <summary>
    /// Registers work that must end when the user stops the session (open shells, privacy curtain...).
    /// Dispose the returned handle once the work has ended on its own.
    /// </summary>
    public IDisposable RegisterRevocable(Action onRevoke)
    {
        lock (_gate) _revocables.Add(onRevoke);
        return new Callback(() => { lock (_gate) _revocables.Remove(onRevoke); });
    }

    /// <summary>Raised after a screen stream opened (e.g. keeps a changed resolution in place).</summary>
    public event Action? ViewingBegan;

    /// <summary>Raised when the last open screen stream closed (e.g. restores a changed resolution).</summary>
    public event Action? AllViewersLeft;

    public IDisposable BeginViewing(string controllerKey, string operatorName)
    {
        operatorName = SanitizeName(operatorName);
        int total;
        lock (_gate)
        {
            _viewers[controllerKey] = _viewers.GetValueOrDefault(controllerKey) + 1;
            total = _viewers.Values.Sum();
        }
        if (total == 1) _ui?.SetViewingActive(true, operatorName);
        _log.Write($"[screen] '{operatorName}' started viewing the screen");
        ViewingBegan?.Invoke();
        return new Callback(() => EndViewing(controllerKey, operatorName));
    }

    private void EndViewing(string controllerKey, string operatorName)
    {
        int total;
        lock (_gate)
        {
            var n = _viewers.GetValueOrDefault(controllerKey) - 1;
            if (n <= 0) _viewers.Remove(controllerKey);
            else _viewers[controllerKey] = n;
            total = _viewers.Values.Sum();
        }
        if (total == 0) _ui?.SetViewingActive(false, null);
        _log.Write($"[screen] '{operatorName}' stopped viewing the screen");
        if (total == 0) AllViewersLeft?.Invoke();
    }

    /// <summary>
    /// Controller names come from the (self-signed, attacker-chosen) certificate CN: strip control
    /// characters and cap the length before they are shown in prompts, banners or the log.
    /// </summary>
    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "unknown";
        var clean = new string(name.Where(c => !char.IsControl(c) && c is not ('‪' or '‫' or '‬' or '‭' or '‮' or '⁦' or '⁧' or '⁨' or '⁩')).ToArray()).Trim();
        if (clean.Length == 0) return "unknown";
        return clean.Length <= 64 ? clean : clean[..64] + "…";
    }

    private sealed class Callback(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose();
        }
    }
}
