using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Samsung Tizen TVs (2016 and later) over the WebSocket remote channel: wss 8002 with a token the TV issues after
/// the owner accepts, or ws 8001 on older models. Ported from universal-tv-remote (samsung.js, based on
/// samsung-tv-ws-api). Not yet tested on a real TV.
/// </summary>
public sealed class SamsungDriver : TvDriverBase
{
    private const string ClientName = "Home RMS";

    public static readonly IReadOnlyDictionary<string, string> Keys = BuildKeys();
    private static Dictionary<string, string> BuildKeys()
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["UP"] = "KEY_UP", ["DOWN"] = "KEY_DOWN", ["LEFT"] = "KEY_LEFT", ["RIGHT"] = "KEY_RIGHT", ["ENTER"] = "KEY_ENTER", ["BACK"] = "KEY_RETURN",
            ["EXIT"] = "KEY_EXIT", ["HOME"] = "KEY_HOME", ["MENU"] = "KEY_MENU", ["QMENU"] = "KEY_TOOLS", ["INFO"] = "KEY_INFO", ["GUIDE"] = "KEY_GUIDE",
            ["VOLUMEUP"] = "KEY_VOLUP", ["VOLUMEDOWN"] = "KEY_VOLDOWN", ["MUTE"] = "KEY_MUTE", ["CHANNELUP"] = "KEY_CHUP", ["CHANNELDOWN"] = "KEY_CHDOWN",
            ["PLAY"] = "KEY_PLAY", ["PAUSE"] = "KEY_PAUSE", ["STOP"] = "KEY_STOP", ["REWIND"] = "KEY_REWIND", ["FASTFORWARD"] = "KEY_FF",
            ["RED"] = "KEY_RED", ["GREEN"] = "KEY_GREEN", ["YELLOW"] = "KEY_YELLOW", ["BLUE"] = "KEY_BLUE",
        };
        for (var d = 0; d <= 9; d++) keys[d.ToString()] = $"KEY_{d}";
        return keys;
    }

    public static readonly IReadOnlyList<TvInput> Inputs = [.. Enumerable.Range(1, 4).Select(n => new TvInput($"KEY_HDMI{n}", $"HDMI {n}"))];

    private TvWebSocket? _ws;
    private TaskCompletionSource<JsonArray>? _appsWaiter;
    private Dictionary<string, int> _appTypes = new();
    private bool _textStarted;
    private bool _closedByUser;

    public SamsungDriver(string host, string? token = null, TvDriverOptions? options = null) : base(host, options)
    {
        Token = string.IsNullOrWhiteSpace(token) ? null : token;
    }

    public override TvBrand Brand => TvBrand.Samsung;
    public override TvCapabilities Capabilities => TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.PowerOff;
    public override IReadOnlyList<string> Buttons => [.. Keys.Keys];
    public override bool IsConnected => _ws?.IsOpen == true;
    public string? Token { get; private set; }
    private string RestBase => Options.BaseUrl ?? $"http://{TvNet.UrlHost(Host)}:8001";

    /// <summary>Channel URLs in the order tried: encrypted 8002 (with the token), then 8001 (2016 models).</summary>
    public IReadOnlyList<string> ChannelUrls()
    {
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(ClientName));
        var path = $"/api/v2/channels/samsung.remote.control?name={Uri.EscapeDataString(name)}";
        var token = Token is null ? "" : $"&token={Uri.EscapeDataString(Token)}";
        if (Options.Endpoints is { } bases) return [.. bases.Select(b => b + path + token)];
        return [$"wss://{TvNet.UrlHost(Host)}:8002{path}{token}", $"ws://{TvNet.UrlHost(Host)}:8001{path}"];
    }

    public static string BuildKeyCommand(string key) => new JsonObject
    {
        ["method"] = "ms.remote.control",
        ["params"] = new JsonObject { ["Cmd"] = "Click", ["DataOfCmd"] = key, ["Option"] = "false", ["TypeOfRemote"] = "SendRemoteKey" },
    }.ToJsonString();

    public static string BuildTextCommand(string text) => new JsonObject
    {
        ["method"] = "ms.remote.control",
        ["params"] = new JsonObject { ["Cmd"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), ["DataOfCmd"] = "base64", ["TypeOfRemote"] = "SendInputString" },
    }.ToJsonString();

    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        _closedByUser = false;
        ResetClosed();
        Exception? last = null;
        foreach (var url in ChannelUrls())
        {
            try
            {
                await OpenAsync(url, ct).ConfigureAwait(false);
                return Token;
            }
            catch (TvException ex) when (ex.Code is TvErrorCode.PairingRejected or TvErrorCode.PairingTimeout)
            {
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", last);
    }

    private async Task OpenAsync(string url, CancellationToken ct)
    {
        var ws = await TvWebSocket.ConnectAsync(new Uri(url), ct: ct).ConfigureAwait(false);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ws.Message += text => OnMessage(ws, text, ready);
        ws.Closed += () =>
        {
            if (!ready.Task.IsCompleted) ready.TrySetException(new TvException(TvErrorCode.Unreachable, "The TV closed the connection"));
            else if (ReferenceEquals(_ws, ws)) { _ws = null; MarkClosed(_closedByUser); }
        };
        ws.Start();
        if (Token is null) RaisePairing(TvPairingKind.Prompt);
        try
        {
            await ready.Task.WaitAsync(PairingTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ws.DisposeAsync().ConfigureAwait(false);
            if (ex is TimeoutException) throw new TvException(TvErrorCode.PairingTimeout, "The TV did not approve the pairing in time");
            throw;
        }
        _ws = ws;
    }

    private void OnMessage(TvWebSocket ws, string text, TaskCompletionSource ready)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return; }
        switch (msg?["event"]?.ToString())
        {
            case "ms.channel.unauthorized":
                ready.TrySetException(new TvException(TvErrorCode.PairingRejected, "The TV declined the connection"));
                break;
            case "ms.channel.connect":
                var token = msg["data"]?["token"]?.ToString();
                if (!string.IsNullOrEmpty(token) && token != Token)
                {
                    Token = token;
                    RaiseCredentials(token);
                }
                _ws = ws;
                ready.TrySetResult();
                break;
            case "ed.installedApp.get":
                _appsWaiter?.TrySetResult(msg["data"]?["data"] as JsonArray ?? []);
                break;
            case "ms.remote.imeEnd" or "ms.remote.imeStart":
                _textStarted = false;
                break;
        }
    }

    private Task SendAsync(string json, CancellationToken ct) =>
        (_ws ?? throw new TvException(TvErrorCode.NotConnected, "Not connected to the TV")).SendTextAsync(json, ct);

    private static string Emit(string evt, string to, JsonObject? data = null)
    {
        var p = new JsonObject { ["event"] = evt, ["to"] = to };
        if (data is not null) p["data"] = data;
        return new JsonObject { ["method"] = "ms.channel.emit", ["params"] = p }.ToJsonString();
    }

    public override Task SendButtonAsync(string button, CancellationToken ct = default) => SendAsync(BuildKeyCommand(TvButtons.Map(Keys, button)), ct);

    public override async Task InsertTextAsync(string text, CancellationToken ct = default)
    {
        if (!_textStarted)
        {
            // Some TVs need this broadcast before they accept text.
            await SendAsync(Emit("custom.remote.textReceived", "broadcast"), ct).ConfigureAwait(false);
            _textStarted = true;
        }
        await SendAsync(BuildTextCommand(text), ct).ConfigureAwait(false);
    }

    public override async Task SendEnterAsync(CancellationToken ct = default)
    {
        await SendAsync(new JsonObject { ["method"] = "ms.remote.control", ["params"] = new JsonObject { ["TypeOfRemote"] = "SendInputEnd" } }.ToJsonString(), ct).ConfigureAwait(false);
        _textStarted = false;
    }

    public override async Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default)
    {
        var waiter = _appsWaiter = new TaskCompletionSource<JsonArray>(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendAsync(Emit("ed.installedApp.get", "host"), ct).ConfigureAwait(false);
        JsonArray apps;
        try
        {
            apps = await waiter.Task.WaitAsync(Options.RequestTimeout ?? TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TvException(TvErrorCode.Timeout, "The TV did not send its app list");
        }
        var list = apps.OfType<JsonObject>()
            .Select(a => (Id: a["appId"]?.ToString() ?? "", Name: a["name"]?.ToString() ?? "", Type: a["app_type"] is JsonValue v && v.TryGetValue<int>(out var t) ? t : 0))
            .Where(a => a.Id.Length > 0).ToList();
        _appTypes = list.ToDictionary(a => a.Id, a => a.Type);
        return [.. list.Select(a => new TvApp(a.Id, a.Name.Length > 0 ? a.Name : a.Id))];
    }

    public override Task LaunchAppAsync(string id, CancellationToken ct = default)
    {
        var type = _appTypes.TryGetValue(id, out var t) && t == 2 ? "DEEP_LINK" : "NATIVE_LAUNCH";
        return SendAsync(Emit("ed.apps.launch", "host", new JsonObject { ["action_type"] = type, ["appId"] = id, ["metaTag"] = "" }), ct);
    }

    public override Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default) => Task.FromResult(Inputs);

    public override Task SwitchInputAsync(string id, CancellationToken ct = default)
    {
        if (!Inputs.Any(i => i.Id == id)) throw new TvException(TvErrorCode.BadInput, $"Unknown input: {id}");
        return SendAsync(BuildKeyCommand(id), ct);
    }

    public override Task PowerOffAsync(CancellationToken ct = default) => SendAsync(BuildKeyCommand("KEY_POWER"), ct);

    public override async Task<TvInfo> GetInfoAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = TvNet.CreateHttpClient(Host);
            var res = await TvNet.SendAsync(http, HttpMethod.Get, $"{RestBase}/api/v2/", ct: ct).ConfigureAwait(false);
            var device = JsonNode.Parse(res.Body)?["device"];
            return new TvInfo(device?["modelName"]?.ToString(), "Samsung", null, device?["wifiMac"]?.ToString());
        }
        catch
        {
            return new TvInfo(null, "Samsung", null, null);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _closedByUser = true;
        var ws = _ws;
        _ws = null;
        if (ws is not null) await ws.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
