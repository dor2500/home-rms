using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Tv;

/// <summary>
/// LG webOS over SSAP: JSON requests on a WebSocket (wss 3001, falling back to ws 3000), a second text socket for
/// buttons and the mouse pointer, and screenshots through <c>ssap://tv/executeOneShot</c>.
/// Ported from universal-tv-remote (webos.js), the one driver there tested on a real TV (OLED55C6).
/// </summary>
public sealed partial class WebOsDriver : TvDriverBase
{
    public static readonly IReadOnlyList<string> ButtonNames =
    [
        "UP", "DOWN", "LEFT", "RIGHT", "ENTER", "BACK", "EXIT", "HOME", "MENU", "QMENU", "INFO", "DASH",
        "GUIDE", "VOLUMEUP", "VOLUMEDOWN", "MUTE", "CHANNELUP", "CHANNELDOWN", "PLAY", "PAUSE", "STOP",
        "REWIND", "FASTFORWARD", "RED", "GREEN", "YELLOW", "BLUE", "ASTERISK", "CC", "SAP",
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9",
    ];
    private static readonly HashSet<string> ButtonSet = new(ButtonNames, StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly ConcurrentDictionary<string, Action<JsonObject>> _subscriptions = new();
    private readonly SemaphoreSlim _pointerLock = new(1, 1);
    private readonly HttpClient _http;
    private TvWebSocket? _ws;
    private TvWebSocket? _pointer;
    private int _nextId = 1;
    private bool _closedByUser;

    public WebOsDriver(string host, string? clientKey = null, TvDriverOptions? options = null) : base(host, options)
    {
        ClientKey = string.IsNullOrWhiteSpace(clientKey) ? null : clientKey;
        _http = TvNet.CreateHttpClient(host, TimeSpan.FromSeconds(10));
    }

    public override TvBrand Brand => TvBrand.WebOs;
    public override TvCapabilities Capabilities =>
        TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.VolumeSet |
        TvCapabilities.Mute | TvCapabilities.ScreenOff | TvCapabilities.PowerOff | TvCapabilities.Pointer | TvCapabilities.Capture;
    public override IReadOnlyList<string> Buttons => ButtonNames;
    public override bool IsConnected => _ws?.IsOpen == true;

    /// <summary>The client key the TV issued (null until paired).</summary>
    public string? ClientKey { get; private set; }

    /// <summary>The WebSocket URL that worked.</summary>
    public string? Endpoint { get; private set; }

    private TimeSpan RequestTimeout => Options.RequestTimeout ?? TimeSpan.FromSeconds(8);

    private IReadOnlyList<string> Endpoints =>
        Options.Endpoints ?? [$"wss://{TvNet.UrlHost(Host)}:3001", $"ws://{TvNet.UrlHost(Host)}:3000"];

    private sealed class Pending
    {
        public required TaskCompletionSource<JsonObject> Tcs { get; init; }
        public bool IsRegister { get; init; }
    }

    // ---------------- connecting & pairing ----------------
    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        _closedByUser = false;
        ResetClosed();
        var pairingType = options?.PinPairing == true ? "PIN" : "PROMPT";
        try
        {
            return await OpenAndRegisterAsync(pairingType, WebOsManifest.Signed(), ct).ConfigureAwait(false);
        }
        catch (TvException ex) when (ex.Code == TvErrorCode.CertBlacklisted)
        {
            // Newer firmware blacklists the public signature: register again without it.
            await DropSocketAsync().ConfigureAwait(false);
            return await OpenAndRegisterAsync(pairingType, WebOsManifest.Unsigned(), ct).ConfigureAwait(false);
        }
    }

    private async Task<string?> OpenAndRegisterAsync(string pairingType, JsonObject manifest, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var url in Endpoints)
        {
            try
            {
                _ws = await TvWebSocket.ConnectAsync(new Uri(url), ct: ct).ConfigureAwait(false);
                Endpoint = url;
                break;
            }
            catch (Exception ex) { last = ex; }
        }
        if (_ws is null) throw new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", last);

