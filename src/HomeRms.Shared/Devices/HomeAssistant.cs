using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Devices;

public enum HaErrorCode { Unauthorized, Unreachable, Timeout, BadResponse, BadInput, CertificateNotTrusted }

/// <summary>A Home Assistant error with a stable code the UI turns into a translated message.</summary>
public sealed class HaException(HaErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public HaErrorCode Code { get; } = code;
}

/// <summary>One Home Assistant entity (from /api/states) with the attributes the native dashboard uses.</summary>
public sealed record HaEntity(string EntityId, string State, JsonObject Attributes)
{
    public string Domain => EntityId[..EntityId.IndexOf('.')];
    public string Name => Attr("friendly_name") ?? EntityId[(EntityId.IndexOf('.') + 1)..].Replace('_', ' ');
    public bool IsOn => State is "on" or "open" or "opening" or "playing" or "heat" or "cool" or "auto" or "heat_cool" or "home";
    public bool IsUnavailable => State is "unavailable" or "unknown";
    public string? Unit => Attr("unit_of_measurement");
    public string? DeviceClass => Attr("device_class");
    /// <summary>Light brightness in percent (0–100), null when off or not dimmable.</summary>
    public int? BrightnessPercent => Num("brightness") is { } b ? (int)Math.Round(b * 100 / 255.0) : null;
    public bool Dimmable => Attributes["supported_color_modes"] is JsonArray modes
        ? modes.Any(m => m?.ToString() is { } s && s != "onoff")
        : Num("brightness") is not null;
    public double? CurrentTemperature => Num("current_temperature");
    public double? TargetTemperature => Num("temperature");
    public double MinTemperature => Num("min_temp") ?? 7;
    public double MaxTemperature => Num("max_temp") ?? 35;
    public double TemperatureStep => Num("target_temp_step") ?? 0.5;
    public IReadOnlyList<string> HvacModes => Attributes["hvac_modes"] is JsonArray a ? [.. a.Select(x => x?.ToString()).OfType<string>()] : [];
    public double? VolumeLevel => Num("volume_level");
    public string? MediaTitle => Attr("media_title");
    public int? CoverPosition => Num("current_position") is { } p ? (int)p : null;
    public int SupportedFeatures => (int)(Num("supported_features") ?? 0);

    public string? Attr(string key) => Attributes[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : Attributes[key]?.ToJsonString();

    public double? Num(string key) => Attributes[key] is JsonValue v
        ? v.TryGetValue<double>(out var d) ? d : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var n) ? n : v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null
        : null;
}

/// <summary>An area (room) and the entities assigned to it (directly or through their device).</summary>
public sealed record HaArea(string Name, IReadOnlyList<string> EntityIds);

/// <summary>A service call: POST /api/services/&lt;domain&gt;/&lt;service&gt; with a JSON body.</summary>
public sealed record HaServiceCall(string Domain, string Service, JsonObject Data)
{
    public string Path => $"/api/services/{Domain}/{Service}";
}

/// <summary>Instance information from /api/config.</summary>
public sealed record HaConfig(string? LocationName, string? Version);

/// <summary>Parses Home Assistant REST answers and builds the service calls behind the native dashboard controls.</summary>
public static partial class HaApi
{
    /// <summary>Domains the dashboard shows, in display order. Others are skipped (automations, zones, updates…).</summary>
    public static readonly IReadOnlyList<string> Domains =
        ["light", "switch", "fan", "cover", "climate", "media_player", "scene", "script", "lock", "sensor", "binary_sensor"];

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*\.[a-z0-9_]+$")] private static partial Regex EntityIdPattern();
    [GeneratedRegex(@"^[a-z_][a-z0-9_]*$")] private static partial Regex NamePattern();

    public static bool IsValidEntityId(string? id) => id is { Length: <= 255 } && EntityIdPattern().IsMatch(id);

    public static IReadOnlyList<HaEntity> ParseStates(string json)
    {
        var list = new List<HaEntity>();
        if (JsonNode.Parse(json) is not JsonArray array) throw new HaException(HaErrorCode.BadResponse, "Unexpected /api/states answer");
        foreach (var item in array.OfType<JsonObject>())
        {
            var id = item["entity_id"]?.ToString();
            if (!IsValidEntityId(id)) continue;
            list.Add(new HaEntity(id!, item["state"]?.ToString() ?? "unknown", item["attributes"] as JsonObject ?? new JsonObject()));
        }
        return list;
    }

