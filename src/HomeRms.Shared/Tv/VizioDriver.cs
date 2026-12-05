using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Vizio SmartCast TVs over their HTTPS API (7345 on firmware 4.0+, 9000 before). Pairing shows a PIN on the TV and
/// returns an auth token. Ported from universal-tv-remote (vizio.js, based on pyvizio). Not yet tested on a real TV.
/// </summary>
public sealed class VizioDriver : TvDriverBase
{
    /// <summary>The TV ties its token to this device ID, so it must never change once TVs are paired.</summary>
    public const string DeviceId = "home-rms-controller";
    private const string DeviceName = "Home RMS";
    private const string InputsPath = "/menu_native/dynamic/tv_settings/devices/name_input";
    private const string CurrentInputPath = "/menu_native/dynamic/tv_settings/devices/current_input";
    private const string VolumePath = "/menu_native/dynamic/tv_settings/audio/volume";

    public static readonly IReadOnlyDictionary<string, (int Codeset, int Code)> Keys = new Dictionary<string, (int, int)>(StringComparer.Ordinal)
    {
        ["FASTFORWARD"] = (2, 0), ["REWIND"] = (2, 1), ["PAUSE"] = (2, 2), ["PLAY"] = (2, 3), ["DOWN"] = (3, 0), ["LEFT"] = (3, 1), ["ENTER"] = (3, 2),
        ["UP"] = (3, 8), ["RIGHT"] = (3, 7), ["BACK"] = (4, 0), ["INFO"] = (4, 6), ["MENU"] = (4, 8), ["QMENU"] = (4, 8), ["HOME"] = (4, 15),
        ["VOLUMEDOWN"] = (5, 0), ["VOLUMEUP"] = (5, 1), ["MUTE"] = (5, 4), ["CHANNELDOWN"] = (8, 0), ["CHANNELUP"] = (8, 1), ["EXIT"] = (9, 0),
    };

    private readonly HttpClient _http;
    private string? _base;

    public VizioDriver(string host, string? token = null, TvDriverOptions? options = null) : base(host, options)
    {
        Token = string.IsNullOrWhiteSpace(token) ? null : token;
        _http = TvNet.CreateHttpClient(host);
    }

    public override TvBrand Brand => TvBrand.Vizio;
    public override TvCapabilities Capabilities => TvCapabilities.Inputs | TvCapabilities.VolumeSet | TvCapabilities.PowerOff;
    public override IReadOnlyList<string> Buttons => [.. Keys.Keys];
    public override bool IsConnected => _base is not null && !IsClosed;
    public string? Token { get; private set; }

    private IReadOnlyList<string> Bases => Options.Bases ?? [$"https://{TvNet.UrlHost(Host)}:7345", $"https://{TvNet.UrlHost(Host)}:9000"];

    /// <summary>A key press body (exposed for tests).</summary>
    public static string BuildKeyCommand(int codeset, int code) => new JsonObject
    {
        ["KEYLIST"] = new JsonArray(new JsonObject { ["CODESET"] = codeset, ["CODE"] = code, ["ACTION"] = "KEYPRESS" }),
    }.ToJsonString();

    public static string BuildPairingStart() => new JsonObject { ["DEVICE_ID"] = DeviceId, ["DEVICE_NAME"] = DeviceName }.ToJsonString();

    public static string BuildPairingResponse(int challenge, string pin, int pairingToken) => new JsonObject
    {
        ["DEVICE_ID"] = DeviceId, ["CHALLENGE_TYPE"] = challenge, ["RESPONSE_VALUE"] = pin, ["PAIRING_REQ_TOKEN"] = pairingToken,
    }.ToJsonString();

    /// <summary>Field names differ in case between firmware versions.</summary>
    public static JsonNode? Field(JsonNode? node, string name) =>
        node is JsonObject o ? o.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;

    private Task<JsonObject> CallAsync(HttpMethod method, string path, string? body = null, CancellationToken ct = default) =>
        CallAtAsync(_base ?? throw new TvException(TvErrorCode.NotConnected, "Not connected to the TV"), method, path, body, ct);

    private async Task<JsonObject> CallAtAsync(string baseUrl, HttpMethod method, string path, string? body, CancellationToken ct)
    {
        KeyValuePair<string, string>[] headers = Token is null ? [] : [new("AUTH", Token)];
        var res = await TvNet.SendAsync(_http, method, baseUrl + path, body, "application/json", headers, ct).ConfigureAwait(false);
        JsonObject? data;
        try { data = JsonNode.Parse(res.Body) as JsonObject; }
        catch (JsonException ex) { throw new TvException(TvErrorCode.RequestFailed, "The TV sent an unexpected answer", ex); }
        var result = (Field(Field(data, "status"), "result")?.ToString() ?? "").ToUpperInvariant();
        return result switch
        {
            "SUCCESS" => data!,
            "PAIRING_DENIED" => throw new TvException(TvErrorCode.BadPin, "The code is not correct"),
            "REQUIRES_PAIRING" => throw new TvException(TvErrorCode.NotPaired, "The TV needs a new pairing"),
            _ => throw new TvException(TvErrorCode.RequestFailed, $"The TV answered: {(result.Length > 0 ? result : "unknown")}"),
        };
    }

