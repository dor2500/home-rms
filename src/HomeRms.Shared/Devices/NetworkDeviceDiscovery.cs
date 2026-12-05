using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Devices;

/// <summary>A device found on the LAN, with the evidence it was classified from.</summary>
public sealed record DiscoveredDevice(DeviceEvidence Evidence, DeviceClassification Classification)
{
    public string Host => Evidence.Host;
    public DeviceCategory Category => Classification.Category;
    public string? Url => Classification.Url;
    public bool IsGateway => Evidence.IsGateway;
}

public sealed record DiscoveryProgress(string Stage, int Done, int Total, int Found);

/// <summary>Scan settings. The defaults suit a home LAN; tests point it at loopback fakes.</summary>
public sealed record DiscoveryOptions
{
    public IReadOnlyList<int> Ports { get; init; } = WebPorts.Default;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(450);
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>SSDP / mDNS listening time.</summary>
    public TimeSpan MulticastWait { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Parallel TCP connection attempts.</summary>
    public int Concurrency { get; init; } = 256;
    public int MaxHttpProbesPerHost { get; init; } = 3;
    public bool UseMulticast { get; init; } = true;
    /// <summary>Addresses to probe; null = <see cref="SubnetPlanner.Plan"/> over this computer's adapters.</summary>
    public IReadOnlyList<ScanTarget>? Targets { get; init; }
    /// <summary>MAC lookup for hosts missing from the ARP cache (Windows: SendARP); optional.</summary>
    public Func<IPAddress, string?>? MacResolver { get; init; }
}

/// <summary>
/// Finds devices with a web admin page on this computer's subnets: bounded-concurrency TCP probes of the usual web
/// ports (the default gateway first), SSDP (UPnP descriptions) and mDNS answers, one HTTP GET of each landing page
/// (title, Server header, auth realm), the MAC vendor from the ARP cache, then <see cref="DeviceFingerprint"/>.
/// Read-only: no form is submitted, no credentials are tried, nothing is changed on any device.
/// </summary>
public static partial class NetworkDeviceDiscovery
{
    private const int MaxBodyBytes = 48 * 1024;
    private const int MaxDescriptionBytes = 256 * 1024;
    private const string UserAgent = "HomeRMS-Discovery/1.0";

    public static async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(DiscoveryOptions? options = null, IProgress<DiscoveryProgress>? progress = null,
        CancellationToken ct = default)
    {
        var o = options ?? new DiscoveryOptions();
        var adapters = o.Targets is null ? SubnetPlanner.FromSystem() : [];
        var targets = o.Targets ?? SubnetPlanner.Plan(adapters);
        var gateways = new HashSet<string>(targets.Where(t => t.IsGateway).Select(t => t.Address.ToString()));

        // 1. Multicast (SSDP + mDNS) runs while the port scan does
        var ssdp = new ConcurrentDictionary<string, SsdpAnswer>();
        var mdns = new ConcurrentDictionary<string, ConcurrentDictionary<string, MdnsService>>();
        var multicast = o.UseMulticast
            ? ListenMulticastAsync(adapters.Select(a => a.Address).Distinct().ToList(), ssdp, mdns, o.MulticastWait, ct)
            : Task.CompletedTask;

        // 2. Port scan
        var open = new ConcurrentDictionary<string, ConcurrentBag<int>>();
        var pairs = targets.SelectMany(t => o.Ports.Select(p => (t.Address, Port: p))).ToList();
        var done = 0;
        progress?.Report(new DiscoveryProgress("ports", 0, pairs.Count, 0));
        await Parallel.ForEachAsync(pairs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, o.Concurrency), CancellationToken = ct }, async (pair, token) =>
        {
            if (await PortOpenAsync(pair.Address, pair.Port, o.ConnectTimeout, token).ConfigureAwait(false))
                open.GetOrAdd(pair.Address.ToString(), _ => []).Add(pair.Port);
            var n = Interlocked.Increment(ref done);
            if (n % 64 == 0 || n == pairs.Count) progress?.Report(new DiscoveryProgress("ports", n, pairs.Count, open.Count));
        }).ConfigureAwait(false);
        await multicast.ConfigureAwait(false);