        var ws = _ws;
        ws.Message += OnMessage;
        ws.Closed += () => OnSocketClosed(ws);
        ws.Start();

        try
        {
            await RegisterAsync(pairingType, manifest, ct).ConfigureAwait(false);
        }
        catch (TvException ex) when (ex.Code is not (TvErrorCode.PairingRejected or TvErrorCode.CertBlacklisted or TvErrorCode.PairingTimeout) && ClientKey is not null)
        {
            // A stale key (factory reset, revoked pairing) is rejected: pair again from scratch.
            ClientKey = null;
            await RegisterAsync(pairingType, manifest, ct).ConfigureAwait(false);
        }
        return ClientKey;
    }

    /// <summary>The SSAP register message (exposed for tests).</summary>
    public static string BuildRegisterMessage(string id, string pairingType, JsonObject manifest, string? clientKey)
    {
        var payload = new JsonObject { ["forcePairing"] = false, ["pairingType"] = pairingType, ["manifest"] = manifest };
        if (!string.IsNullOrEmpty(clientKey)) payload["client-key"] = clientKey;
        return new JsonObject { ["type"] = "register", ["id"] = id, ["payload"] = payload }.ToJsonString();
    }

    private async Task RegisterAsync(string pairingType, JsonObject manifest, CancellationToken ct)
    {
        var id = $"register_{Interlocked.Increment(ref _nextId)}";
        var pending = new Pending { Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously), IsRegister = true };
        _pending[id] = pending;
        try
        {
            await SendAsync(BuildRegisterMessage(id, pairingType, (JsonObject)manifest.DeepClone(), ClientKey), ct).ConfigureAwait(false);
            JsonObject payload;
            try
            {
                payload = await pending.Tcs.Task.WaitAsync(PairingTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TvException(TvErrorCode.PairingTimeout, "The TV did not approve the pairing in time");
            }
            var key = payload["client-key"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(key) && key != ClientKey)
            {
                ClientKey = key;
                RaiseCredentials(key);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>LG PIN pairing: the PIN shown on the TV.</summary>
    public override Task SubmitPinAsync(string pin, CancellationToken ct = default) =>
        RequestAsync("ssap://pairing/setPin", new JsonObject { ["pin"] = (pin ?? "").Trim() }, ct);

    /// <summary>Classifies an SSAP register error text (exposed for tests).</summary>
    public static TvErrorCode ClassifyRegisterError(string text) =>
        BlacklistedRegex().IsMatch(text) ? TvErrorCode.CertBlacklisted
        : RejectedRegex().IsMatch(text) ? TvErrorCode.PairingRejected
        : TvErrorCode.RegisterError;

    [GeneratedRegex("blacklisted", RegexOptions.IgnoreCase)] private static partial Regex BlacklistedRegex();
    [GeneratedRegex("denied|cancel|reject", RegexOptions.IgnoreCase)] private static partial Regex RejectedRegex();

    private void OnMessage(string text)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return; }
        if (msg is null) return;
        var id = msg["id"]?.ToString();
        var type = msg["type"]?.ToString();
        var payload = msg["payload"] as JsonObject ?? new JsonObject();
        if (id is null) return;

        if (_subscriptions.TryGetValue(id, out var sub))
        {
            if (type != "error") { try { sub(payload); } catch { /* live state is a nicety */ } }
            return;
        }
        if (!_pending.TryGetValue(id, out var pending)) return;

        if (pending.IsRegister)
        {
            if (type == "registered") pending.Tcs.TrySetResult(payload);
            else if (type == "error")
            {
                var error = msg["error"]?.ToString() ?? "The TV rejected the connection";
                pending.Tcs.TrySetException(new TvException(ClassifyRegisterError(error), error));
            }
            else if (payload["pairingType"]?.ToString() is { Length: > 0 } pt)
            {
                RaisePairing(pt.Equals("PIN", StringComparison.OrdinalIgnoreCase) ? TvPairingKind.Pin : TvPairingKind.Prompt);
            }
            return;
        }

        var returnValue = payload["returnValue"] is JsonValue rv && rv.TryGetValue<bool>(out var b) ? b : (bool?)null;
        if (type == "error" || returnValue == false)
        {
            var error = msg["error"]?.ToString() ?? payload["errorText"]?.ToString() ?? "The command failed";
            pending.Tcs.TrySetException(new TvException(error.StartsWith("401", StringComparison.Ordinal) ? TvErrorCode.NoPermission : TvErrorCode.RequestFailed, error));
        }
        else
        {
            pending.Tcs.TrySetResult(payload);
        }
    }

    private void OnSocketClosed(TvWebSocket ws)
    {
        if (!ReferenceEquals(ws, _ws)) return;
        foreach (var (id, p) in _pending)
        {
            p.Tcs.TrySetException(new TvException(TvErrorCode.NotConnected, "The connection to the TV closed"));
            _pending.TryRemove(id, out _);
        }
        _subscriptions.Clear();
        _ = ClosePointerAsync();
        _ws = null;
        MarkClosed(_closedByUser);
    }

    private async Task DropSocketAsync()
    {
        var ws = _ws;
        _ws = null; // OnSocketClosed ignores this socket now
        if (ws is not null) await ws.DisposeAsync().ConfigureAwait(false);
    }

    private Task SendAsync(string json, CancellationToken ct = default) =>
        (_ws ?? throw new TvException(TvErrorCode.NotConnected, "Not connected to the TV")).SendTextAsync(json, ct);

    /// <summary>Sends an SSAP request and waits for its answer.</summary>
    public async Task<JsonObject> RequestAsync(string uri, JsonObject? payload = null, CancellationToken ct = default)
    {
        var id = $"req_{Interlocked.Increment(ref _nextId)}";
        var pending = new Pending { Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        _pending[id] = pending;
        try
        {
            await SendAsync(new JsonObject { ["type"] = "request", ["id"] = id, ["uri"] = uri, ["payload"] = payload ?? new JsonObject() }.ToJsonString(), ct).ConfigureAwait(false);
            return await pending.Tcs.Task.WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TvException(TvErrorCode.Timeout, "The TV did not answer in time");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SubscribeAsync(string uri, Action<JsonObject> callback)
    {
        var id = $"sub_{Interlocked.Increment(ref _nextId)}";
        _subscriptions[id] = callback;
        await SendAsync(new JsonObject { ["type"] = "subscribe", ["id"] = id, ["uri"] = uri, ["payload"] = new JsonObject() }.ToJsonString()).ConfigureAwait(false);
    }

    // ---------------- pointer socket: buttons, mouse, scroll ----------------
    /// <summary>
    /// The TV reports its own LAN address in socket and image URLs. Over a VPN or a routed subnet, keep using the
    /// address we connected to, so the app never talks to some other device on the remote network.
    /// </summary>
    public static string ToTvUrl(string raw, string host)
    {
        var builder = new UriBuilder(raw) { Host = host.Trim('[', ']') };
        return builder.Uri.ToString();
    }

    public static string PointerButtonMessage(string name) => $"type:button\nname:{name}\n\n";
    public static string PointerMoveMessage(int dx, int dy, bool down) => $"type:move\ndx:{dx}\ndy:{dy}\ndown:{(down ? 1 : 0)}\n\n";
    public const string PointerClickMessage = "type:click\n\n";
    public static string PointerScrollMessage(int dx, int dy) => $"type:scroll\ndx:{dx}\ndy:{dy}\n\n";

    private async Task<TvWebSocket> GetPointerAsync(CancellationToken ct)
    {
        if (_pointer is { IsOpen: true } open) return open;
        await _pointerLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pointer is { IsOpen: true } again) return again;
            var answer = await RequestAsync("ssap://com.webos.service.networkinput/getPointerInputSocket", ct: ct).ConfigureAwait(false);
            var path = answer["socketPath"]?.ToString();
            if (string.IsNullOrEmpty(path)) throw new TvException(TvErrorCode.RequestFailed, "The TV returned no input channel");
            var socket = await TvWebSocket.ConnectAsync(new Uri(ToTvUrl(path, Host)), ct: ct).ConfigureAwait(false);
            socket.Closed += () => { if (ReferenceEquals(_pointer, socket)) _pointer = null; };
            socket.Start();
            _pointer = socket;
            return socket;
        }
        finally
        {
            _pointerLock.Release();
        }
    }

    private async Task ClosePointerAsync()
    {
        var p = _pointer;
        _pointer = null;
        if (p is not null) await p.DisposeAsync().ConfigureAwait(false);
    }

    private async Task PointerSendAsync(string text, CancellationToken ct) =>
        await (await GetPointerAsync(ct).ConfigureAwait(false)).SendTextAsync(text, ct).ConfigureAwait(false);

    public override Task SendButtonAsync(string button, CancellationToken ct = default)
    {
        var upper = (button ?? "").ToUpperInvariant();
        if (!ButtonSet.Contains(upper)) throw new TvException(TvErrorCode.BadInput, $"Unknown button: {button}");
        return PointerSendAsync(PointerButtonMessage(upper), ct);
    }

    public override Task MoveAsync(int dx, int dy, bool down = false, CancellationToken ct = default) => PointerSendAsync(PointerMoveMessage(dx, dy, down), ct);
    public override Task ClickAsync(CancellationToken ct = default) => PointerSendAsync(PointerClickMessage, ct);
    public override Task ScrollAsync(int dx, int dy, CancellationToken ct = default) => PointerSendAsync(PointerScrollMessage(dx, dy), ct);

    // ---------------- commands ----------------
    public override Task InsertTextAsync(string text, CancellationToken ct = default) =>
        RequestAsync("ssap://com.webos.service.ime/insertText", new JsonObject { ["text"] = text, ["replace"] = false }, ct);

    public override Task DeleteCharactersAsync(int count, CancellationToken ct = default) =>
        RequestAsync("ssap://com.webos.service.ime/deleteCharacters", new JsonObject { ["count"] = Math.Max(1, count) }, ct);

    public override Task SendEnterAsync(CancellationToken ct = default) => RequestAsync("ssap://com.webos.service.ime/sendEnterKey", ct: ct);

    public override async Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default)
    {
        var answer = await RequestAsync("ssap://com.webos.applicationManager/listLaunchPoints", ct: ct).ConfigureAwait(false);
        return (answer["launchPoints"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(p => new TvApp(p["id"]?.ToString() ?? "", p["title"]?.ToString() ?? p["id"]?.ToString() ?? "", p["icon"]?.ToString() ?? p["largeIcon"]?.ToString()))
            .Where(a => a.Id.Length > 0)
            .ToList();
    }

    public override async Task<byte[]?> GetAppIconAsync(TvApp app, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(app.IconUrl) || !Uri.TryCreate(app.IconUrl, UriKind.Absolute, out _)) return null;
        try
        {
            return (await TvNet.DownloadImageAsync(_http, ToTvUrl(app.IconUrl, Host), ct).ConfigureAwait(false)).Data;
        }
        catch
        {
            return null;
        }
    }

    public override Task LaunchAppAsync(string id, CancellationToken ct = default) =>
        RequestAsync("ssap://com.webos.applicationManager/launch", new JsonObject { ["id"] = id }, ct);

    public override async Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default)
    {
        var answer = await RequestAsync("ssap://tv/getExternalInputList", ct: ct).ConfigureAwait(false);
        return (answer["devices"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(d => new TvInput(d["id"]?.ToString() ?? "", d["label"]?.ToString() is { Length: > 0 } l ? l : d["id"]?.ToString() ?? ""))
            .Where(i => i.Id.Length > 0)
            .ToList();
    }

    public override Task SwitchInputAsync(string id, CancellationToken ct = default) =>
        RequestAsync("ssap://tv/switchInput", new JsonObject { ["inputId"] = id }, ct);

    public override Task SetVolumeAsync(int volume, CancellationToken ct = default) =>
        RequestAsync("ssap://audio/setVolume", new JsonObject { ["volume"] = Math.Clamp(volume, 0, 100) }, ct);

    public override Task SetMuteAsync(bool mute, CancellationToken ct = default) =>
        RequestAsync("ssap://audio/setMute", new JsonObject { ["mute"] = mute }, ct);

    public override Task PowerOffAsync(CancellationToken ct = default) => RequestAsync("ssap://system/turnOff", ct: ct);

    public override Task ScreenOffAsync(CancellationToken ct = default) =>
        RequestAsync("ssap://com.webos.service.tvpower/power/turnOffScreen", new JsonObject { ["standbyMode"] = "active" }, ct);

    public override Task ScreenOnAsync(CancellationToken ct = default) =>
        RequestAsync("ssap://com.webos.service.tvpower/power/turnOnScreen", new JsonObject { ["standbyMode"] = "active" }, ct);

    /// <summary>Each call is optional: firmware differs, and a missing field must not fail the connection.</summary>
    public override async Task<TvInfo> GetInfoAsync(CancellationToken ct = default)
    {
        async Task<JsonObject> Try(string uri)
        {
            try { return await RequestAsync(uri, ct: ct).ConfigureAwait(false); }
            catch { return new JsonObject(); }
        }
        var system = await Try("ssap://system/getSystemInfo").ConfigureAwait(false);
        var software = await Try("ssap://com.webos.service.update/getCurrentSWInformation").ConfigureAwait(false);
        var connection = await Try("ssap://com.webos.service.connectionmanager/getinfo").ConfigureAwait(false);
        return new TvInfo(
            system["modelName"]?.ToString(),
            software["product_name"]?.ToString() ?? "LG",
            connection["wiredInfo"]?["macAddress"]?.ToString(),
            connection["wifiInfo"]?["macAddress"]?.ToString());
    }

    public override async Task<TvImage> CaptureAsync(CancellationToken ct = default)
    {
        var answer = await RequestAsync("ssap://tv/executeOneShot", ct: ct).ConfigureAwait(false);
        var uri = answer["imageUri"]?.ToString();
        if (string.IsNullOrEmpty(uri)) throw new TvException(TvErrorCode.NoImage, "The TV returned no picture");
        return await TvNet.DownloadImageAsync(_http, ToTvUrl(uri, Host), ct).ConfigureAwait(false);
    }

    public override void WatchState()
    {
        _ = Safe(SubscribeAsync("ssap://audio/getVolume", p =>
        {
            var status = p["volumeStatus"] as JsonObject;
            var volume = (status?["volume"] ?? p["volume"]) is JsonValue v && v.TryGetValue<int>(out var vol) ? vol : (int?)null;
            var muted = (status?["muteStatus"] ?? p["muted"]) is JsonValue m && m.TryGetValue<bool>(out var mu) ? mu : (bool?)null;
            RaiseState(new TvState(volume, muted));
        }));
        _ = Safe(SubscribeAsync("ssap://com.webos.applicationManager/getForegroundAppInfo", p =>
            RaiseState(new TvState(AppId: p["appId"]?.ToString()))));

        static async Task Safe(Task t) { try { await t.ConfigureAwait(false); } catch { /* live state is optional */ } }
    }

    public override async ValueTask DisposeAsync()
    {
        _closedByUser = true;
        await ClosePointerAsync().ConfigureAwait(false);
        var ws = _ws;
        if (ws is not null) await ws.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
