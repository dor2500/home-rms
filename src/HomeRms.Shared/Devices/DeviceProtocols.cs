using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HomeRms.Shared.Devices;

/// <summary>What a UPnP device description (the SSDP LOCATION document) says about a device.</summary>
public sealed record UpnpInfo(
    string? FriendlyName = null, string? Manufacturer = null, string? ModelName = null, string? ModelNumber = null,
    string? ModelDescription = null, string? DeviceType = null, string? PresentationUrl = null);

/// <summary>One service a host announced over mDNS ("_http._tcp"), with its instance name, port and TXT values.</summary>
public sealed record MdnsService(string ServiceType, string Instance, int Port = 0, IReadOnlyDictionary<string, string>? Txt = null)
{
    public string? TxtValue(string key) => Txt is not null && Txt.TryGetValue(key, out var v) ? v : null;
}

/// <summary>An SSDP answer or NOTIFY: the search target / notification type and the description URL.</summary>
public sealed record SsdpAnswer(string? Target, string? Location, string? Server, string? Usn);

/// <summary>Builds and parses the SSDP and mDNS packets used by network-device discovery (read-only queries).</summary>
public static partial class DeviceProtocols
{
    public static readonly IPAddress SsdpAddress = IPAddress.Parse("239.255.255.250");
    public static readonly IPAddress MdnsAddress = IPAddress.Parse("224.0.0.251");

    /// <summary>The mDNS service types asked for: web admin pages, smart-home hubs, printers, NAS file sharing, casting.</summary>
    public static readonly IReadOnlyList<string> MdnsServices =
    [
        "_http._tcp.local", "_https._tcp.local", "_home-assistant._tcp.local", "_hap._tcp.local", "_hue._tcp.local",
        "_esphomelib._tcp.local", "_shelly._tcp.local", "_printer._tcp.local", "_ipp._tcp.local", "_ipps._tcp.local",
        "_pdl-datastream._tcp.local", "_smb._tcp.local", "_afpovertcp._tcp.local", "_device-info._tcp.local",
        "_googlecast._tcp.local", "_axis-video._tcp.local", "_rtsp._tcp.local",
    ];

    // ---------------- SSDP ----------------
    public static byte[] SsdpSearch(string st = "ssdp:all") => Encoding.ASCII.GetBytes(string.Join("\r\n",
        "M-SEARCH * HTTP/1.1", $"HOST: {SsdpAddress}:1900", "MAN: \"ssdp:discover\"", "MX: 2", $"ST: {st}", "", ""));

    [GeneratedRegex(@"^(?<k>[A-Za-z0-9\-\.]+):[ \t]*(?<v>.*?)\s*$", RegexOptions.Multiline)] private static partial Regex HeaderLine();

