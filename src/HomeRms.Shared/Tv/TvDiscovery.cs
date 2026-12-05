using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Tv;

/// <summary>A TV found on the local network.</summary>
public sealed record TvDiscoveryResult(string Host, TvBrand Brand, string Name, string? Model = null, string? Location = null);

/// <summary>
/// Finds TVs on the local network: SSDP searches (LG, Samsung, Roku, Sony) and mDNS queries (Android TV, Vizio) sent
/// from every IPv4 adapter. Neither crosses a VPN; there the address is typed by hand. Read-only: nothing here sends
/// a command to a TV. Ported from universal-tv-remote (discovery.js).
/// </summary>
public static partial class TvDiscovery
{
    private static readonly IPAddress SsdpAddress = IPAddress.Parse("239.255.255.250");
    private static readonly IPAddress MdnsAddress = IPAddress.Parse("224.0.0.251");

    public static readonly IReadOnlyList<(string St, TvBrand Brand, string Name)> SsdpTargets =
    [
        ("urn:lge-com:service:webos-second-screen:1", TvBrand.WebOs, "LG webOS TV"),
        ("urn:samsung.com:device:RemoteControlReceiver:1", TvBrand.Samsung, "Samsung TV"),
        ("roku:ecp", TvBrand.Roku, "Roku"),
        ("urn:schemas-sony-com:service:ScalarWebAPI:1", TvBrand.Sony, "Sony BRAVIA"),
    ];

    public static readonly IReadOnlyList<(string Service, TvBrand Brand, string Name)> MdnsTargets =
    [
        ("_androidtvremote2._tcp.local", TvBrand.AndroidTv, "Android TV"),
        ("_viziocast._tcp.local", TvBrand.Vizio, "Vizio TV"),
    ];

    /// <summary>A Sony TV can answer as both Sony and Android TV: Android TV needs no setup on the TV, so it wins.</summary>
    private static readonly TvBrand[] Preference = [TvBrand.AndroidTv, TvBrand.WebOs, TvBrand.Samsung, TvBrand.Roku, TvBrand.Vizio, TvBrand.Sony];

    public static byte[] SsdpSearch(string st) => Encoding.ASCII.GetBytes(string.Join("\r\n",
        "M-SEARCH * HTTP/1.1", $"HOST: {SsdpAddress}:1900", "MAN: \"ssdp:discover\"", "MX: 2", $"ST: {st}", "", ""));

