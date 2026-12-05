using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Security;

namespace HomeRms.Shared.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<QuickCommandKind>))]
public enum QuickCommandKind
{
    [JsonStringEnumMemberName("http")] Http,
    [JsonStringEnumMemberName("ssh")] Ssh,
}

/// <summary>A header of a custom HTTP command. A secret value (an auth token) is stored protected, never in plain text.</summary>
public sealed class QuickHeader
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HomeRMS.Devices.QuickHeader.v1");

    public string Name { get; set; } = "";
    /// <summary>Plain value (only when <see cref="IsSecret"/> is false).</summary>
    public string Value { get; set; } = "";
    /// <summary>Protected value (DPAPI on Windows) when <see cref="IsSecret"/> is true.</summary>
    public string ProtectedValue { get; set; } = "";
    public bool IsSecret { get; set; }

    public string GetValue() => IsSecret ? UserSecretProtector.Unprotect(ProtectedValue, Entropy) ?? "" : Value;

    public void SetValue(string? value, bool secret)
    {
        IsSecret = secret;
        if (secret)
        {
            ProtectedValue = UserSecretProtector.Protect(value, Entropy);
            Value = "";
        }
        else
        {
            Value = value ?? "";
            ProtectedValue = "";
        }
    }

    public QuickHeader Clone() => new() { Name = Name, Value = Value, ProtectedValue = ProtectedValue, IsSecret = IsSecret };
}

/// <summary>A user-defined quick command of a device: an HTTP request to the device, or a command over SSH.</summary>
public sealed class CustomQuickCommand
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public QuickCommandKind Kind { get; set; }
    public string Method { get; set; } = "GET";
    /// <summary>"/api/status" (relative to the device's address) or a full URL on the same host.</summary>
    public string Path { get; set; } = "/";
    public List<QuickHeader> Headers { get; set; } = [];
    public string Body { get; set; } = "";
    public string ContentType { get; set; } = "application/json";
    public string SshCommand { get; set; } = "";
    public bool RequiresConfirmation { get; set; }

    public CustomQuickCommand Clone() => new()
    {
        Id = Id, Name = Name, Kind = Kind, Method = Method, Path = Path, Headers = [.. Headers.Select(h => h.Clone())], Body = Body,
        ContentType = ContentType, SshCommand = SshCommand, RequiresConfirmation = RequiresConfirmation,
    };

    /// <summary>"GET /api/status" / "ssh: sudo reboot" (no secrets).</summary>
    [JsonIgnore]
    public string Summary => Kind == QuickCommandKind.Ssh ? "ssh: " + SshCommand.Split('\n')[0].Trim() : $"{Method} {Path}";
}

/// <summary>What a quick action does (decides who runs it).</summary>
public enum QuickActionKind { Ping, WebPort, WakeOnLan, OpenWeb, DeviceApi, Printer, Custom }

/// <summary>One entry of a device's Quick actions menu.</summary>
public sealed record QuickAction(string Id, string Title, QuickActionKind Kind, bool Destructive = false, bool NeedsToken = false, string? ConfirmText = null)
{
    /// <summary>True when the action changes the device and must be confirmed first.</summary>
    public bool RequiresConfirmation => Destructive;
}

/// <summary>The outcome of a quick action, shown in the result panel and written to the activity log.</summary>
public sealed record QuickResult(bool Ok, string Title, string Summary, string Detail = "", int? StatusCode = null, TimeSpan Elapsed = default)
{
    public DateTime TimeLocal { get; init; } = DateTime.Now;
}

/// <summary>An HTTP request of a quick action, as data (built by <see cref="QuickRequests"/>, tested without a device).</summary>
public sealed record QuickHttpRequest(string Method, string Path, IReadOnlyList<KeyValuePair<string, string>> Headers, string? Body = null, string? ContentType = null)
{
    public QuickHttpRequest(string method, string path) : this(method, path, []) { }

