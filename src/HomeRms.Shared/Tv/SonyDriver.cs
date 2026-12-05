using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Sony BRAVIA over its IP control API: JSON-RPC on /sony/{service} and IR codes over IRCC (SOAP), both with the
/// pre-shared key the owner sets on the TV (Settings → Network → Home network → IP control → Pre-Shared Key).
/// Ported from universal-tv-remote (sony.js, based on pybravia). Not yet tested on a real TV.
/// </summary>
public sealed class SonyDriver : TvDriverBase
{
    public static readonly IReadOnlyDictionary<string, string> Keys = BuildKeys();
    private static Dictionary<string, string> BuildKeys()
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["UP"] = "Up", ["DOWN"] = "Down", ["LEFT"] = "Left", ["RIGHT"] = "Right", ["ENTER"] = "Confirm", ["BACK"] = "Return", ["EXIT"] = "Exit",
            ["HOME"] = "Home", ["QMENU"] = "ActionMenu", ["INFO"] = "Display", ["GUIDE"] = "GGuide", ["VOLUMEUP"] = "VolumeUp",
            ["VOLUMEDOWN"] = "VolumeDown", ["MUTE"] = "Mute", ["CHANNELUP"] = "ChannelUp", ["CHANNELDOWN"] = "ChannelDown", ["PLAY"] = "Play",
            ["PAUSE"] = "Pause", ["STOP"] = "Stop", ["REWIND"] = "Rewind", ["FASTFORWARD"] = "Forward", ["RED"] = "Red", ["GREEN"] = "Green",
            ["YELLOW"] = "Yellow", ["BLUE"] = "Blue",
        };
        for (var d = 0; d <= 9; d++) keys[d.ToString()] = $"Num{d}";
        return keys;
    }

    private static readonly HashSet<int> AuthErrors = [401, 402, 403];

    private readonly HttpClient _http;
    private Dictionary<string, string> _codes = new(StringComparer.Ordinal);
    private TvInfo? _info;
    private int _nextId = 1;
    private bool _connected;

    public SonyDriver(string host, string? psk = null, TvDriverOptions? options = null) : base(host, options)
    {
        Psk = string.IsNullOrWhiteSpace(psk) ? null : psk;
        _http = TvNet.CreateHttpClient(host);
    }

    public override TvBrand Brand => TvBrand.Sony;
    public override TvCapabilities Capabilities =>
        TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.VolumeSet | TvCapabilities.Mute |
        TvCapabilities.ScreenOff | TvCapabilities.PowerOff;
    public override IReadOnlyList<string> Buttons => [.. Keys.Keys];
    public override bool IsConnected => _connected && !IsClosed;
    public string? Psk { get; private set; }
    private string Base => Options.BaseUrl ?? $"http://{TvNet.UrlHost(Host)}";

    /// <summary>A JSON-RPC request body (exposed for tests).</summary>
    public static string BuildRpcBody(string method, JsonArray? parameters, int id, string version = "1.0") => new JsonObject
    {
        ["method"] = method,
        ["params"] = parameters ?? [],
        ["id"] = id,
        ["version"] = version,
    }.ToJsonString();

    /// <summary>The IRCC SOAP envelope for one IR code (exposed for tests).</summary>
    public static string BuildIrccEnvelope(string code) =>
        "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
        "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
        $"<u:X_SendIRCC xmlns:u=\"urn:schemas-sony-com:service:IRCC:1\"><IRCCCode>{SecurityElement.Escape(code)}</IRCCCode></u:X_SendIRCC>" +
        "</s:Body></s:Envelope>";

    private IEnumerable<KeyValuePair<string, string>> AuthHeader() => [new("X-Auth-PSK", Psk ?? "")];

    private async Task<JsonArray> RpcAsync(string service, string method, JsonArray? parameters = null, string version = "1.0", CancellationToken ct = default)
    {
        var res = await TvNet.SendAsync(_http, HttpMethod.Post, $"{Base}/sony/{service}",
            BuildRpcBody(method, parameters, Interlocked.Increment(ref _nextId), version), "application/json", AuthHeader(), ct).ConfigureAwait(false);
        if (AuthErrors.Contains(res.Status)) throw new TvException(TvErrorCode.BadPin, "The TV rejected the key");
        JsonObject? data;
        try { data = JsonNode.Parse(res.Body) as JsonObject; }
        catch (JsonException ex) { throw new TvException(TvErrorCode.RequestFailed, $"The TV answered with status {res.Status}", ex); }
        if (data?["error"] is JsonArray error)
        {
            var code = error.Count > 0 && error[0] is JsonValue v && v.TryGetValue<int>(out var c) ? c : 0;
            if (AuthErrors.Contains(code)) throw new TvException(TvErrorCode.BadPin, "The TV rejected the key");
            throw new TvException(TvErrorCode.RequestFailed, error.Count > 1 ? error[1]?.ToString() ?? $"{code}" : $"{code}");
        }
        if (data is null) throw new TvException(TvErrorCode.RequestFailed, $"The TV answered with status {res.Status}");
        return data["result"] as JsonArray ?? [];
    }

    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        ResetClosed();
        if (Psk is not null)
        {
            try
            {
                await LoadSystemAsync(ct).ConfigureAwait(false);
                _connected = true;
                return Psk;
            }
            catch (TvException ex) when (ex.Code == TvErrorCode.BadPin)
            {
                Psk = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                throw Unreachable(ex);
            }
        }
        try
        {
            await RpcAsync("system", "getPowerStatus", ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Unreachable(ex);
        }
        var key = await AskForCodeAsync(TvPairingKind.Psk, async typed =>
        {
            Psk = typed;
            try
            {
                await LoadSystemAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                Psk = null;
                throw;
            }
            return typed;
        }, ct).ConfigureAwait(false);
        _connected = true;
        RaiseCredentials(key);
        return key;
    }

    private TvException Unreachable(Exception ex) =>
        ex is TvException { Code: TvErrorCode.RequestFailed } t ? t : new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", ex);

    private async Task LoadSystemAsync(CancellationToken ct)
    {
        var system = (await RpcAsync("system", "getSystemInformation", ct: ct).ConfigureAwait(false)).FirstOrDefault() as JsonObject;
        _info = new TvInfo(system?["model"]?.ToString(), "Sony", system?["macAddr"]?.ToString(), null);
        var remote = await RpcAsync("system", "getRemoteControllerInfo", ct: ct).ConfigureAwait(false);
        _codes = (remote.Count > 1 ? remote[1] as JsonArray : null)?.OfType<JsonObject>()
            .Where(o => o["name"] is not null && o["value"] is not null)
            .GroupBy(o => o["name"]!.ToString())
            .ToDictionary(g => g.Key, g => g.First()["value"]!.ToString(), StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
    }

    public override Task<TvInfo> GetInfoAsync(CancellationToken ct = default) => Task.FromResult(_info ?? new TvInfo(null, "Sony", null, null));

    public override void WatchState() => StartPolling(async ct =>
    {
        var list = (await RpcAsync("audio", "getVolumeInformation", ct: ct).ConfigureAwait(false)).FirstOrDefault() as JsonArray ?? [];
        var speaker = list.OfType<JsonObject>().FirstOrDefault(i => i["target"]?.ToString() == "speaker") ?? list.FirstOrDefault() as JsonObject;
        if (speaker is null) return;
        var volume = speaker["volume"] is JsonValue v && v.TryGetValue<int>(out var vol) ? vol : (int?)null;
        var muted = speaker["mute"] is JsonValue m && m.TryGetValue<bool>(out var mu) ? mu : (bool?)null;
        RaiseState(new TvState(volume, muted));
    });

    public override async Task SendButtonAsync(string button, CancellationToken ct = default)
    {
        if (!_codes.TryGetValue(TvButtons.Map(Keys, button), out var code)) throw Unsupported();
        var res = await TvNet.SendAsync(_http, HttpMethod.Post, $"{Base}/sony/ircc", BuildIrccEnvelope(code), "text/xml; charset=UTF-8",
            [.. AuthHeader(), new("SOAPACTION", "\"urn:schemas-sony-com:service:IRCC:1#X_SendIRCC\"")], ct).ConfigureAwait(false);
        if (res.Status >= 300) throw new TvException(TvErrorCode.RequestFailed, $"The TV answered with status {res.Status}");
    }

    public override Task InsertTextAsync(string text, CancellationToken ct = default) => RpcAsync("appControl", "setTextForm", [text], ct: ct);

    public override async Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default)
    {
        var apps = (await RpcAsync("appControl", "getApplicationList", ct: ct).ConfigureAwait(false)).FirstOrDefault() as JsonArray ?? [];
        return [.. apps.OfType<JsonObject>().Select(a => new TvApp(a["uri"]?.ToString() ?? "", a["title"]?.ToString() ?? "", a["icon"]?.ToString())).Where(a => a.Id.Length > 0)];
    }

    public override Task LaunchAppAsync(string id, CancellationToken ct = default) =>
        RpcAsync("appControl", "setActiveApp", [new JsonObject { ["uri"] = id }], ct: ct);

    public override async Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default)
    {
        var inputs = (await RpcAsync("avContent", "getCurrentExternalInputsStatus", ct: ct).ConfigureAwait(false)).FirstOrDefault() as JsonArray ?? [];
        return [.. inputs.OfType<JsonObject>()
            .Select(i => new TvInput(i["uri"]?.ToString() ?? "", i["label"]?.ToString() is { Length: > 0 } l ? l : i["title"]?.ToString() ?? ""))
            .Where(i => i.Id.Length > 0)];
    }

    public override Task SwitchInputAsync(string id, CancellationToken ct = default) =>
        RpcAsync("avContent", "setPlayContent", [new JsonObject { ["uri"] = id }], ct: ct);

    public override Task SetVolumeAsync(int volume, CancellationToken ct = default) =>
        RpcAsync("audio", "setAudioVolume", [new JsonObject { ["target"] = "speaker", ["volume"] = Math.Clamp(volume, 0, 100).ToString() }], ct: ct);

    public override Task SetMuteAsync(bool mute, CancellationToken ct = default) =>
        RpcAsync("audio", "setAudioMute", [new JsonObject { ["status"] = mute }], ct: ct);

    public override Task ScreenOffAsync(CancellationToken ct = default) =>
        RpcAsync("system", "setPowerSavingMode", [new JsonObject { ["mode"] = "pictureOff" }], ct: ct);

    public override Task ScreenOnAsync(CancellationToken ct = default) =>
        RpcAsync("system", "setPowerSavingMode", [new JsonObject { ["mode"] = "off" }], ct: ct);

    public override Task PowerOffAsync(CancellationToken ct = default) =>
        RpcAsync("system", "setPowerStatus", [new JsonObject { ["status"] = false }], ct: ct);

    public override async ValueTask DisposeAsync()
    {
        _connected = false;
        _http.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
