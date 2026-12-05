namespace HomeRms.Shared.Tv;

/// <summary>
/// One connection to one TV. Every platform offers the same methods; <see cref="Capabilities"/> and
/// <see cref="Buttons"/> say which of them work, and the others throw <see cref="TvErrorCode.Unsupported"/>.
/// Events may be raised on any thread.
/// </summary>
public interface ITvDriver : IAsyncDisposable
{
    TvBrand Brand { get; }
    string Host { get; }
    /// <summary>Capabilities of the connected TV (some depend on the model, e.g. a Roku player vs a Roku TV).</summary>
    TvCapabilities Capabilities { get; }
    /// <summary>Button names (<see cref="TvButtons"/>) this TV understands.</summary>
    IReadOnlyList<string> Buttons { get; }
    bool IsConnected { get; }

    /// <summary>The TV waits for its owner: accept on screen, or type a code with <see cref="SubmitPinAsync"/>.</summary>
    event Action<TvPairingKind>? PairingRequested;
    /// <summary>A new secret (client key, token, certificate, pre-shared key) that must be stored for next time.</summary>
    event Action<string>? CredentialsChanged;
    event Action<TvState>? StateChanged;
    /// <summary>The connection ended (argument: closed by the user).</summary>
    event Action<bool>? Closed;

    /// <summary>Connects (pairing if needed) and returns the secret to store, if any.</summary>
    Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default);
    /// <summary>Answers a <see cref="PairingRequested"/> with a code. A wrong code throws <see cref="TvErrorCode.BadPin"/> and may be retried.</summary>
    Task SubmitPinAsync(string pin, CancellationToken ct = default);

    Task SendButtonAsync(string button, CancellationToken ct = default);
    Task InsertTextAsync(string text, CancellationToken ct = default);
    Task DeleteCharactersAsync(int count, CancellationToken ct = default);
    Task SendEnterAsync(CancellationToken ct = default);
    Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default);
    Task LaunchAppAsync(string id, CancellationToken ct = default);
    /// <summary>The app's icon image, or null when the TV has none to offer.</summary>
    Task<byte[]?> GetAppIconAsync(TvApp app, CancellationToken ct = default);
    Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default);
    Task SwitchInputAsync(string id, CancellationToken ct = default);
    Task SetVolumeAsync(int volume, CancellationToken ct = default);
    Task SetMuteAsync(bool mute, CancellationToken ct = default);
    Task PowerOffAsync(CancellationToken ct = default);
    Task ScreenOffAsync(CancellationToken ct = default);
    Task ScreenOnAsync(CancellationToken ct = default);
    Task MoveAsync(int dx, int dy, bool down = false, CancellationToken ct = default);
    Task ClickAsync(CancellationToken ct = default);
    Task ScrollAsync(int dx, int dy, CancellationToken ct = default);
    Task<TvImage> CaptureAsync(CancellationToken ct = default);
    Task<TvInfo> GetInfoAsync(CancellationToken ct = default);
    /// <summary>Starts live state updates (subscriptions or polling), reported through <see cref="StateChanged"/>.</summary>
    void WatchState();
}

/// <summary>Shared plumbing: unsupported defaults, code prompts, polling for HTTP-only TVs, the closed state.</summary>
public abstract class TvDriverBase : ITvDriver
{
    protected static readonly TimeSpan DefaultPairingTimeout = TimeSpan.FromSeconds(90);

    private readonly object _gate = new();
    private PendingCode? _pendingCode;
    private CancellationTokenSource? _pollCts;
    private int _closed;

    protected TvDriverBase(string host, TvDriverOptions? options)
    {
        Host = host;
        Options = options ?? new TvDriverOptions();
    }

    public abstract TvBrand Brand { get; }
    public string Host { get; }
    protected TvDriverOptions Options { get; }
    public virtual TvCapabilities Capabilities => TvCapabilities.None;
    public abstract IReadOnlyList<string> Buttons { get; }
    public abstract bool IsConnected { get; }
    protected bool IsClosed => Volatile.Read(ref _closed) == 1;
    protected TimeSpan PairingTimeout => Options.PairingTimeout ?? DefaultPairingTimeout;

    public event Action<TvPairingKind>? PairingRequested;
    public event Action<string>? CredentialsChanged;
    public event Action<TvState>? StateChanged;
    public event Action<bool>? Closed;

    protected void RaisePairing(TvPairingKind kind) => PairingRequested?.Invoke(kind);
    protected void RaiseCredentials(string secret) => CredentialsChanged?.Invoke(secret);
    protected void RaiseState(TvState state) => StateChanged?.Invoke(state);