    public static HaConfig ParseConfig(string json)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new HaException(HaErrorCode.BadResponse, "Unexpected /api/config answer");
        return new HaConfig(o["location_name"]?.ToString(), o["version"]?.ToString());
    }

    /// <summary>Template rendered by POST /api/template: every area with its entities, as JSON.</summary>
    public const string AreasTemplate =
        "{% set ns = namespace(r=[]) %}{% for a in areas() %}{% set ns.r = ns.r + [{'name': area_name(a), 'entities': area_entities(a)}] %}{% endfor %}{{ ns.r | tojson }}";

    public static IReadOnlyList<HaArea> ParseAreas(string rendered)
    {
        try
        {
            if (JsonNode.Parse(rendered) is not JsonArray array) return [];
            return
            [
                .. array.OfType<JsonObject>()
                    .Select(a => new HaArea(a["name"]?.ToString() ?? "", a["entities"] is JsonArray e ? [.. e.Select(x => x?.ToString()).Where(IsValidEntityId).OfType<string>()] : []))
                    .Where(a => a.Name.Length > 0)
                    .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static HaServiceCall Call(string domain, string service, string entityId, JsonObject? extra = null)
    {
        if (!NamePattern().IsMatch(domain) || !NamePattern().IsMatch(service)) throw new HaException(HaErrorCode.BadInput, "Invalid service name");
        if (!IsValidEntityId(entityId)) throw new HaException(HaErrorCode.BadInput, "Invalid entity id");
        var data = new JsonObject { ["entity_id"] = entityId };
        foreach (var (k, v) in extra ?? []) data[k] = v?.DeepClone();
        return new HaServiceCall(domain, service, data);
    }

    /// <summary>On / off for lights, switches, fans, media players, scripts; lock / unlock for locks.</summary>
    public static HaServiceCall Toggle(HaEntity e, bool on) => e.Domain switch
    {
        "lock" => Call("lock", on ? "unlock" : "lock", e.EntityId),
        "cover" => Call("cover", on ? "open_cover" : "close_cover", e.EntityId),
        "light" or "switch" or "fan" or "media_player" or "input_boolean" or "script" or "climate" => Call(e.Domain, on ? "turn_on" : "turn_off", e.EntityId),
        _ => throw new HaException(HaErrorCode.BadInput, $"{e.Domain} cannot be switched"),
    };

    public static HaServiceCall SetBrightness(HaEntity e, int percent) =>
        Call("light", "turn_on", e.EntityId, new JsonObject { ["brightness_pct"] = Math.Clamp(percent, 1, 100) });

    /// <summary>"open", "close" or "stop".</summary>
    public static HaServiceCall Cover(HaEntity e, string action) => action switch
    {
        "open" => Call("cover", "open_cover", e.EntityId),
        "close" => Call("cover", "close_cover", e.EntityId),
        "stop" => Call("cover", "stop_cover", e.EntityId),
        _ => throw new HaException(HaErrorCode.BadInput, "Unknown cover action"),
    };

    public static HaServiceCall SetTemperature(HaEntity e, double target)
    {
        var step = e.TemperatureStep <= 0 ? 0.5 : e.TemperatureStep;
        var value = Math.Clamp(Math.Round(target / step) * step, e.MinTemperature, e.MaxTemperature);
        return Call("climate", "set_temperature", e.EntityId, new JsonObject { ["temperature"] = value });
    }

    public static HaServiceCall SetHvacMode(HaEntity e, string mode)
    {
        if (!e.HvacModes.Contains(mode)) throw new HaException(HaErrorCode.BadInput, "Mode not supported by this thermostat");
        return Call("climate", "set_hvac_mode", e.EntityId, new JsonObject { ["hvac_mode"] = mode });
    }

    /// <summary>Runs a scene or a script.</summary>
    public static HaServiceCall Activate(HaEntity e) => e.Domain switch
    {
        "scene" => Call("scene", "turn_on", e.EntityId),
        "script" => Call("script", "turn_on", e.EntityId),
        _ => throw new HaException(HaErrorCode.BadInput, $"{e.Domain} cannot be run"),
    };

    public static HaServiceCall MediaPlayPause(HaEntity e) => Call("media_player", "media_play_pause", e.EntityId);

    public static HaServiceCall SetVolume(HaEntity e, double level) =>
        Call("media_player", "volume_set", e.EntityId, new JsonObject { ["volume_level"] = Math.Round(Math.Clamp(level, 0, 1), 2) });

    /// <summary>The sensor's value for display ("21.5 °C", "Open").</summary>
    public static string DisplayState(HaEntity e)
    {
        if (e.IsUnavailable) return e.State;
        if (e.Unit is { } unit)
            return double.TryParse(e.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? $"{d.ToString(Math.Abs(d) >= 100 ? "0" : "0.#", CultureInfo.CurrentCulture)} {unit}"
                : $"{e.State} {unit}";
        return e.State;
    }
}

/// <summary>
/// Home Assistant REST client (long-lived access token, Bearer auth). Only the endpoints the native dashboard needs:
/// /api/config, /api/states, /api/template (areas) and /api/services. For https with a self-signed certificate it
/// accepts only the certificate the user pinned for that device; everything else is validated normally.
/// </summary>
public sealed class HaClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _token;

    public HaClient(Uri baseUrl, string token, IEnumerable<PinnedCertificate>? pins = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace)) throw new HaException(HaErrorCode.BadInput, "The access token is empty or malformed");
        _base = new Uri(baseUrl.GetLeftPart(UriPartial.Authority) + "/");
        _token = token.Trim();
        var pinList = pins?.ToList() ?? [];
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (cert is null || request.RequestUri is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
                var decision = CertificatePinning.Decide(_base, request.RequestUri, CertificateProblem.UntrustedIssuer, CertificatePinning.Sha256(cert.RawData), pinList);
                return decision == PinDecision.AllowPinned;
            },
        })
        { Timeout = timeout ?? TimeSpan.FromSeconds(8) };
    }

    public Uri BaseUrl => _base;

    /// <summary>The request a call sends (exposed for tests): Bearer token, JSON accept, optional JSON body.</summary>
    public HttpRequestMessage BuildRequest(HttpMethod method, string path, JsonNode? body = null)
    {
        if (!path.StartsWith("/api/", StringComparison.Ordinal) && path != "/api/") throw new HaException(HaErrorCode.BadInput, "Only /api paths are called");
        var request = new HttpRequestMessage(method, new Uri(_base, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    private async Task<string> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = BuildRequest(method, path, body);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HaException(HaErrorCode.Timeout, "Home Assistant did not answer in time", ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new HaException(HaErrorCode.CertificateNotTrusted, "The certificate is not trusted", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new HaException(HaErrorCode.Unreachable, ex.Message, ex);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new HaException(HaErrorCode.Unauthorized, "The access token was refused");
            if (!response.IsSuccessStatusCode) throw new HaException(HaErrorCode.BadResponse, $"HTTP {(int)response.StatusCode}");
            return text;
        }
    }

    public async Task<HaConfig> GetConfigAsync(CancellationToken ct = default) =>
        HaApi.ParseConfig(await SendAsync(HttpMethod.Get, "/api/config", null, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<HaEntity>> GetStatesAsync(CancellationToken ct = default)
    {
        try { return HaApi.ParseStates(await SendAsync(HttpMethod.Get, "/api/states", null, ct).ConfigureAwait(false)); }
        catch (JsonException ex) { throw new HaException(HaErrorCode.BadResponse, "Unreadable /api/states answer", ex); }
    }

    /// <summary>Areas through the template API; empty when templates are unavailable (the dashboard then groups by type only).</summary>
    public async Task<IReadOnlyList<HaArea>> GetAreasAsync(CancellationToken ct = default)
    {
        try
        {
            var text = await SendAsync(HttpMethod.Post, "/api/template", new JsonObject { ["template"] = HaApi.AreasTemplate }, ct).ConfigureAwait(false);
            return HaApi.ParseAreas(text);
        }
        catch (HaException ex) when (ex.Code == HaErrorCode.BadResponse)
        {
            return [];
        }
    }

    public Task CallServiceAsync(HaServiceCall call, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, call.Path, call.Data, ct);

    public void Dispose() => _http.Dispose();
}