        // 3. Every host that answered somewhere
        var hosts = open.Keys.Union(ssdp.Keys).Union(mdns.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ownAddresses = adapters.Select(a => a.Address.ToString()).ToHashSet();
        hosts.RemoveAll(ownAddresses.Contains);
        var arp = ArpTable.Read();
        var results = new ConcurrentBag<DiscoveredDevice>();
        var identified = 0;
        progress?.Report(new DiscoveryProgress("identify", 0, hosts.Count, 0));
        await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = 24, CancellationToken = ct }, async (host, token) =>
        {
            var ports = open.TryGetValue(host, out var bag) ? bag.Distinct().ToList() : [];
            var services = mdns.TryGetValue(host, out var svc) ? svc.Values.ToList() : [];
            // An mDNS web service on a port the scan does not cover (e.g. :3000) is probed too
            foreach (var s in services.Where(s => s.ServiceType is "_http._tcp" or "_https._tcp" && s.Port > 0 && !ports.Contains(s.Port)))
                ports.Add(s.Port);
            UpnpInfo? upnp = null;
            if (ssdp.TryGetValue(host, out var answer)) upnp = await DescribeAsync(host, answer, o.HttpTimeout, token).ConfigureAwait(false);

            var probes = new List<HttpProbe>();
            foreach (var port in ports.OrderBy(WebPorts.AdminRank).Take(o.MaxHttpProbesPerHost))
            {
                var https = WebPorts.PrefersHttps(port) || services.Any(s => s.ServiceType == "_https._tcp" && s.Port == port);
                if (await ProbeHttpAsync(host, port, https, o.HttpTimeout, token).ConfigureAwait(false) is { } p) probes.Add(p);
            }

            string? mac = arp.GetValueOrDefault(host);
            if (mac is null && o.MacResolver is not null && IPAddress.TryParse(host, out var ip))
            {
                try { mac = OuiTable.NormalizeMac(o.MacResolver(ip)); } catch { /* optional */ }
            }
            var evidence = new DeviceEvidence
            {
                Host = host, IsGateway = gateways.Contains(host), OpenPorts = [.. ports.OrderBy(p => p)], Http = probes, Upnp = upnp,
                SsdpServer = answer?.Server, Mdns = services, Mac = mac, Vendor = mac is null || OuiTable.IsRandomized(mac) ? null : OuiTable.Lookup(mac),
            };
            var c = DeviceFingerprint.Classify(evidence);
            if (IsWorthListing(evidence, c)) results.Add(new DiscoveredDevice(evidence, c));
            var n = Interlocked.Increment(ref identified);
            progress?.Report(new DiscoveryProgress("identify", n, hosts.Count, results.Count));
        }).ConfigureAwait(false);

        return
        [
            .. results.OrderBy(r => r.IsGateway ? 0 : 1)
                .ThenBy(r => IPAddress.TryParse(r.Host, out var a) && a.AddressFamily == AddressFamily.InterNetwork
                    ? (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes()) : long.MaxValue)
                .ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// Listed when it has a usable admin page: a landing page that answered with something other than a bare "not found"
    /// (a 404 with a page title still counts: Pi-hole v6), a UPnP presentation URL, or the gateway answering HTTP.
    /// A TV or speaker that only exposes a casting API (404 everywhere) is not listed.
    /// </summary>
    public static bool IsWorthListing(DeviceEvidence e, DeviceClassification c) =>
        c.Url is not null && (e.Http.Any(h => h.Status is >= 200 and < 400 or 401 or 403 || h.Title is not null)
                              || e.Upnp?.PresentationUrl is not null || (e.IsGateway && e.Http.Count > 0));

    /// <summary>
    /// Identifies one device typed by hand (URL, host or host:port): probes the given port, or the usual web ports,
    /// and classifies what answers. Read-only.
    /// </summary>
    public static async Task<DiscoveredDevice?> IdentifyAsync(string address, DiscoveryOptions? options = null, CancellationToken ct = default)
    {
        var o = options ?? new DiscoveryOptions();
        if (!TryParseAddress(address, out var host, out var port, out var https)) return null;
        var ports = port > 0 ? [port] : new List<int>();
        if (port <= 0)
        {
            var checks = await Task.WhenAll(o.Ports.Select(async p => (p, open: await PortOpenAsync(host, p, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false)))).ConfigureAwait(false);
            ports = [.. checks.Where(c => c.open).Select(c => c.p)];
        }
        var probes = new List<HttpProbe>();
        foreach (var p in ports.OrderBy(WebPorts.AdminRank).Take(Math.Max(o.MaxHttpProbesPerHost, 1)))
            if (await ProbeHttpAsync(host, p, port > 0 ? https : WebPorts.PrefersHttps(p), o.HttpTimeout, ct).ConfigureAwait(false) is { } probe) probes.Add(probe);
        if (probes.Count == 0) return null;
        string? mac = null;
        if (IPAddress.TryParse(host, out var ip))
        {
            mac = ArpTable.Read().GetValueOrDefault(host);
            if (mac is null && o.MacResolver is not null) { try { mac = OuiTable.NormalizeMac(o.MacResolver(ip)); } catch { } }
        }
        var gateway = SubnetPlanner.FromSystem().Any(a => a.Gateway?.ToString() == host);
        var evidence = new DeviceEvidence
        {
            Host = host, IsGateway = gateway, OpenPorts = ports, Http = probes, Mac = mac,
            Vendor = mac is null || OuiTable.IsRandomized(mac) ? null : OuiTable.Lookup(mac),
        };
        return new DiscoveredDevice(evidence, DeviceFingerprint.Classify(evidence));
    }

    /// <summary>"192.168.1.1", "nas.local:5001", "https://router/" → host, port (0 = not given) and scheme.</summary>
    public static bool TryParseAddress(string? text, out string host, out int port, out bool https)
    {
        host = ""; port = 0; https = false;
        var t = text?.Trim() ?? "";
        if (t.Length == 0) return false;
        var hasScheme = t.Contains("://", StringComparison.Ordinal);
        if (!hasScheme) t = "http://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return false;
        host = uri.Host.Trim('[', ']');
        if (hasScheme)
        {
            https = uri.Scheme == "https";
            port = uri.Port;
        }
        else if (!uri.IsDefaultPort)
        {
            port = uri.Port;
            https = WebPorts.PrefersHttps(port);
        }
        return Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    // ---------------- TCP ----------------
    public static async Task<bool> PortOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>TCP connect test to a host name or address (read-only: the connection is closed at once).</summary>
    public static async Task<bool> PortOpenAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return await PortOpenAsync(ip, port, timeout, ct).ConfigureAwait(false);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            foreach (var a in addresses.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6).Take(2))
                if (await PortOpenAsync(a, port, timeout, ct).ConfigureAwait(false)) return true;
        }
        catch (SocketException) { }
        return false;
    }

    // ---------------- HTTP ----------------
    /// <summary>
    /// An HttpClient for read-only probing of one LAN host. Device certificates are mostly self-signed: for the
    /// landing-page GET only, certificate errors are ignored for <paramref name="host"/> and no other host
    /// (this never applies to the WebView2 session, which pins certificates per device).
    /// </summary>
    private static HttpClient ProbeClient(string host, TimeSpan timeout) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
            errors == SslPolicyErrors.None || string.Equals(request.RequestUri?.Host.Trim('[', ']'), host, StringComparison.OrdinalIgnoreCase),
    })
    { Timeout = timeout };

    [GeneratedRegex(@"<meta[^>]+http-equiv\s*=\s*[""']?refresh[""']?[^>]*content\s*=\s*[""'][^""']*url\s*=\s*['""]?(?<u>[^""'>\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MetaRefresh();

    [GeneratedRegex(@"(?:window\.|document\.)?location(?:\.href)?\s*=\s*[""'](?<u>/[^""']{0,80})[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRedirect();

    /// <summary>
    /// GETs the landing page of host:port (https first when <paramref name="https"/>, falling back to the other scheme)
    /// and follows up to three redirects that stay on the same host. Null when nothing answered HTTP.
    /// </summary>
    public static async Task<HttpProbe?> ProbeHttpAsync(string host, int port, bool https, TimeSpan timeout, CancellationToken ct)
    {
        var first = await ProbeOnceAsync(host, port, https, timeout, ct).ConfigureAwait(false);
        if (first is not null && !(first.Status == 400 && !https && (first.Body ?? "").Contains("https", StringComparison.OrdinalIgnoreCase))) return first;
        return await ProbeOnceAsync(host, port, !https, timeout, ct).ConfigureAwait(false) ?? first;
    }

    private static async Task<HttpProbe?> ProbeOnceAsync(string host, int port, bool https, TimeSpan timeout, CancellationToken ct)
    {
        using var http = ProbeClient(host, timeout);
        var url = new Uri(WebPorts.BuildUrl(host, port, https));
        HttpProbe? result = null;
        string? firstServer = null, firstRealm = null;
        for (var hop = 0; hop < 4; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return result;
            }
            using (response)
            {
                var server = response.Headers.Server.Count > 0 ? response.Headers.Server.ToString() : null;
                var realm = DeviceProtocols.ExtractRealm(response.Headers.WwwAuthenticate.ToString());
                firstServer ??= server;
                firstRealm ??= realm;
                string body;
                try { body = await ReadCappedAsync(response.Content, MaxBodyBytes, ct).ConfigureAwait(false); }
                catch (Exception) when (!ct.IsCancellationRequested) { body = ""; }
                var title = DeviceProtocols.ExtractTitle(body);
                result = new HttpProbe(port, url.Scheme == "https", (int)response.StatusCode, title ?? result?.Title, server ?? firstServer, realm ?? firstRealm,
                    body.Length > 0 ? body : result?.Body, url.ToString());

                Uri? next = null;
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } loc) next = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
                else if ((int)response.StatusCode == 200 && body.Length < 4096)
                {
                    var m = MetaRefresh().Match(body);
                    if (!m.Success) m = ScriptRedirect().Match(body);
                    if (m.Success && Uri.TryCreate(url, WebUtility.HtmlDecode(m.Groups["u"].Value), out var u)) next = u;
                }
                if (next is null || next.Scheme is not ("http" or "https") || !next.Host.Trim('[', ']').Equals(host, StringComparison.OrdinalIgnoreCase) || next == url)
                    return result;
                url = next;
            }
        }
        return result;
    }

    private static async Task<string> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[max];
        var total = 0;
        int read;
        while (total < max && (read = await stream.ReadAsync(buffer.AsMemory(total, max - total), ct).ConfigureAwait(false)) > 0) total += read;
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>Reads a UPnP description, only from the host that sent the SSDP answer (2 s, 256 KB).</summary>
    private static async Task<UpnpInfo?> DescribeAsync(string host, SsdpAnswer answer, TimeSpan timeout, CancellationToken ct)
    {
        if (answer.Location is null || !Uri.TryCreate(answer.Location, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.Host.Trim('[', ']').Equals(host, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var http = ProbeClient(host, timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var info = DeviceProtocols.ParseUpnpDescription(await ReadCappedAsync(response.Content, MaxDescriptionBytes, ct).ConfigureAwait(false));
            // A relative presentation URL is relative to the description document
            if (info?.PresentationUrl is { } pres && !Uri.IsWellFormedUriString(pres, UriKind.Absolute) && Uri.TryCreate(uri, pres, out var abs))
                info = info with { PresentationUrl = abs.ToString() };
            return info;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // ---------------- SSDP + mDNS ----------------
    private static async Task ListenMulticastAsync(IReadOnlyList<IPAddress> locals, ConcurrentDictionary<string, SsdpAnswer> ssdp,
        ConcurrentDictionary<string, ConcurrentDictionary<string, MdnsService>> mdns, TimeSpan wait, CancellationToken ct)
    {
        void Record(IPEndPoint from, byte[] data)
        {
            var host = from.Address.IsIPv4MappedToIPv6 ? from.Address.MapToIPv4().ToString() : from.Address.ToString();
            if (data.Length > 12 && data[0] is (byte)'H' or (byte)'N')
            {
                if (DeviceProtocols.ParseSsdp(Encoding.UTF8.GetString(data)) is { } answer)
                {
                    // Prefer the root device's description
                    ssdp.AddOrUpdate(host, answer, (_, old) => answer.Target is "upnp:rootdevice" && old.Target is not "upnp:rootdevice" ? answer : old);
                }
                return;
            }
            foreach (var s in DeviceProtocols.ParseMdns(data))
                mdns.GetOrAdd(host, _ => new ConcurrentDictionary<string, MdnsService>())
                    .AddOrUpdate($"{s.ServiceType}|{s.Instance}", s, (_, old) => s with { Port = s.Port > 0 ? s.Port : old.Port, Txt = s.Txt ?? old.Txt });
        }

        var tasks = locals.Select(local => SearchFromAsync(local, Record, wait, ct)).ToList();
        tasks.Add(ListenMdnsGroupAsync(locals, Record, wait, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>SSDP M-SEARCH (twice) and a unicast-response mDNS query from one adapter; answers come back to this socket.</summary>
    private static async Task SearchFromAsync(IPAddress local, Action<IPEndPoint, byte[]> record, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(local, 0));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            async Task SendAll()
            {
                foreach (var st in new[] { "ssdp:all", "upnp:rootdevice" })
                    await udp.SendAsync(DeviceProtocols.SsdpSearch(st), new IPEndPoint(DeviceProtocols.SsdpAddress, 1900), cts.Token).ConfigureAwait(false);
                await udp.SendAsync(DeviceProtocols.MdnsQuery(DeviceProtocols.MdnsServices), new IPEndPoint(DeviceProtocols.MdnsAddress, 5353), cts.Token).ConfigureAwait(false);
            }
            await SendAll().ConfigureAwait(false);
            _ = Task.Delay(900, cts.Token).ContinueWith(_ => SendAll(), TaskContinuationOptions.OnlyOnRanToCompletion);
            await ReceiveAsync(udp, record, cts.Token).ConfigureAwait(false);
        }
        catch { /* this adapter cannot search (down, VPN without multicast) */ }
    }

    /// <summary>Most mDNS responders answer by multicast to 224.0.0.251:5353: listen there as well (shared port).</summary>
    private static async Task ListenMdnsGroupAsync(IReadOnlyList<IPAddress> locals, Action<IPEndPoint, byte[]> record, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            foreach (var a in locals)
            {
                try { udp.JoinMulticastGroup(DeviceProtocols.MdnsAddress, a); } catch { /* this adapter cannot join */ }
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            var query = DeviceProtocols.MdnsQuery(DeviceProtocols.MdnsServices);
            foreach (var a in locals)
            {
                try
                {
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                    await udp.SendAsync(query, new IPEndPoint(DeviceProtocols.MdnsAddress, 5353), cts.Token).ConfigureAwait(false);
                }
                catch { /* the per-adapter search still runs */ }
            }
            await ReceiveAsync(udp, record, cts.Token).ConfigureAwait(false);
        }
        catch { /* 5353 unavailable: the per-adapter search still runs */ }
    }

    private static async Task ReceiveAsync(UdpClient udp, Action<IPEndPoint, byte[]> record, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; }
            try { record(r.RemoteEndPoint, r.Buffer); }
            catch { /* a malformed packet is ignored */ }
        }
    }
}