    public abstract Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default);

    // ---- code prompts (Android TV code, Sony PSK, Vizio PIN) ----
    private sealed class PendingCode
    {
        public required Func<string, Task<object?>> Verify { get; init; }
        public TaskCompletionSource<object?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Asks the user for a code; <paramref name="verify"/> runs on every attempt so a mistyped code can be retyped.</summary>
    protected async Task<T> AskForCodeAsync<T>(TvPairingKind kind, Func<string, Task<T>> verify, CancellationToken ct)
    {
        var pending = new PendingCode { Verify = async code => await verify(code).ConfigureAwait(false) };
        lock (_gate) _pendingCode = pending;
        RaisePairing(kind);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PairingTimeout);
        try
        {
            var result = await pending.Done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return (T)result!;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TvException(TvErrorCode.PairingTimeout, "The pairing was not completed in time");
        }
        finally
        {
            lock (_gate) if (_pendingCode == pending) _pendingCode = null;
        }
    }

    /// <summary>Fails a code prompt that is still open (the TV ended the pairing).</summary>
    protected void FailPendingCode(Exception error)
    {
        PendingCode? pending;
        lock (_gate) { pending = _pendingCode; _pendingCode = null; }
        pending?.Done.TrySetException(error);
    }

    public virtual async Task SubmitPinAsync(string pin, CancellationToken ct = default)
    {
        PendingCode? pending;
        lock (_gate) pending = _pendingCode;
        if (pending is null) throw new TvException(TvErrorCode.NotConnected, "No pairing is waiting for a code");
        var result = await pending.Verify((pin ?? "").Trim()).ConfigureAwait(false);
        pending.Done.TrySetResult(result);
    }

    // ---- polling (Roku, Sony, Vizio keep no open connection) ----
    /// <summary>Runs <paramref name="check"/> periodically; three failures in a row mean the TV is gone.</summary>
    protected void StartPolling(Func<CancellationToken, Task> check, TimeSpan? interval = null)
    {
        _pollCts?.Cancel();
        var cts = _pollCts = new CancellationTokenSource();
        var period = Options.PollInterval ?? interval ?? TimeSpan.FromSeconds(5);
        _ = Task.Run(async () =>
        {
            var failures = 0;
            using var timer = new PeriodicTimer(period);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await check(cts.Token).ConfigureAwait(false);
                        failures = 0;
                    }
                    catch when (!cts.IsCancellationRequested)
                    {
                        if (++failures >= 3) { MarkClosed(false); return; }
                    }
                }
            }
            catch (OperationCanceledException) { /* stopped */ }
        });
    }

    /// <summary>Marks the connection closed once and raises <see cref="Closed"/>.</summary>
    protected void MarkClosed(bool byUser)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _pollCts?.Cancel();
        FailPendingCode(new TvException(TvErrorCode.NotConnected, "The connection to the TV closed"));
        Closed?.Invoke(byUser);
    }

    /// <summary>Allows a new connection after a close (reconnect on the same driver).</summary>
    protected void ResetClosed() => Volatile.Write(ref _closed, 0);

    protected static TvException Unsupported() => new(TvErrorCode.Unsupported, "This TV does not offer that feature");

    public abstract Task SendButtonAsync(string button, CancellationToken ct = default);
    public virtual Task InsertTextAsync(string text, CancellationToken ct = default) => throw Unsupported();
    public virtual Task DeleteCharactersAsync(int count, CancellationToken ct = default) => throw Unsupported();
    public virtual Task SendEnterAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task LaunchAppAsync(string id, CancellationToken ct = default) => throw Unsupported();
    public virtual Task<byte[]?> GetAppIconAsync(TvApp app, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
    public virtual Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task SwitchInputAsync(string id, CancellationToken ct = default) => throw Unsupported();
    public virtual Task SetVolumeAsync(int volume, CancellationToken ct = default) => throw Unsupported();
    public virtual Task SetMuteAsync(bool mute, CancellationToken ct = default) => throw Unsupported();
    public virtual Task PowerOffAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task ScreenOffAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task ScreenOnAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task MoveAsync(int dx, int dy, bool down = false, CancellationToken ct = default) => throw Unsupported();
    public virtual Task ClickAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task ScrollAsync(int dx, int dy, CancellationToken ct = default) => throw Unsupported();
    public virtual Task<TvImage> CaptureAsync(CancellationToken ct = default) => throw Unsupported();
    public virtual Task<TvInfo> GetInfoAsync(CancellationToken ct = default) =>
        Task.FromResult(new TvInfo(null, TvBrands.ShortName(Brand), null, null));
    public virtual void WatchState() { }

    public virtual ValueTask DisposeAsync()
    {
        MarkClosed(true);
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