    private async Task<string> FindBaseAsync(CancellationToken ct)
    {
        Exception? last = null;
        foreach (var b in Bases)
        {
            try
            {
                await CallAtAsync(b, HttpMethod.Get, "/state/device/deviceinfo", null, ct).ConfigureAwait(false);
                return b;
            }
            catch (TvException ex) when (ex.Code is TvErrorCode.RequestFailed or TvErrorCode.NotPaired)
            {
                return b; // it answered like a Vizio
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", last);
    }

    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        ResetClosed();
        _base = await FindBaseAsync(ct).ConfigureAwait(false);
        if (Token is not null)
        {
            try
            {
                await CallAsync(HttpMethod.Get, "/state/device/power_mode", ct: ct).ConfigureAwait(false);
                return Token;
            }
            catch (TvException ex) when (ex.Code == TvErrorCode.NotPaired)
            {
                Token = null;
            }
        }
        var started = await CallAsync(HttpMethod.Put, "/pairing/start", BuildPairingStart(), ct).ConfigureAwait(false);
        var item = Field(started, "item");
        var pairingToken = Field(item, "pairing_req_token")?.GetValue<int>() ?? 0;
        var challenge = Field(item, "challenge_type")?.GetValue<int>() ?? 1;
        var token = await AskForCodeAsync(TvPairingKind.Pin, async pin =>
        {
            var paired = await CallAsync(HttpMethod.Put, "/pairing/pair", BuildPairingResponse(challenge, pin, pairingToken), ct).ConfigureAwait(false);
            return Field(Field(paired, "item"), "auth_token")?.ToString() ?? throw new TvException(TvErrorCode.PairingRejected, "The TV sent no token");
        }, ct).ConfigureAwait(false);
        Token = token;
        RaiseCredentials(token);
        return token;
    }

    public override void WatchState() => StartPolling(async ct =>
    {
        var data = await CallAsync(HttpMethod.Get, VolumePath, ct: ct).ConfigureAwait(false);
        var value = Field((Field(data, "items") as JsonArray)?.FirstOrDefault(), "value");
        if (value is JsonValue v && v.TryGetValue<int>(out var volume)) RaiseState(new TvState(volume));
    });

    private Task PressAsync((int Codeset, int Code) key, CancellationToken ct) =>
        CallAsync(HttpMethod.Put, "/key_command/", BuildKeyCommand(key.Codeset, key.Code), ct);

    public override Task SendButtonAsync(string button, CancellationToken ct = default) => PressAsync(TvButtons.Map(Keys, button), ct);

    public override async Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default)
    {
        var data = await CallAsync(HttpMethod.Get, InputsPath, ct: ct).ConfigureAwait(false);
        return [.. (Field(data, "items") as JsonArray ?? []).Select(item =>
        {
            var name = Field(item, "name")?.ToString() ?? "";
            var value = Field(item, "value");
            var label = value is JsonObject ? Field(value, "name")?.ToString() : null;
            return new TvInput(name, string.IsNullOrEmpty(label) ? name : label);
        }).Where(i => i.Id.Length > 0)];
    }

    private async Task ModifyAsync(string path, JsonNode value, CancellationToken ct)
    {
        var current = await CallAsync(HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
        var hash = Field((Field(current, "items") as JsonArray)?.FirstOrDefault(), "hashval")?.DeepClone();
        await CallAsync(HttpMethod.Put, path, new JsonObject { ["REQUEST"] = "MODIFY", ["VALUE"] = value, ["HASHVAL"] = hash }.ToJsonString(), ct).ConfigureAwait(false);
    }

    public override Task SwitchInputAsync(string id, CancellationToken ct = default) => ModifyAsync(CurrentInputPath, JsonValue.Create(id), ct);
    public override Task SetVolumeAsync(int volume, CancellationToken ct = default) => ModifyAsync(VolumePath, JsonValue.Create(Math.Clamp(volume, 0, 100)), ct);
    public override Task PowerOffAsync(CancellationToken ct = default) => PressAsync((11, 0), ct);

    public override async Task<TvInfo> GetInfoAsync(CancellationToken ct = default)
    {
        try
        {
            var data = await CallAsync(HttpMethod.Get, "/state/device/deviceinfo", ct: ct).ConfigureAwait(false);
            var value = Field((Field(data, "items") as JsonArray)?.FirstOrDefault(), "value");
            var model = Field(value, "model_name")?.ToString() ?? Field(Field(value, "system_info"), "model_name")?.ToString();
            return new TvInfo(model, "Vizio", null, null);
        }
        catch
        {
            return new TvInfo(null, "Vizio", null, null);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _base = null;
        _http.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