    public string? Header(string name) => Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The target URL: a path is resolved against the device's base address; a full URL must stay on that host.</summary>
    public Uri ResolveUrl(Uri deviceBase)
    {
        if (Uri.TryCreate(Path, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            if (!string.Equals(abs.IdnHost, deviceBase.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new QuickCommandException(L.T("A quick command can only call its own device ({0}).", deviceBase.Host));
            return abs;
        }
        if (!Path.StartsWith('/')) throw new QuickCommandException(L.T("The path must start with / (for example /api/status)."));
        return new Uri(new Uri(deviceBase.GetLeftPart(UriPartial.Authority) + "/"), Path);
    }

    public HttpRequestMessage ToHttpRequest(Uri deviceBase)
    {
        var msg = new HttpRequestMessage(new HttpMethod(Method), ResolveUrl(deviceBase));
        foreach (var (k, v) in Headers)
        {
            if (string.Equals(k, "Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            if (!msg.Headers.TryAddWithoutValidation(k, v)) throw new QuickCommandException(L.T("The header {0} cannot be sent.", k));
        }
        if (Body is not null && Method is not ("GET" or "HEAD"))
            msg.Content = new StringContent(Body, Encoding.UTF8, MediaTypeHeaderValue.Parse(string.IsNullOrWhiteSpace(ContentType) ? "application/json" : ContentType).MediaType ?? "application/json");
        return msg;
    }

    /// <summary>"POST /api/services/homeassistant/restart" with secret query values (auth=, password=, token=) hidden, for logs.</summary>
    public string Display => $"{Method} {QuickRequests.Redact(Path)}";
}

public sealed class QuickCommandException(string message) : Exception(message);

/// <summary>Built-in quick actions per kind of device. Only documented local APIs are used.</summary>
public static class QuickPresets
{
    public const string Ping = "ping", WebPort = "webport", Wake = "wol", OpenWeb = "openweb";
    public const string HaStatus = "ha.status", HaRestart = "ha.restart", HaReloadAutomations = "ha.reload-automations";
    public const string PiHoleStatus = "pihole.status", PiHoleDisable = "pihole.disable", PiHoleDisable5 = "pihole.disable5", PiHoleEnable = "pihole.enable";
    public const string PrinterStatus = "printer.status", PrinterCancelMine = "printer.cancel-mine", PrinterTestPage = "printer.testpage";
    public const string ProxmoxStatus = "proxmox.status";
    public const string ShellyStatus = "shelly.status", ShellyToggle = "shelly.toggle", ShellyReboot = "shelly.reboot";
    public const string TasmotaStatus = "tasmota.status", TasmotaToggle = "tasmota.toggle", TasmotaRestart = "tasmota.restart";
    public const string EspHomeStatus = "esphome.status", EspHomeToggle = "esphome.toggle", EspHomeRestart = "esphome.restart";

    /// <summary>The device's own actions first, then the generic network ones.</summary>
    public static IReadOnlyList<QuickAction> For(NetworkDeviceProfile d)
    {
        var list = new List<QuickAction>();
        if (d.IsHomeAssistant)
        {
            list.Add(new(HaStatus, L.T("Status"), QuickActionKind.DeviceApi, NeedsToken: true));
            list.Add(new(HaReloadAutomations, L.T("Reload automations"), QuickActionKind.DeviceApi, Destructive: true, NeedsToken: true,
                ConfirmText: L.T("Reload the automations of {0}? Running automations restart.", d.DisplayTitle)));
            list.Add(new(HaRestart, L.T("Restart Home Assistant"), QuickActionKind.DeviceApi, Destructive: true, NeedsToken: true,
                ConfirmText: L.T("Restart {0}? Home Assistant is unavailable for a minute or two.", d.DisplayTitle)));
        }
        else if (d.IsPiHole)
        {
            list.Add(new(PiHoleStatus, L.T("Status and today's numbers"), QuickActionKind.DeviceApi));
            list.Add(new(PiHoleDisable5, L.T("Pause blocking for 5 minutes"), QuickActionKind.DeviceApi, Destructive: true, NeedsToken: true,
                ConfirmText: L.T("Pause ad blocking on {0} for 5 minutes? Ads and trackers are not blocked meanwhile.", d.DisplayTitle)));
            list.Add(new(PiHoleDisable, L.T("Disable blocking"), QuickActionKind.DeviceApi, Destructive: true, NeedsToken: true,
                ConfirmText: L.T("Disable ad blocking on {0} until you enable it again?", d.DisplayTitle)));
            list.Add(new(PiHoleEnable, L.T("Enable blocking"), QuickActionKind.DeviceApi, NeedsToken: true));
        }
        else if (d.Category == DeviceCategory.Printer)
        {
            list.Add(new(PrinterStatus, L.T("Printer status"), QuickActionKind.Printer));
            list.Add(new(PrinterTestPage, L.T("Print a test page"), QuickActionKind.Printer));
            list.Add(new(PrinterCancelMine, L.T("Cancel all my print jobs"), QuickActionKind.Printer, Destructive: true,
                ConfirmText: L.T("Cancel every unfinished print job sent from this PC to {0}?", d.DisplayTitle)));
        }
        else if (d.IsProxmox)
        {
            list.Add(new(ProxmoxStatus, L.T("Node status"), QuickActionKind.DeviceApi, NeedsToken: true));
        }
        else if (d.IsShelly)
        {
            list.Add(new(ShellyStatus, L.T("Status"), QuickActionKind.DeviceApi));
            list.Add(new(ShellyToggle, L.T("Toggle the relay"), QuickActionKind.DeviceApi, Destructive: true,
                ConfirmText: L.T("Switch the relay of {0}? Whatever it powers turns on or off.", d.DisplayTitle)));
            list.Add(new(ShellyReboot, L.T("Reboot"), QuickActionKind.DeviceApi, Destructive: true, ConfirmText: L.T("Reboot {0}?", d.DisplayTitle)));
        }
        else if (d.IsTasmota)
        {
            list.Add(new(TasmotaStatus, L.T("Status"), QuickActionKind.DeviceApi));
            list.Add(new(TasmotaToggle, L.T("Toggle the relay"), QuickActionKind.DeviceApi, Destructive: true,
                ConfirmText: L.T("Switch the relay of {0}? Whatever it powers turns on or off.", d.DisplayTitle)));
            list.Add(new(TasmotaRestart, L.T("Restart"), QuickActionKind.DeviceApi, Destructive: true, ConfirmText: L.T("Restart {0}?", d.DisplayTitle)));
        }
        else if (d.IsEspHome)
        {
            list.Add(new(EspHomeStatus, L.T("Switch state"), QuickActionKind.DeviceApi));
            list.Add(new(EspHomeToggle, L.T("Toggle the switch"), QuickActionKind.DeviceApi, Destructive: true,
                ConfirmText: L.T("Switch {0} of {1}? Whatever it powers turns on or off.", d.EffectiveSwitchId, d.DisplayTitle)));
            list.Add(new(EspHomeRestart, L.T("Restart (restart button)"), QuickActionKind.DeviceApi, Destructive: true, ConfirmText: L.T("Restart {0}?", d.DisplayTitle)));
        }

        list.Add(new(Ping, L.T("Ping"), QuickActionKind.Ping));
        list.Add(new(WebPort, L.T("Check web port"), QuickActionKind.WebPort));
        if (d.CanWake) list.Add(new(Wake, "Wake-on-LAN", QuickActionKind.WakeOnLan));
        list.Add(new(OpenWeb, L.T("Open web UI"), QuickActionKind.OpenWeb));
        return list;
    }

    /// <summary>The confirmation question for a custom command (or null when it runs without asking).</summary>
    public static string? ConfirmTextFor(CustomQuickCommand c, NetworkDeviceProfile d) =>
        c.RequiresConfirmation ? L.T("Run \"{0}\" on {1}?", c.Name, d.DisplayTitle) : null;
}

/// <summary>Request builders for the built-in actions (pure: tested without devices).</summary>
public static partial class QuickRequests
{
    private static KeyValuePair<string, string> H(string k, string v) => new(k, v);

    // ---- Home Assistant (REST API, long-lived access token) ----
    public static QuickHttpRequest HaApiRoot(string token) => new("GET", "/api/", [H("Authorization", "Bearer " + token)]);
    public static QuickHttpRequest HaConfig(string token) => new("GET", "/api/config", [H("Authorization", "Bearer " + token)]);
    public static QuickHttpRequest HaRestart(string token) => new("POST", "/api/services/homeassistant/restart", [H("Authorization", "Bearer " + token)], "{}", "application/json");
    public static QuickHttpRequest HaReloadAutomations(string token) => new("POST", "/api/services/automation/reload", [H("Authorization", "Bearer " + token)], "{}", "application/json");

    // ---- Pi-hole v6 (REST API, session from the web password or an app password) ----
    public static QuickHttpRequest PiHoleV6Auth(string password) =>
        new("POST", "/api/auth", [], new JsonObject { ["password"] = password }.ToJsonString(), "application/json");
    public static QuickHttpRequest PiHoleV6Summary(string? sid) => new("GET", "/api/stats/summary", Sid(sid));
    public static QuickHttpRequest PiHoleV6BlockingStatus(string? sid) => new("GET", "/api/dns/blocking", Sid(sid));
    /// <summary>Blocking on / off; <paramref name="seconds"/> re-enables after that many seconds (off only).</summary>
    public static QuickHttpRequest PiHoleV6SetBlocking(string? sid, bool enabled, int? seconds = null) =>
        new("POST", "/api/dns/blocking", Sid(sid), new JsonObject { ["blocking"] = enabled, ["timer"] = enabled || seconds is null ? null : seconds }.ToJsonString(), "application/json");
    public static QuickHttpRequest PiHoleV6Logout(string sid) => new("DELETE", "/api/auth", Sid(sid));
    private static IReadOnlyList<KeyValuePair<string, string>> Sid(string? sid) => string.IsNullOrEmpty(sid) ? [] : [H("X-FTL-SID", sid)];

    // ---- Pi-hole v5 (/admin/api.php, API token from Settings > API) ----
    public static QuickHttpRequest PiHoleV5Summary(string? token) => new("GET", "/admin/api.php?summaryRaw" + Auth(token));
    public static QuickHttpRequest PiHoleV5Disable(string token, int? seconds) =>
        new("GET", "/admin/api.php?disable" + (seconds is { } s ? "=" + s.ToString(CultureInfo.InvariantCulture) : "") + Auth(token));
    public static QuickHttpRequest PiHoleV5Enable(string token) => new("GET", "/admin/api.php?enable" + Auth(token));
    private static string Auth(string? token) => string.IsNullOrEmpty(token) ? "" : "&auth=" + Uri.EscapeDataString(token);

    // ---- Proxmox VE (API token: user@realm!tokenid=secret) ----
    [GeneratedRegex(@"^[^\s@!=]+@[^\s@!=]+![A-Za-z0-9_\-\.]+=[^\s]+$")] private static partial Regex ProxmoxTokenPattern();
    public static bool IsProxmoxToken(string? token) => token is not null && ProxmoxTokenPattern().IsMatch(token.Trim());
    public static QuickHttpRequest ProxmoxNodes(string token)
    {
        if (!IsProxmoxToken(token)) throw new QuickCommandException(L.T("A Proxmox API token looks like user@pam!name=secret."));
        return new("GET", "/api2/json/nodes", [H("Authorization", "PVEAPIToken=" + token.Trim())]);
    }

    // ---- Shelly (Gen 1 HTTP API, Gen 2+ RPC over HTTP) ----
    public static QuickHttpRequest ShellyInfo() => new("GET", "/shelly");
    public static QuickHttpRequest ShellyStatus(int gen) => new("GET", gen >= 2 ? "/rpc/Shelly.GetStatus" : "/status");
    public static QuickHttpRequest ShellyToggle(int gen, int channel = 0) =>
        new("GET", gen >= 2 ? $"/rpc/Switch.Toggle?id={channel}" : $"/relay/{channel}?turn=toggle");
    public static QuickHttpRequest ShellyReboot(int gen) => new("GET", gen >= 2 ? "/rpc/Shelly.Reboot" : "/reboot");

    // ---- Tasmota (/cm?cmnd=…) ----
    public static QuickHttpRequest TasmotaCommand(string command) => new("GET", "/cm?cmnd=" + Uri.EscapeDataString(command));
    public static QuickHttpRequest TasmotaStatus() => TasmotaCommand("Status 0");
    public static QuickHttpRequest TasmotaToggle(string? relay = null) => TasmotaCommand($"Power{(int.TryParse(relay, out var n) && n > 1 ? n.ToString(CultureInfo.InvariantCulture) : "")} Toggle");
    public static QuickHttpRequest TasmotaRestart() => TasmotaCommand("Restart 1");

    // ---- ESPHome (web_server REST API) ----
    [GeneratedRegex("^[a-z0-9_]{1,64}$")] private static partial Regex EspIdPattern();
    private static string EspId(string id) => EspIdPattern().IsMatch(id) ? id : throw new QuickCommandException(L.T("An ESPHome id uses lower-case letters, digits and _ (for example relay)."));
    public static QuickHttpRequest EspHomeSwitchState(string id) => new("GET", $"/switch/{EspId(id)}");
    public static QuickHttpRequest EspHomeToggle(string id) => new("POST", $"/switch/{EspId(id)}/toggle", [], "", "text/plain");
    public static QuickHttpRequest EspHomeRestart() => new("POST", "/button/restart/press", [], "", "text/plain");

    // ---- Custom ----
    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,64}$")] private static partial Regex HeaderName();
    public static readonly IReadOnlyList<string> Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"];

    /// <summary>A custom command's request (secret headers decrypted); throws <see cref="QuickCommandException"/> on bad input.</summary>
    public static QuickHttpRequest Custom(CustomQuickCommand c)
    {
        var method = (c.Method ?? "GET").Trim().ToUpperInvariant();
        if (!Methods.Contains(method)) throw new QuickCommandException(L.T("Unsupported HTTP method {0}.", method));
        var path = (c.Path ?? "").Trim();
        if (path.Length == 0) path = "/";
        if (path.Any(char.IsControl)) throw new QuickCommandException(L.T("The path contains invalid characters."));
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var h in c.Headers.Where(h => !string.IsNullOrWhiteSpace(h.Name)))
        {
            var name = h.Name.Trim();
            var value = h.GetValue();
            if (!HeaderName().IsMatch(name) || value.Any(ch => ch is '\r' or '\n')) throw new QuickCommandException(L.T("The header {0} is not valid.", name));
            headers.Add(H(name, value));
        }
        var hasBody = method is not ("GET" or "HEAD") && !string.IsNullOrEmpty(c.Body);
        return new QuickHttpRequest(method, path, headers, hasBody ? c.Body : null, hasBody ? c.ContentType : null);
    }

    [GeneratedRegex(@"(?i)([?&](?:auth|token|password|pass|pwd|api_key|apikey|key|sid)=)[^&#]*")] private static partial Regex SecretQuery();
    /// <summary>Hides secret query values: "/admin/api.php?enable&amp;auth=abc" → "…&amp;auth=***".</summary>
    public static string Redact(string path) => SecretQuery().Replace(path, "$1***");
}

/// <summary>
/// Runs the network and device-API quick actions (ping, web port, Wake-on-LAN, Home Assistant, Pi-hole, Proxmox,
/// Shelly, Tasmota, ESPHome) and custom HTTP commands. HTTPS to the device accepts its normal certificate or exactly
/// the certificate the user pinned for that device; redirects are not followed.
/// </summary>
public sealed class QuickCommandRunner(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
{
    private const int MaxDetail = 4000;

    private HttpClient CreateClient(NetworkDeviceProfile device)
    {
        var pins = device.PinnedCertificates.ToList();
        var h = handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (cert is null || request.RequestUri is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
                return Uri.TryCreate(device.Url, UriKind.Absolute, out var home)
                       && CertificatePinning.Decide(home, request.RequestUri, CertificateProblem.UntrustedIssuer, CertificatePinning.Sha256(cert.RawData), pins) == PinDecision.AllowPinned;
            },
        };
        return new HttpClient(h, disposeHandler: handler is null) { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
    }

    private static Uri BaseOf(NetworkDeviceProfile d) =>
        Uri.TryCreate(d.Url, UriKind.Absolute, out var u) ? u : throw new QuickCommandException(L.T("This device has no valid address."));

    private sealed record Answer(int Status, string Body, string? ReasonPhrase);

    private static async Task<Answer> SendAsync(HttpClient http, Uri baseUri, QuickHttpRequest req, CancellationToken ct)
    {
        using var msg = req.ToHttpRequest(baseUri);
        try
        {
            using var res = await http.SendAsync(msg, ct).ConfigureAwait(false);
            var body = req.Method == "HEAD" ? "" : await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new Answer((int)res.StatusCode, body, res.ReasonPhrase);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new QuickCommandException(L.T("The device did not answer in time."));
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new QuickCommandException(L.T("The device's certificate is not trusted. Open its Web UI once and trust the certificate."));
        }
        catch (HttpRequestException ex)
        {
            throw new QuickCommandException(L.T("Could not reach the device: {0}", ex.Message));
        }
    }

    private static bool Ok(Answer a) => a.Status is >= 200 and < 300;

    /// <summary>Runs a built-in device-API action (<see cref="QuickActionKind.DeviceApi"/>).</summary>
    public async Task<QuickResult> RunPresetAsync(NetworkDeviceProfile device, QuickAction action, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var r = await RunPresetCoreAsync(device, action, ct).ConfigureAwait(false);
            return r with { Elapsed = sw.Elapsed };
        }
        catch (QuickCommandException ex)
        {
            return new QuickResult(false, action.Title, ex.Message, Elapsed: sw.Elapsed);
        }
    }

    private async Task<QuickResult> RunPresetCoreAsync(NetworkDeviceProfile d, QuickAction action, CancellationToken ct)
    {
        using var http = CreateClient(d);
        var b = BaseOf(d);
        var token = d.GetToken() ?? "";
        if (action.NeedsToken && token.Length == 0 && action.Id is not (QuickPresets.PiHoleDisable or QuickPresets.PiHoleDisable5 or QuickPresets.PiHoleEnable))
            throw new QuickCommandException(TokenHint(d));

        switch (action.Id)
        {
            case QuickPresets.HaStatus:
            {
                var root = await SendAsync(http, b, QuickRequests.HaApiRoot(token), ct).ConfigureAwait(false);
                if (root.Status == 401) throw new QuickCommandException(L.T("Home Assistant refused the access token."));
                var config = await SendAsync(http, b, QuickRequests.HaConfig(token), ct).ConfigureAwait(false);
                if (!Ok(config)) return Http(action, config);
                var c = HaApi.ParseConfig(config.Body);
                return new QuickResult(true, action.Title, L.T("Home Assistant {0} is running ({1}).", c.Version ?? "?", c.LocationName ?? d.DisplayTitle), Pretty(config.Body), config.Status);
            }
            case QuickPresets.HaRestart:
            case QuickPresets.HaReloadAutomations:
            {
                var req = action.Id == QuickPresets.HaRestart ? QuickRequests.HaRestart(token) : QuickRequests.HaReloadAutomations(token);
                var a = await SendAsync(http, b, req, ct).ConfigureAwait(false);
                if (a.Status == 401) throw new QuickCommandException(L.T("Home Assistant refused the access token."));
                return Ok(a)
                    ? new QuickResult(true, action.Title, action.Id == QuickPresets.HaRestart ? L.T("Home Assistant is restarting.") : L.T("Automations reloaded."), Trim(a.Body), a.Status)
                    : Http(action, a);
            }
            case QuickPresets.PiHoleStatus:
            case QuickPresets.PiHoleDisable:
            case QuickPresets.PiHoleDisable5:
            case QuickPresets.PiHoleEnable:
                return await PiHoleAsync(http, b, d, action, token, ct).ConfigureAwait(false);
            case QuickPresets.ProxmoxStatus:
            {
                var a = await SendAsync(http, b, QuickRequests.ProxmoxNodes(token), ct).ConfigureAwait(false);
                if (a.Status == 401) throw new QuickCommandException(L.T("Proxmox refused the API token."));
                return Ok(a) ? new QuickResult(true, action.Title, SummarizeProxmox(a.Body), Pretty(a.Body), a.Status) : Http(action, a);
            }
            case QuickPresets.ShellyStatus:
            case QuickPresets.ShellyToggle:
            case QuickPresets.ShellyReboot:
            {
                var gen = await ShellyGenAsync(http, b, ct).ConfigureAwait(false);
                var channel = int.TryParse(d.SwitchId, out var ch) && ch >= 0 ? ch : 0;
                var req = action.Id switch
                {
                    QuickPresets.ShellyToggle => QuickRequests.ShellyToggle(gen, channel),
                    QuickPresets.ShellyReboot => QuickRequests.ShellyReboot(gen),
                    _ => QuickRequests.ShellyStatus(gen),
                };
                var a = await SendAsync(http, b, req, ct).ConfigureAwait(false);
                if (!Ok(a)) return Http(action, a);
                var summary = action.Id switch
                {
                    QuickPresets.ShellyReboot => L.T("The device is rebooting."),
                    QuickPresets.ShellyToggle => SummarizeShellyToggle(a.Body),
                    _ => SummarizeShelly(a.Body, gen, channel),
                };
                return new QuickResult(true, action.Title, summary, Pretty(a.Body), a.Status);
            }
            case QuickPresets.TasmotaStatus:
            case QuickPresets.TasmotaToggle:
            case QuickPresets.TasmotaRestart:
            {
                var req = action.Id switch
                {
                    QuickPresets.TasmotaToggle => QuickRequests.TasmotaToggle(d.SwitchId),
                    QuickPresets.TasmotaRestart => QuickRequests.TasmotaRestart(),
                    _ => QuickRequests.TasmotaStatus(),
                };
                var a = await SendAsync(http, b, req, ct).ConfigureAwait(false);
                if (a.Status == 401) throw new QuickCommandException(L.T("Tasmota asks for a web password: add a custom command with user and password instead."));
                if (!Ok(a)) return Http(action, a);
                var summary = action.Id switch
                {
                    QuickPresets.TasmotaRestart => L.T("The device is restarting."),
                    QuickPresets.TasmotaToggle => SummarizeTasmotaPower(a.Body),
                    _ => SummarizeTasmota(a.Body),
                };
                return new QuickResult(true, action.Title, summary, Pretty(a.Body), a.Status);
            }
            case QuickPresets.EspHomeStatus:
            case QuickPresets.EspHomeToggle:
            case QuickPresets.EspHomeRestart:
            {
                var id = d.EffectiveSwitchId;
                var req = action.Id switch
                {
                    QuickPresets.EspHomeToggle => QuickRequests.EspHomeToggle(id),
                    QuickPresets.EspHomeRestart => QuickRequests.EspHomeRestart(),
                    _ => QuickRequests.EspHomeSwitchState(id),
                };
                var a = await SendAsync(http, b, req, ct).ConfigureAwait(false);
                if (a.Status == 404)
                    throw new QuickCommandException(action.Id == QuickPresets.EspHomeRestart
                        ? L.T("This ESPHome device has no restart button (add \"button: - platform: restart\" to its configuration).")
                        : L.T("This ESPHome device has no switch with the id {0}. Set the switch id in Edit device.", id));
                if (!Ok(a)) return Http(action, a);
                var summary = action.Id switch
                {
                    QuickPresets.EspHomeRestart => L.T("The device is restarting."),
                    QuickPresets.EspHomeToggle => L.T("Switch {0} toggled.", id),
                    _ => SummarizeEspHome(a.Body, id),
                };
                return new QuickResult(true, action.Title, summary, Pretty(a.Body), a.Status);
            }
            default:
                throw new QuickCommandException(L.T("Unknown action."));
        }
    }

    private static string TokenHint(NetworkDeviceProfile d) =>
        d.IsHomeAssistant ? L.T("Add a Home Assistant access token first (Edit device > API token).")
        : d.IsProxmox ? L.T("Add a Proxmox API token first (Edit device > API token), for example user@pam!homerms=secret.")
        : d.IsPiHole ? L.T("Add the Pi-hole app password (v6) or API token (v5) first (Edit device > API token).")
        : L.T("Add an API token first (Edit device > API token).");

    private async Task<QuickResult> PiHoleAsync(HttpClient http, Uri b, NetworkDeviceProfile d, QuickAction action, string token, CancellationToken ct)
    {
        // v6: a session from /api/auth (not needed when no password is set); v5 answers 404 there.
        var auth = await SendAsync(http, b, token.Length > 0 ? QuickRequests.PiHoleV6Auth(token) : QuickRequests.PiHoleV6BlockingStatus(null), ct).ConfigureAwait(false);
        if (auth.Status == 404 || (auth.Status is >= 300 and < 400))
            return await PiHoleV5Async(http, b, action, token, ct).ConfigureAwait(false);
        string? sid = null;
        if (token.Length > 0)
        {
            if (auth.Status == 401) throw new QuickCommandException(L.T("Pi-hole refused the password. Use an app password from Settings > Web interface / API."));
            if (!Ok(auth)) return Http(action, auth);
            sid = (JsonNode.Parse(auth.Body)?["session"]?["sid"])?.GetValue<string>();
        }
        else if (auth.Status == 401)
        {
            throw new QuickCommandException(TokenHint(d));
        }
        try
        {
            switch (action.Id)
            {
                case QuickPresets.PiHoleStatus:
                {
                    var s = await SendAsync(http, b, QuickRequests.PiHoleV6Summary(sid), ct).ConfigureAwait(false);
                    var bl = await SendAsync(http, b, QuickRequests.PiHoleV6BlockingStatus(sid), ct).ConfigureAwait(false);
                    if (!Ok(s)) return Http(action, s);
                    return new QuickResult(true, action.Title, SummarizePiHoleV6(s.Body, Ok(bl) ? bl.Body : null), Pretty(s.Body), s.Status);
                }
                default:
                {
                    var enable = action.Id == QuickPresets.PiHoleEnable;
                    var a = await SendAsync(http, b, QuickRequests.PiHoleV6SetBlocking(sid, enable, action.Id == QuickPresets.PiHoleDisable5 ? 300 : null), ct).ConfigureAwait(false);
                    if (!Ok(a)) return Http(action, a);
                    return new QuickResult(true, action.Title,
                        enable ? L.T("Blocking is enabled.") : action.Id == QuickPresets.PiHoleDisable5 ? L.T("Blocking is paused for 5 minutes.") : L.T("Blocking is disabled."),
                        Pretty(a.Body), a.Status);
                }
            }
        }
        finally
        {
            if (sid is not null)
                try { await SendAsync(http, b, QuickRequests.PiHoleV6Logout(sid), CancellationToken.None).ConfigureAwait(false); } catch { /* the session expires anyway */ }
        }
    }

    private static async Task<QuickResult> PiHoleV5Async(HttpClient http, Uri b, QuickAction action, string token, CancellationToken ct)
    {
        var req = action.Id switch
        {
            QuickPresets.PiHoleEnable => QuickRequests.PiHoleV5Enable(token),
            QuickPresets.PiHoleDisable => QuickRequests.PiHoleV5Disable(token, null),
            QuickPresets.PiHoleDisable5 => QuickRequests.PiHoleV5Disable(token, 300),
            _ => QuickRequests.PiHoleV5Summary(token),
        };
        if (action.Id != QuickPresets.PiHoleStatus && token.Length == 0)
            throw new QuickCommandException(L.T("Add the Pi-hole app password (v6) or API token (v5) first (Edit device > API token)."));
        var a = await SendAsync(http, b, req, ct).ConfigureAwait(false);
        if (!Ok(a)) return Http(action, a);
        var text = a.Body.Trim();
        if (text is "[]" or "") throw new QuickCommandException(L.T("Pi-hole refused the API token."));
        var summary = action.Id switch
        {
            QuickPresets.PiHoleEnable => L.T("Blocking is enabled."),
            QuickPresets.PiHoleDisable => L.T("Blocking is disabled."),
            QuickPresets.PiHoleDisable5 => L.T("Blocking is paused for 5 minutes."),
            _ => SummarizePiHoleV5(text),
        };
        return new QuickResult(true, action.Title, summary, Pretty(text), a.Status);
    }

    private static async Task<int> ShellyGenAsync(HttpClient http, Uri b, CancellationToken ct)
    {
        var a = await SendAsync(http, b, QuickRequests.ShellyInfo(), ct).ConfigureAwait(false);
        if (!Ok(a)) return 1;
        try { return JsonNode.Parse(a.Body)?["gen"]?.GetValue<int>() ?? 1; } catch { return 1; }
    }

    /// <summary>Runs a custom HTTP command.</summary>
    public async Task<QuickResult> RunCustomHttpAsync(NetworkDeviceProfile device, CustomQuickCommand command, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var req = QuickRequests.Custom(command);
            using var http = CreateClient(device);
            var a = await SendAsync(http, BaseOf(device), req, ct).ConfigureAwait(false);
            return new QuickResult(Ok(a), command.Name, $"HTTP {a.Status} {a.ReasonPhrase}".Trim(), Pretty(a.Body), a.Status, sw.Elapsed);
        }
        catch (QuickCommandException ex)
        {
            return new QuickResult(false, command.Name, ex.Message, Elapsed: sw.Elapsed);
        }
    }

    // ---------------- Network actions ----------------

    public static async Task<QuickResult> PingAsync(string host, string title, int count = 4, CancellationToken ct = default)
    {
        var times = new List<long>();
        var lines = new StringBuilder();
        using var ping = new Ping();
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = await ping.SendPingAsync(host, 1500).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    times.Add(reply.RoundtripTime);
                    lines.AppendLine(L.T("Reply from {0}: {1} ms", reply.Address, reply.RoundtripTime));
                }
                else lines.AppendLine(L.T("No reply ({0})", reply.Status));
            }
            catch (PingException ex)
            {
                lines.AppendLine(ex.InnerException?.Message ?? ex.Message);
            }
            if (i + 1 < count) await Task.Delay(400, ct).ConfigureAwait(false);
        }
        var ok = times.Count > 0;
        var summary = ok
            ? L.T("{0} of {1} replies, average {2} ms", times.Count, count, Math.Round(times.Average()).ToString(CultureInfo.InvariantCulture))
            : L.T("No reply. The device may be off, or it does not answer ping.");
        return new QuickResult(ok, title, summary, lines.ToString().TrimEnd());
    }

    /// <summary>TCP connect to the device's web port, then one HEAD (GET when HEAD is refused) of its page.</summary>
    public async Task<QuickResult> WebPortAsync(NetworkDeviceProfile d, string title, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var b = BaseOf(d);
        var open = await NetworkDeviceDiscovery.PortOpenAsync(b.Host.Trim('[', ']'), b.Port, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        if (!open) return new QuickResult(false, title, L.T("Port {0} is closed or the device is off.", b.Port), Elapsed: sw.Elapsed);
        try
        {
            using var http = CreateClient(d);
            var a = await SendAsync(http, b, new QuickHttpRequest("HEAD", b.PathAndQuery), ct).ConfigureAwait(false);
            if (a.Status is 405 or 501) a = await SendAsync(http, b, new QuickHttpRequest("GET", b.PathAndQuery), ct).ConfigureAwait(false);
            return new QuickResult(a.Status < 500, title, L.T("Port {0} is open · HTTP {1} {2} · {3} ms", b.Port, a.Status, a.ReasonPhrase ?? "", sw.ElapsedMilliseconds),
                "", a.Status, sw.Elapsed);
        }
        catch (QuickCommandException ex)
        {
            return new QuickResult(false, title, L.T("Port {0} is open, but the web page did not answer: {1}", b.Port, ex.Message), Elapsed: sw.Elapsed);
        }
    }

    // ---------------- Summaries ----------------

    private static QuickResult Http(QuickAction action, Answer a) =>
        new(false, action.Title, a.Status is 401 or 403 ? L.T("The device refused the request (HTTP {0}). Check the token.", a.Status) : L.T("The device answered HTTP {0}.", a.Status), Trim(a.Body), a.Status);

    public static string Trim(string? body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var t = body.Trim();
        return t.Length <= MaxDetail ? t : t[..MaxDetail] + "\n…";
    }

    /// <summary>JSON indented (and trimmed); other text trimmed.</summary>
    public static string Pretty(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            var node = JsonNode.Parse(body);
            if (node is not null) return Trim(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        catch (JsonException) { }
        return Trim(body);
    }

    private static JsonNode? Parse(string body)
    {
        try { return JsonNode.Parse(body); } catch (JsonException) { return null; }
    }

    private static string N(double? v, string format = "N0") => v is { } x ? x.ToString(format, CultureInfo.CurrentCulture) : "?";
    private static double? D(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }

    public static string SummarizePiHoleV6(string summaryJson, string? blockingJson)
    {
        var s = Parse(summaryJson);
        var q = s?["queries"];
        var blocking = blockingJson is null ? null : Parse(blockingJson)?["blocking"]?.ToString();
        var parts = new List<string>();
        if (blocking is not null) parts.Add(blocking == "enabled" ? L.T("Blocking enabled") : blocking == "disabled" ? L.T("Blocking disabled") : L.T("Blocking: {0}", blocking));
        parts.Add(L.T("{0} queries today", N(D(q?["total"]))));
        parts.Add(L.T("{0} blocked ({1}%)", N(D(q?["blocked"])), N(D(q?["percent_blocked"]), "0.0")));
        if (D(s?["gravity"]?["domains_being_blocked"]) is { } g) parts.Add(L.T("{0} domains on the block list", N(g)));
        return string.Join(" · ", parts);
    }

    public static string SummarizePiHoleV5(string json)
    {
        var s = Parse(json);
        var status = s?["status"]?.ToString();
        return string.Join(" · ", new[]
        {
            status == "enabled" ? L.T("Blocking enabled") : status == "disabled" ? L.T("Blocking disabled") : "",
            L.T("{0} queries today", N(D(s?["dns_queries_today"]))),
            L.T("{0} blocked ({1}%)", N(D(s?["ads_blocked_today"])), N(D(s?["ads_percentage_today"]), "0.0")),
            D(s?["domains_being_blocked"]) is { } g ? L.T("{0} domains on the block list", N(g)) : "",
        }.Where(p => p.Length > 0));
    }

    public static string SummarizeProxmox(string json)
    {
        if (Parse(json)?["data"] is not JsonArray nodes || nodes.Count == 0) return L.T("No nodes in the answer.");
        return string.Join("\n", nodes.OfType<JsonObject>().Select(n =>
        {
            var name = n["node"]?.ToString() ?? "?";
            var status = n["status"]?.ToString() ?? "?";
            var cpu = D(n["cpu"]) is { } c ? (c * 100).ToString("0", CultureInfo.CurrentCulture) + "%" : "?";
            var mem = D(n["mem"]) is { } m && D(n["maxmem"]) is { } mm && mm > 0 ? $"{m / 1073741824:0.0}/{mm / 1073741824:0.0} GB" : "?";
            var up = D(n["uptime"]) is { } u ? TimeSpan.FromSeconds(u) : (TimeSpan?)null;
            return L.T("{0}: {1} · CPU {2} · memory {3} · up {4}", name, status, cpu, mem, up is { } t ? $"{(int)t.TotalDays}d {t.Hours}h" : "?");
        }));
    }

    public static string SummarizeShelly(string json, int gen, int channel)
    {
        var s = Parse(json);
        bool? on;
        double? power;
        if (gen >= 2)
        {
            var sw = s?[$"switch:{channel}"];
            on = sw?["output"] is JsonValue o && o.TryGetValue<bool>(out var b) ? b : (bool?)null;
            power = D(sw?["apower"]);
        }
        else
        {
            var relay = (s?["relays"] as JsonArray)?.ElementAtOrDefault(channel);
            on = relay?["ison"] is JsonValue o && o.TryGetValue<bool>(out var b) ? b : (bool?)null;
            power = D((s?["meters"] as JsonArray)?.ElementAtOrDefault(channel)?["power"]);
        }
        var parts = new List<string> { on is null ? L.T("Relay state unknown") : on.Value ? L.T("Relay is on") : L.T("Relay is off") };
        if (power is { } p) parts.Add($"{p:0.#} W");
        parts.Add(gen >= 2 ? L.T("Gen {0}", gen) : L.T("Gen {0}", 1));
        return string.Join(" · ", parts);
    }

    public static string SummarizeShellyToggle(string json)
    {
        var s = Parse(json);
        var on = s?["ison"] ?? s?["output"]; // Gen 1: the relay state; Gen 2: was_on
        if (s?["was_on"] is JsonValue was && was.TryGetValue<bool>(out var w)) return w ? L.T("Relay is off") : L.T("Relay is on");
        return on is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? L.T("Relay is on") : L.T("Relay is off")) : L.T("Relay switched.");
    }

    public static string SummarizeTasmota(string json)
    {
        var s = Parse(json);
        var name = s?["Status"]?["DeviceName"]?.ToString() ?? (s?["Status"]?["FriendlyName"] as JsonArray)?.FirstOrDefault()?.ToString();
        var power = s?["StatusSTS"]?["POWER"]?.ToString() ?? s?["StatusSTS"]?["POWER1"]?.ToString();
        var parts = new List<string>();
        if (name is not null) parts.Add(name);
        parts.Add(power == "ON" ? L.T("Relay is on") : power == "OFF" ? L.T("Relay is off") : L.T("Relay state unknown"));
        if (s?["StatusFWR"]?["Version"]?.ToString() is { } fw) parts.Add("Tasmota " + fw);
        if (s?["StatusPRM"]?["Uptime"]?.ToString() is { } up) parts.Add(L.T("up {0}", up));
        return string.Join(" · ", parts);
    }

    public static string SummarizeTasmotaPower(string json)
    {
        var s = Parse(json) as JsonObject;
        var power = s?.FirstOrDefault(kv => kv.Key.StartsWith("POWER", StringComparison.Ordinal)).Value?.ToString();
        return power == "ON" ? L.T("Relay is on") : power == "OFF" ? L.T("Relay is off") : L.T("Relay switched.");
    }

    public static string SummarizeEspHome(string json, string id)
    {
        var s = Parse(json);
        var state = s?["state"]?.ToString();
        return state is null ? L.T("Switch {0}: state unknown", id) : L.T("Switch {0} is {1}", id, state == "ON" ? L.T("on") : state == "OFF" ? L.T("off") : state);
    }
}
