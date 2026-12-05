using System.Net;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Roku TVs and players over the External Control Protocol (HTTP 8060). There is no pairing; the owner can turn
/// network control off on the Roku (answered with 403). Ported from universal-tv-remote (roku.js). Not yet tested
/// on a real Roku.
/// </summary>
public sealed partial class RokuDriver : TvDriverBase
{
    public static readonly IReadOnlyDictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["UP"] = "Up", ["DOWN"] = "Down", ["LEFT"] = "Left", ["RIGHT"] = "Right", ["ENTER"] = "Select", ["BACK"] = "Back", ["HOME"] = "Home",
        ["INFO"] = "Info", ["PLAY"] = "Play", ["PAUSE"] = "Play", ["REWIND"] = "Rev", ["FASTFORWARD"] = "Fwd",
    };

    /// <summary>Only Roku TVs have these; players pass them to the TV over HDMI-CEC or not at all.</summary>
    public static readonly IReadOnlyDictionary<string, string> TvKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["VOLUMEUP"] = "VolumeUp", ["VOLUMEDOWN"] = "VolumeDown", ["MUTE"] = "VolumeMute", ["CHANNELUP"] = "ChannelUp", ["CHANNELDOWN"] = "ChannelDown",
    };

    public static readonly IReadOnlyList<TvInput> TvInputs =
    [
        new("InputTuner", "TV"), new("InputHDMI1", "HDMI 1"), new("InputHDMI2", "HDMI 2"), new("InputHDMI3", "HDMI 3"),
        new("InputHDMI4", "HDMI 4"), new("InputAV1", "AV"),
    ];

    private readonly HttpClient _http;
    private TvInfo? _info;
    private bool _connected;

    public RokuDriver(string host, TvDriverOptions? options = null) : base(host, options)
    {
        _http = TvNet.CreateHttpClient(host);
    }

    public override TvBrand Brand => TvBrand.Roku;
    public bool IsTv { get; private set; }
    public override bool IsConnected => _connected && !IsClosed;
    private string Base => Options.BaseUrl ?? $"http://{TvNet.UrlHost(Host)}:8060";

    public override TvCapabilities Capabilities => IsTv
        ? TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.PowerOff
        : TvCapabilities.Apps | TvCapabilities.Text | TvCapabilities.TextDelete;

    public override IReadOnlyList<string> Buttons => IsTv ? [.. Keys.Keys, .. TvKeys.Keys] : [.. Keys.Keys];

    /// <summary>The ECP path for a key press (exposed for tests).</summary>
    public static string KeypressPath(string key) => $"/keypress/{key}";

    /// <summary>Text is typed one literal character at a time.</summary>
    public static IEnumerable<string> TextPaths(string text)
    {
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext()) yield return KeypressPath("Lit_" + Uri.EscapeDataString((string)e.Current));
    }

    public static string XmlDecode(string text) =>
        NumericEntity().Replace(text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'"),
            m => char.ConvertFromUtf32(int.Parse(m.Groups[1].Value))).Replace("&amp;", "&");

    public static string? XmlField(string xml, string name)
    {
        var m = Regex.Match(xml, $"<{Regex.Escape(name)}>([^<]*)</{Regex.Escape(name)}>");
        return m.Success ? XmlDecode(m.Groups[1].Value) : null;
    }

    public static IReadOnlyList<TvApp> ParseApps(string xml) =>
        [.. AppRegex().Matches(xml).Select(m => new TvApp(XmlDecode(m.Groups[1].Value), XmlDecode(m.Groups[2].Value)))];

    [GeneratedRegex(@"<app\b[^>]*\bid=""([^""]+)""[^>]*>([^<]*)</app>")] private static partial Regex AppRegex();
    [GeneratedRegex(@"<app\b[^>]*\bid=""([^""]+)""")] private static partial Regex ActiveAppRegex();
    [GeneratedRegex(@"&#(\d+);")] private static partial Regex NumericEntity();

    private async Task<string> RequestAsync(string path, HttpMethod? method = null, CancellationToken ct = default)
    {
        method ??= HttpMethod.Get;
        var res = await TvNet.SendAsync(_http, method, Base + path, method == HttpMethod.Post ? "" : null, "text/plain", ct: ct).ConfigureAwait(false);
        if (res.Status == (int)HttpStatusCode.Forbidden) throw new TvException(TvErrorCode.ControlDisabled, "Network control is turned off on this Roku");
        if (res.Status >= 300) throw new TvException(TvErrorCode.RequestFailed, $"The TV answered with status {res.Status}");
        return res.Body;
    }

    public override async Task<string?> ConnectAsync(TvConnectOptions? options = null, CancellationToken ct = default)
    {
        ResetClosed();
        string xml;
        try
        {
            xml = await RequestAsync("/query/device-info", ct: ct).ConfigureAwait(false);
        }
        catch (TvException ex) when (ex.Code == TvErrorCode.ControlDisabled)
        {
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new TvException(TvErrorCode.Unreachable, $"Cannot reach the TV at {Host}", ex);
        }
        IsTv = XmlField(xml, "is-tv") == "true";
        _info = new TvInfo(XmlField(xml, "model-name"), XmlField(xml, "vendor-name") ?? "Roku", XmlField(xml, "ethernet-mac"), XmlField(xml, "wifi-mac"));
        _connected = true;
        return null;
    }

    public override Task<TvInfo> GetInfoAsync(CancellationToken ct = default) => Task.FromResult(_info ?? new TvInfo(null, "Roku", null, null));

    public override void WatchState() => StartPolling(async ct =>
    {
        var xml = await RequestAsync("/query/active-app", ct: ct).ConfigureAwait(false);
        var m = ActiveAppRegex().Match(xml);
        RaiseState(new TvState(AppId: m.Success ? m.Groups[1].Value : null));
    });

    private Task PressAsync(string key, CancellationToken ct) => RequestAsync(KeypressPath(key), HttpMethod.Post, ct);

    public override Task SendButtonAsync(string button, CancellationToken ct = default)
    {
        var upper = (button ?? "").ToUpperInvariant();
        if (Keys.TryGetValue(upper, out var key) || (IsTv && TvKeys.TryGetValue(upper, out key))) return PressAsync(key, ct);
        throw new TvException(TvErrorCode.BadInput, $"Unknown button: {button}");
    }

    public override async Task InsertTextAsync(string text, CancellationToken ct = default)
    {
        foreach (var path in TextPaths(text)) await RequestAsync(path, HttpMethod.Post, ct).ConfigureAwait(false);
    }

    public override async Task DeleteCharactersAsync(int count, CancellationToken ct = default)
    {
        for (var i = 0; i < Math.Max(1, count); i++) await PressAsync("Backspace", ct).ConfigureAwait(false);
    }

    public override Task SendEnterAsync(CancellationToken ct = default) => PressAsync("Enter", ct);

    public override async Task<IReadOnlyList<TvApp>> ListAppsAsync(CancellationToken ct = default) =>
        ParseApps(await RequestAsync("/query/apps", ct: ct).ConfigureAwait(false));

    public override async Task<byte[]?> GetAppIconAsync(TvApp app, CancellationToken ct = default)
    {
        try
        {
            return (await TvNet.DownloadImageAsync(_http, $"{Base}/query/icon/{Uri.EscapeDataString(app.Id)}", ct).ConfigureAwait(false)).Data;
        }
        catch
        {
            return null;
        }
    }

    public override Task LaunchAppAsync(string id, CancellationToken ct = default) => RequestAsync($"/launch/{Uri.EscapeDataString(id)}", HttpMethod.Post, ct);

    public override Task<IReadOnlyList<TvInput>> ListInputsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TvInput>>(IsTv ? TvInputs : []);

    public override Task SwitchInputAsync(string id, CancellationToken ct = default)
    {
        if (!TvInputs.Any(i => i.Id == id)) throw new TvException(TvErrorCode.BadInput, $"Unknown input: {id}");
        return PressAsync(id, ct);
    }

    public override Task PowerOffAsync(CancellationToken ct = default) => PressAsync("PowerOff", ct);

    public override async ValueTask DisposeAsync()
    {
        _connected = false;
        _http.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