    /// <summary>Parses an SSDP response / NOTIFY; null when it is not one (no status line or no LOCATION).</summary>
    public static SsdpAnswer? ParseSsdp(string text)
    {
        if (!(text.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase) || text.StartsWith("NOTIFY ", StringComparison.OrdinalIgnoreCase))) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in HeaderLine().Matches(text)) headers.TryAdd(m.Groups["k"].Value, m.Groups["v"].Value);
        if (!headers.TryGetValue("LOCATION", out var location) || location.Length == 0) return null;
        return new SsdpAnswer(headers.GetValueOrDefault("ST") ?? headers.GetValueOrDefault("NT"), location,
            headers.GetValueOrDefault("SERVER"), headers.GetValueOrDefault("USN"));
    }

    /// <summary>
    /// Reads the root device of a UPnP description. DTDs and external entities are refused, and only the root
    /// &lt;device&gt; is read (embedded devices describe the same box).
    /// </summary>
    public static UpnpInfo? ParseUpnpDescription(string xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 });
            var doc = XDocument.Load(reader);
            var device = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "device");
            if (device is null) return null;
            string? Get(string name)
            {
                var v = device.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
                return string.IsNullOrEmpty(v) ? null : v;
            }
            return new UpnpInfo(Get("friendlyName"), Get("manufacturer"), Get("modelName"), Get("modelNumber"), Get("modelDescription"),
                Get("deviceType"), Get("presentationURL"));
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    // ---------------- mDNS ----------------
    /// <summary>One mDNS query with several PTR questions (QU bit set, so responders may answer this socket directly).</summary>
    public static byte[] MdnsQuery(IEnumerable<string> services)
    {
        var list = services.ToList();
        using var ms = new MemoryStream();
        ms.Write([0, 0, 0, 0, (byte)(list.Count >> 8), (byte)list.Count, 0, 0, 0, 0, 0, 0]);
        foreach (var service in list)
        {
            foreach (var label in service.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                ms.WriteByte((byte)Math.Min(63, bytes.Length));
                ms.Write(bytes, 0, Math.Min(63, bytes.Length));
            }
            ms.Write([0, 0, 12, 0x80, 1]);
        }
        return ms.ToArray();
    }

    private static (string Name, int End)? ReadName(byte[] buffer, int start)
    {
        var labels = new List<string>();
        var offset = start;
        int? end = null;
        for (var jumps = 0; jumps < 64; jumps++)
        {
            if (offset >= buffer.Length) return null;
            var size = buffer[offset];
            if (size == 0) return (string.Join('.', labels), end ?? offset + 1);
            if ((size & 0xC0) == 0xC0)
            {
                if (offset + 1 >= buffer.Length) return null;
                end ??= offset + 2;
                offset = ((size & 0x3F) << 8) | buffer[offset + 1];
            }
            else if (size < 64)
            {
                if (offset + 1 + size > buffer.Length) return null;
                labels.Add(Encoding.UTF8.GetString(buffer, offset + 1, size));
                offset += size + 1;
            }
            else return null;
        }
        return null;
    }

    /// <summary>"_http._tcp.local" → true (a service type, as opposed to an instance or host name).</summary>
    private static string? ServiceTypeOf(string name)
    {
        var parts = name.Split('.');
        for (var i = 0; i + 2 < parts.Length; i++)
            if (parts[i].StartsWith('_') && parts[i + 1] is "_tcp" or "_udp")
                return $"{parts[i]}.{parts[i + 1]}";
        return null;
    }

    /// <summary>
    /// Every service instance in an mDNS answer: PTR records name the instances, SRV records give their port and
    /// TXT records their key=value pairs (all sections are read; additional records are where most responders put SRV / TXT).
    /// </summary>
    public static IReadOnlyList<MdnsService> ParseMdns(byte[] buffer)
    {
        if (buffer.Length < 12) return [];
        int U16(int at) => (buffer[at] << 8) | buffer[at + 1];
        if ((buffer[2] & 0x80) == 0) return []; // a query, not an answer
        var questions = U16(4);
        var records = U16(6) + U16(8) + U16(10);
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            var q = ReadName(buffer, offset);
            if (q is null) return [];
            offset = q.Value.End + 4;
        }

        var instances = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // instance full name -> service type
        var ports = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var txts = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < records; i++)
        {
            var name = ReadName(buffer, offset);
            if (name is null || name.Value.End + 10 > buffer.Length) break;
            var type = U16(name.Value.End);
            var size = U16(name.Value.End + 8);
            var data = name.Value.End + 10;
            if (data + size > buffer.Length) break;
            switch (type)
            {
                case 12: // PTR: service type -> instance
                    if (ReadName(buffer, data) is { } target && ServiceTypeOf(name.Value.Name) is { } st && !name.Value.Name.StartsWith("_services.", StringComparison.Ordinal))
                        instances[target.Name] = st;
                    break;
                case 33: // SRV: priority, weight, port, target
                    if (size >= 6) ports[name.Value.Name] = U16(data + 4);
                    break;
                case 16: // TXT: length-prefixed strings
                    var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var p = data; p < data + size;)
                    {
                        var len = buffer[p];
                        if (p + 1 + len > data + size) break;
                        var entry = Encoding.UTF8.GetString(buffer, p + 1, len);
                        var eq = entry.IndexOf('=');
                        if (eq > 0) txt.TryAdd(entry[..eq], entry[(eq + 1)..]);
                        else if (entry.Length > 0) txt.TryAdd(entry, "");
                        p += len + 1;
                    }
                    txts[name.Value.Name] = txt;
                    break;
            }
            offset = data + size;
        }

        // SRV / TXT without a PTR in the same packet still name an instance of a service type
        foreach (var key in ports.Keys.Concat(txts.Keys))
            if (!instances.ContainsKey(key) && ServiceTypeOf(key) is { } st) instances[key] = st;

        return
        [
            .. instances.Select(kv =>
            {
                var st = kv.Value;
                var instance = kv.Key.EndsWith("." + st + ".local", StringComparison.OrdinalIgnoreCase) ? kv.Key[..^(st.Length + 7)] : kv.Key.Split('.')[0];
                return new MdnsService(st, instance, ports.GetValueOrDefault(kv.Key), txts.GetValueOrDefault(kv.Key));
            }),
        ];
    }

    // ---------------- HTTP landing page ----------------
    [GeneratedRegex(@"<title[^>]*>(?<t>[\s\S]{0,300}?)</title>", RegexOptions.IgnoreCase)] private static partial Regex TitleTag();
    [GeneratedRegex(@"realm\s*=\s*""(?<r>[^""]{0,200})""", RegexOptions.IgnoreCase)] private static partial Regex RealmValue();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    /// <summary>The page &lt;title&gt;, HTML-decoded and on one line; null when there is none.</summary>
    public static string? ExtractTitle(string? html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        var m = TitleTag().Match(html);
        if (!m.Success) return null;
        var t = Spaces().Replace(WebUtility.HtmlDecode(m.Groups["t"].Value), " ").Trim();
        return t.Length == 0 ? null : t;
    }

    /// <summary>The Basic / Digest realm of a WWW-Authenticate header (routers and cameras often name themselves there).</summary>
    public static string? ExtractRealm(string? wwwAuthenticate)
    {
        if (string.IsNullOrEmpty(wwwAuthenticate)) return null;
        var m = RealmValue().Match(wwwAuthenticate);
        return m.Success && m.Groups["r"].Value.Trim().Length > 0 ? m.Groups["r"].Value.Trim() : null;
    }
}