    [GeneratedRegex(@"^(?:ST|NT):\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex StHeader();
    [GeneratedRegex(@"^DLNADeviceName\.lge\.com:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex LgName();
    [GeneratedRegex(@"^LOCATION:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex LocationHeader();

    /// <summary>Parses an SSDP answer; null when it is not one of the TV platforms.</summary>
    public static (TvBrand Brand, string Name, string? Location)? ParseSsdp(string text)
    {
        var st = StHeader().Match(text);
        if (!st.Success) return null;
        var target = SsdpTargets.FirstOrDefault(t => string.Equals(t.St, st.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        if (target.St is null) return null;
        var lg = LgName().Match(text);
        var location = LocationHeader().Match(text);
        var name = lg.Success ? SafeDecode(lg.Groups[1].Value.Trim()) : target.Name;
        return (target.Brand, name, location.Success ? location.Groups[1].Value : null);
    }

    private static string SafeDecode(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch { return value; }
    }

    /// <summary>One PTR question with the "unicast response" bit, so responders that honour it answer this socket directly.</summary>
    public static byte[] MdnsQuery(string service)
    {
        using var ms = new MemoryStream();
        ms.Write([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in service.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.Write([0, 0, 12, 0x80, 1]);
        return ms.ToArray();
    }

    private static (string Name, int End)? ReadName(byte[] buffer, int start)
    {
        var labels = new List<string>();
        var offset = start;
        int? end = null;
        for (var jumps = 0; jumps < 32; jumps++)
        {
            if (offset >= buffer.Length) return null;
            var size = buffer[offset];
            if (size == 0) return (string.Join('.', labels), end ?? offset + 1);
            if (size >= 192)
            {
                if (offset + 1 >= buffer.Length) return null;
                end ??= offset + 2;
                offset = ((size & 63) << 8) + buffer[offset + 1];
            }
            else
            {
                if (offset + 1 + size > buffer.Length) return null;
                labels.Add(Encoding.UTF8.GetString(buffer, offset + 1, size));
                offset += size + 1;
            }
        }
        return null;
    }

    /// <summary>The TV service instances named by the PTR records of an mDNS answer.</summary>
    public static IReadOnlyList<(TvBrand Brand, string Name)> ParseMdns(byte[] buffer)
    {
        var found = new List<(TvBrand, string)>();
        if (buffer.Length < 12) return found;
        int Count(int at) => (buffer[at] << 8) | buffer[at + 1];
        var questions = Count(4);
        var records = Count(6) + Count(8) + Count(10);
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            var name = ReadName(buffer, offset);
            if (name is null) return found;
            offset = name.Value.End + 4;
        }
        for (var i = 0; i < records; i++)
        {
            var name = ReadName(buffer, offset);
            if (name is null || name.Value.End + 10 > buffer.Length) return found;
            var type = Count(name.Value.End);
            var size = Count(name.Value.End + 8);
            var data = name.Value.End + 10;
            if (type == 12)
            {
                var instance = ReadName(buffer, data);
                var target = MdnsTargets.FirstOrDefault(t => string.Equals(t.Service, name.Value.Name, StringComparison.OrdinalIgnoreCase));
                if (instance is not null && target.Service is not null)
                {
                    var label = instance.Value.Name.Split('.')[0];
                    found.Add((target.Brand, label.Length > 0 ? label : target.Name));
                }
            }
            offset = data + size;
        }
        return found;
    }

    public static IReadOnlyList<IPAddress> LocalAddresses() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)),
    ];

    private sealed class Found
    {
        private readonly Dictionary<string, TvDiscoveryResult> _items = new(StringComparer.OrdinalIgnoreCase);

        public void Record(string host, TvBrand brand, string name, string? location = null)
        {
            lock (_items)
            {
                if (_items.TryGetValue(host, out var current) && Array.IndexOf(Preference, brand) >= Array.IndexOf(Preference, current.Brand))
                {
                    if (current.Location is null && location is not null && current.Brand == brand) _items[host] = current with { Location = location };
                    return;
                }
                _items[host] = new TvDiscoveryResult(host, brand, name, null, location);
            }
        }

        public List<TvDiscoveryResult> Snapshot() { lock (_items) return [.. _items.Values]; }
    }

    /// <summary>Searches for <paramref name="timeout"/> (3 s by default) and returns what answered.</summary>
    public static async Task<IReadOnlyList<TvDiscoveryResult>> DiscoverAsync(TimeSpan? timeout = null, bool describe = true, CancellationToken ct = default)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(3);
        var found = new Found();
        var addresses = LocalAddresses();
        await Task.WhenAll([.. addresses.Select(a => SearchFromAsync(a, found, wait, ct)), ListenMulticastAsync(addresses, found, wait, ct)]).ConfigureAwait(false);
        var results = found.Snapshot();
        if (describe) results = [.. await Task.WhenAll(results.Select(r => DescribeAsync(r, ct))).ConfigureAwait(false)];
        return [.. results.OrderBy(r => r.Host, StringComparer.Ordinal)];
    }

    /// <summary>A computer with VPN or virtual adapters would otherwise search out of only one of them.</summary>
    private static async Task SearchFromAsync(IPAddress local, Found found, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(local, 0));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            async Task SendAll()
            {
                foreach (var t in SsdpTargets) await udp.SendAsync(SsdpSearch(t.St), new IPEndPoint(SsdpAddress, 1900), cts.Token).ConfigureAwait(false);
                foreach (var t in MdnsTargets) await udp.SendAsync(MdnsQuery(t.Service), new IPEndPoint(MdnsAddress, 5353), cts.Token).ConfigureAwait(false);
            }
            await SendAll().ConfigureAwait(false);
            _ = Task.Delay(800, cts.Token).ContinueWith(_ => SendAll(), TaskContinuationOptions.OnlyOnRanToCompletion);
            await ReceiveAsync(udp, found, includeSsdp: true, cts.Token).ConfigureAwait(false);
        }
        catch { /* this adapter cannot search (down, VPN without multicast) */ }
    }

    /// <summary>
    /// Android TV (and most mDNS responders) answer by multicast to 224.0.0.251:5353, not to the query's port, so
    /// listen there too, and ask from 5353 as a regular mDNS query that every responder answers.
    /// </summary>
    private static async Task ListenMulticastAsync(IReadOnlyList<IPAddress> addresses, Found found, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            foreach (var a in addresses)
            {
                try { udp.JoinMulticastGroup(MdnsAddress, a); } catch { /* this adapter cannot join */ }
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            foreach (var a in addresses)
            {
                try
                {
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                    foreach (var t in MdnsTargets) await udp.SendAsync(MdnsQuery(t.Service), new IPEndPoint(MdnsAddress, 5353), cts.Token).ConfigureAwait(false);
                }
                catch { /* the per-adapter search still runs */ }
            }
            await ReceiveAsync(udp, found, includeSsdp: false, cts.Token).ConfigureAwait(false);
        }
        catch { /* 5353 unavailable: the per-adapter search still runs */ }
    }

    private static async Task ReceiveAsync(UdpClient udp, Found found, bool includeSsdp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; }
            var host = r.RemoteEndPoint.Address.ToString();
            if (includeSsdp && ParseSsdp(Encoding.UTF8.GetString(r.Buffer)) is { } ssdp) found.Record(host, ssdp.Brand, ssdp.Name, ssdp.Location);
            foreach (var (brand, name) in ParseMdns(r.Buffer)) found.Record(host, brand, name);
        }
    }

    [GeneratedRegex(@"<friendlyName>([^<]*)</friendlyName>")] private static partial Regex FriendlyName();
    [GeneratedRegex(@"<modelName>([^<]*)</modelName>")] private static partial Regex ModelName();

    /// <summary>Reads the UPnP description (LOCATION) for a friendlier name and the model (read-only GET, 2 s).</summary>
    public static async Task<TvDiscoveryResult> DescribeAsync(TvDiscoveryResult tv, CancellationToken ct = default)
    {
        if (tv.Location is null || !Uri.TryCreate(tv.Location, UriKind.Absolute, out var uri) || !TvNet.IsSameHost(uri.Host, tv.Host)) return tv;
        try
        {
            using var http = TvNet.CreateHttpClient(tv.Host, TimeSpan.FromSeconds(2));
            var res = await TvNet.SendAsync(http, HttpMethod.Get, uri.ToString(), ct: ct).ConfigureAwait(false);
            var friendly = FriendlyName().Match(res.Body);
            var model = ModelName().Match(res.Body);
            return tv with
            {
                Name = friendly.Success && friendly.Groups[1].Value.Trim().Length > 0 ? RokuDriver.XmlDecode(friendly.Groups[1].Value.Trim()) : tv.Name,
                Model = model.Success ? RokuDriver.XmlDecode(model.Groups[1].Value.Trim()) : null,
            };
        }
        catch
        {
            return tv;
        }
    }
}
