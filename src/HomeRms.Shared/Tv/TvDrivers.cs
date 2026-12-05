using System.Text.Json.Nodes;

namespace HomeRms.Shared.Tv;

/// <summary>Creates drivers and finds out which platform answers at an address.</summary>
public static class TvDrivers
{
    public static ITvDriver Create(TvBrand brand, string host, string? credentials = null, TvDriverOptions? options = null) => brand switch
    {
        TvBrand.WebOs => new WebOsDriver(host, credentials, options),
        TvBrand.AndroidTv => new AndroidTvDriver(host, credentials, options),
        TvBrand.Samsung => new SamsungDriver(host, credentials, options),
        TvBrand.Roku => new RokuDriver(host, options),
        TvBrand.Sony => new SonyDriver(host, credentials, options),
        TvBrand.Vizio => new VizioDriver(host, credentials, options),
        _ => throw new TvException(TvErrorCode.BadInput, $"Unknown TV type: {brand}"),
    };

    /// <summary>
    /// Probe order, from the most certain answer to the least (the reference app's order): Roku, Samsung, LG, Vizio,
    /// Android TV, Sony. A Sony TV also answers as Android TV, which needs no setup on the TV, so Android TV comes first.
    /// </summary>
    public static readonly IReadOnlyList<TvBrand> ProbeOrder = [TvBrand.Roku, TvBrand.Samsung, TvBrand.WebOs, TvBrand.Vizio, TvBrand.AndroidTv, TvBrand.Sony];

    /// <summary>Per-brand probe overrides for tests (base URLs and ports of fakes).</summary>
    public sealed record ProbeOptions
    {
        public string? RokuBase { get; init; }
        public string? SamsungRestBase { get; init; }
        public int WebOsPort { get; init; } = 3001;
        public IReadOnlyList<string>? VizioBases { get; init; }
        public int AndroidRemotePort { get; init; } = AndroidTvDriver.DefaultRemotePort;
        public int AndroidPairingPort { get; init; } = AndroidTvDriver.DefaultPairingPort;
        public string? SonyBase { get; init; }
    }

    private static async Task<string> BodyAsync(string host, string url, HttpMethod? method = null, string? body = null, CancellationToken ct = default)
    {
        try
        {
            using var http = TvNet.CreateHttpClient(host, TimeSpan.FromMilliseconds(2500));
            return (await TvNet.SendAsync(http, method ?? HttpMethod.Get, url, body, ct: ct).ConfigureAwait(false)).Body;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Whether <paramref name="brand"/> answers at <paramref name="host"/> (read-only requests and port checks).</summary>
    public static async Task<bool> ProbeAsync(TvBrand brand, string host, ProbeOptions? o = null, CancellationToken ct = default)
    {
        o ??= new ProbeOptions();
        var h = TvNet.UrlHost(host);
        switch (brand)
        {
            case TvBrand.Roku:
                return (await BodyAsync(host, $"{o.RokuBase ?? $"http://{h}:8060"}/query/device-info", ct: ct).ConfigureAwait(false)).Contains("<device-info>");
            case TvBrand.Samsung:
                return (await BodyAsync(host, $"{o.SamsungRestBase ?? $"http://{h}:8001"}/api/v2/", ct: ct).ConfigureAwait(false)).Contains("samsung", StringComparison.OrdinalIgnoreCase);
            case TvBrand.WebOs:
                return await TvNet.PortOpenAsync(host, o.WebOsPort, ct: ct).ConfigureAwait(false);
            case TvBrand.Vizio:
                var bases = o.VizioBases ?? [$"https://{h}:7345", $"https://{h}:9000"];
                var bodies = await Task.WhenAll(bases.Select(b => BodyAsync(host, $"{b}/state/device/deviceinfo", ct: ct))).ConfigureAwait(false);
                return bodies.Any(b => b.Contains("\"status\"", StringComparison.OrdinalIgnoreCase));
            case TvBrand.AndroidTv:
                var open = await Task.WhenAll(TvNet.PortOpenAsync(host, o.AndroidRemotePort, ct: ct), TvNet.PortOpenAsync(host, o.AndroidPairingPort, ct: ct)).ConfigureAwait(false);
                return open[0] && open[1];
            case TvBrand.Sony:
                var rpc = new JsonObject { ["method"] = "getVersions", ["params"] = new JsonArray(), ["id"] = 1, ["version"] = "1.0" }.ToJsonString();
                return (await BodyAsync(host, $"{o.SonyBase ?? $"http://{h}"}/sony/guide", HttpMethod.Post, rpc, ct).ConfigureAwait(false)).Contains("\"result\"");
            default:
                return false;
        }
    }

    /// <summary>"Detect automatically": every probe runs at once; the first brand in <see cref="ProbeOrder"/> that answered wins.</summary>
    public static async Task<TvBrand> DetectAsync(string host, ProbeOptions? options = null, CancellationToken ct = default)
    {
        var results = await Task.WhenAll(ProbeOrder.Select(async b =>
        {
            try { return await ProbeAsync(b, host, options, ct).ConfigureAwait(false); }
            catch { return false; }
        })).ConfigureAwait(false);
        var index = Array.IndexOf(results, true);
        if (index < 0) throw new TvException(TvErrorCode.NotDetected, $"No supported TV answered at {host}");
        return ProbeOrder[index];
    }
}
