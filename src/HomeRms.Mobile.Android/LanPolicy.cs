using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace HomeRms.Mobile.Android;

/// <summary>A normalized console origin, e.g. <c>http://192.168.1.20:7480</c> (never a path or query).</summary>
public sealed class HubAddress : IEquatable<HubAddress>
{
    public const int DefaultPort = 7480;

    private HubAddress(Uri origin) => Origin = origin;

    public Uri Origin { get; }

    /// <summary><c>scheme://host:port</c> with no trailing slash.</summary>
    public string BaseUrl => Origin.GetLeftPart(UriPartial.Authority);

    /// <summary>What the UI shows: <c>host:port</c> (scheme only when it is https).</summary>
    public string Display =>
        (Origin.Scheme == Uri.UriSchemeHttps ? "https://" : "") +
        (Origin.IsDefaultPort ? Origin.Host : $"{Origin.Host}:{Origin.Port}");

    public bool IsCleartext => Origin.Scheme == Uri.UriSchemeHttp;

    /// <summary>
    /// Accepts what people actually type: <c>192.168.1.20</c>, <c>mypc.local:8080</c>,
    /// <c>http://10.0.0.5:7480/some/page</c>. No scheme means http; http without a port means 7480.
    /// Credentials in the URL are rejected (the app never handles the access key).
    /// </summary>
    public static bool TryParse(string? raw, out HubAddress? address)
    {
        address = null;
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return false;

        var schemeSep = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0) text = "http://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.HostNameType == UriHostNameType.Unknown) return false;

        var port = uri.Port;
        if (uri.Scheme == Uri.UriSchemeHttp && !HasExplicitPort(text)) port = DefaultPort;

        var builder = new UriBuilder(uri.Scheme, uri.Host, port);
        address = new HubAddress(new Uri(builder.Uri.GetLeftPart(UriPartial.Authority)));
        return true;
    }

    public static HubAddress FromEndpoint(IPAddress ip, int port)
    {
        var host = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
        TryParse($"http://{host}:{port}", out var a);
        return a!;
    }

    private static bool HasExplicitPort(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? url[start..] : url[start..end];
        var at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            return close >= 0 && close + 1 < authority.Length && authority[close + 1] == ':';
        }
        return authority.Contains(':');
    }

    public bool IsSameOrigin(global::Android.Net.Uri? uri)
    {
        if (uri is null) return false;
        var scheme = uri.Scheme?.ToLowerInvariant();
        if (scheme != Origin.Scheme) return false;
        var port = uri.Port;
        if (port < 0) port = scheme == "https" ? 443 : 80;
        var host = (uri.Host ?? "").Trim('[', ']');
        return port == Origin.Port && string.Equals(host, Origin.DnsSafeHost, StringComparison.OrdinalIgnoreCase);
    }

    public bool Equals(HubAddress? other) => other is not null && BaseUrl.Equals(other.BaseUrl, StringComparison.OrdinalIgnoreCase);
    public override bool Equals(object? obj) => Equals(obj as HubAddress);
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(BaseUrl);
    public override string ToString() => BaseUrl;
}

public enum LanVerdict { Allowed, NotPrivate, Unresolvable }

/// <summary>
/// "Cleartext only on the home network". Android's network_security_config cannot express IP ranges,
/// so this is the real gate: every http host the app talks to (console origin, discovery probes,
/// alert polling, and any http sub-resource the WebView requests from another host) must be - or
/// resolve only to - a private / loopback / link-local / CGNAT address. https is allowed anywhere
/// (normal certificate validation applies; user-installed CAs are not trusted).
/// </summary>
public static class LanPolicy
{
    private static readonly ConcurrentDictionary<string, (bool ok, DateTime at)> s_hostCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10                                  // 10.0.0.0/8      (RFC 1918)
                || (b[0] == 172 && (b[1] & 0xF0) == 16)        // 172.16.0.0/12   (RFC 1918)
                || (b[0] == 192 && b[1] == 168)                // 192.168.0.0/16  (RFC 1918)
                || (b[0] == 169 && b[1] == 254)                // 169.254.0.0/16  link-local
                || (b[0] == 100 && (b[1] & 0xC0) == 64);       // 100.64.0.0/10   CGNAT / Tailscale
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC                       // fc00::/7 unique local
                || ip.IsIPv6LinkLocal                          // fe80::/10
                || ip.IsIPv6SiteLocal;                         // fec0::/10 (deprecated, still LAN)
        }

        return false;
    }

    /// <summary>Full check (may do DNS). Use before connecting to a console.</summary>
    public static async Task<LanVerdict> CheckAsync(HubAddress address, CancellationToken ct)
    {
        if (!address.IsCleartext) return LanVerdict.Allowed;
        var host = address.Origin.DnsSafeHost;
        if (IPAddress.TryParse(host, out var literal)) return IsPrivate(literal) ? LanVerdict.Allowed : LanVerdict.NotPrivate;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return LanVerdict.Allowed;

        IPAddress[] resolved;
        try { resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return LanVerdict.Unresolvable; }

        if (resolved.Length == 0) return LanVerdict.Unresolvable;
        return resolved.All(IsPrivate) ? LanVerdict.Allowed : LanVerdict.NotPrivate;
    }

    /// <summary>
    /// Blocking variant for WebView sub-resource requests (called on a WebView worker thread, never the
    /// UI thread). Results are cached briefly so a page with many images does not re-resolve each one.
    /// </summary>
    public static bool IsPrivateHostBlocking(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        host = host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal)) return IsPrivate(literal);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (s_hostCache.TryGetValue(host, out var hit) && DateTime.UtcNow - hit.at < TimeSpan.FromMinutes(2))
            return hit.ok;

        bool ok;
        try
        {
            var resolved = Dns.GetHostAddresses(host);
            ok = resolved.Length > 0 && resolved.All(IsPrivate);
        }
        catch { ok = false; }
        s_hostCache[host] = (ok, DateTime.UtcNow);
        return ok;
    }
}
