using System.Net;
using System.Net.NetworkInformation;

namespace HomeRms.Controller.Services;

/// <summary>
/// Attempt throttling for the hub sign-in (<c>/api/auth/verify</c>), kept separate from the console
/// lock-screen counter so a LAN client can never lock the operator out of the console.
/// <list type="bullet">
/// <item>Per client IP: <see cref="FreeAttemptsPerIp"/> free failures, then 30 s, 60 s, 120 s, ... (max 1 h).</item>
/// <item>Global, for TOTP / backup codes only (an attacker may use several LAN addresses): <see cref="FreeTotpFailures"/>
/// free failures, then the same exponential back-off. The access key (~119 bits) is not affected by it.</item>
/// </list>
/// Not thread-safe by itself: the hub calls it under its sign-in semaphore.
/// </summary>
public sealed class HubSignInLimiter(Func<DateTimeOffset>? clock = null)
{
    public const int FreeAttemptsPerIp = 5;
    public const int FreeTotpFailures = 10;
    private const int MaxTrackedIps = 1024;
    private static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromHours(1);

    private sealed class Counter
    {
        public int Failures;
        public DateTimeOffset? BlockedUntil;
        public DateTimeOffset LastFailure;
    }

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, Counter> _perIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Counter _totp = new();

    /// <summary>Time before this IP may try again (zero when allowed).</summary>
    public TimeSpan IpDelay(string ip) => _perIp.TryGetValue(ip, out var c) ? Remaining(c) : TimeSpan.Zero;

    /// <summary>Time before TOTP / backup codes are accepted again from anyone (zero when allowed).</summary>
    public TimeSpan TotpDelay => Remaining(_totp);

    public int IpFailures(string ip) => _perIp.TryGetValue(ip, out var c) ? c.Failures : 0;

    public int TotpFailures => _totp.Failures;

    /// <summary>Records a failed attempt from <paramref name="ip"/>; <paramref name="totpChecked"/> when a 2FA code was really evaluated.</summary>
    public void RegisterFailure(string ip, bool totpChecked)
    {
        if (!_perIp.TryGetValue(ip, out var c))
        {
            if (_perIp.Count >= MaxTrackedIps)
            {
                // Bound memory: forget the IPs that are not blocked and failed longest ago.
                foreach (var old in _perIp.Where(kv => Remaining(kv.Value) == TimeSpan.Zero)
                             .OrderBy(kv => kv.Value.LastFailure).Take(_perIp.Count - MaxTrackedIps + 1).Select(kv => kv.Key).ToList())
                    _perIp.Remove(old);
            }
            _perIp[ip] = c = new Counter();
        }
        Fail(c, FreeAttemptsPerIp);
        if (totpChecked) Fail(_totp, FreeTotpFailures);
    }

    /// <summary>A successful sign-in clears this IP's counter, and the global 2FA counter when a 2FA code was used.</summary>
    public void RegisterSuccess(string ip, bool viaTotp)
    {
        _perIp.Remove(ip);
        if (viaTotp)
        {
            _totp.Failures = 0;
            _totp.BlockedUntil = null;
        }
    }

    private void Fail(Counter c, int free)
    {
        c.Failures++;
        c.LastFailure = _now();
        if (c.Failures >= free)
        {
            var exponent = Math.Min(c.Failures - free, 10);
            c.BlockedUntil = _now() + TimeSpan.FromTicks(Math.Min(BaseDelay.Ticks << exponent, MaxDelay.Ticks));
        }
    }

    private TimeSpan Remaining(Counter c)
    {
        if (c.BlockedUntil is not { } until) return TimeSpan.Zero;
        var left = until - _now();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}

/// <summary>Pure request checks of the hub (unit-tested in ControllerChecks).</summary>
public static class HubRequestGuards
{
    /// <summary>
    /// Sandbox for every reverse-proxied appliance response: scripts, forms and popups keep working, but
    /// without <c>allow-same-origin</c> the page runs in an opaque origin, so its JavaScript (or an XSS in
    /// the appliance UI) cannot read hub API responses or send the hub's CSRF header to <c>/api</c>.
    /// </summary>
    public const string ProxySandboxPolicy = "sandbox allow-scripts allow-forms allow-popups allow-modals allow-downloads";

    /// <summary>
    /// DNS-rebinding guard: true when the Host header names this PC - localhost / a loopback address, one
    /// of <paramref name="localAddresses"/>, or one of <paramref name="localNames"/> (computer name,
    /// "name.local", FQDN) - with any port. A rebound attacker domain (evil.example -> 192.168.1.20) is refused.
    /// </summary>
    public static bool IsAllowedHost(string? hostHeader, IEnumerable<string> localNames, IEnumerable<IPAddress> localAddresses)
    {
        var host = StripPort(hostHeader);
        if (host is null) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            ip = Normalize(ip);
            return localAddresses.Any(a => Normalize(a).Equals(ip));
        }
        return localNames.Any(n => !string.IsNullOrWhiteSpace(n) && host.Equals(n.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"host:port" / "[v6]:port" / "host" -> host (lower-level parsing, no DNS); null when empty or malformed.</summary>
    public static string? StripPort(string? hostHeader)
    {
        var h = (hostHeader ?? "").Trim();
        if (h.Length == 0) return null;
        if (h[0] == '[')
        {
            var close = h.IndexOf(']');
            if (close < 0) return null;
            var rest = h[(close + 1)..];
            if (rest.Length > 0 && !(rest[0] == ':' && rest[1..].All(char.IsAsciiDigit))) return null;
            return h[..(close + 1)];
        }
        var colon = h.LastIndexOf(':');
        if (colon >= 0)
        {
            if (h.IndexOf(':') != colon) return h; // bare IPv6 without brackets (not valid in Host, parsed as an address)
            if (!h[(colon + 1)..].All(char.IsAsciiDigit)) return null;
            h = h[..colon];
        }
        h = h.TrimEnd('.');
        return h.Length == 0 ? null : h;
    }

    private static IPAddress Normalize(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && ip.ScopeId != 0)
            ip = new IPAddress(ip.GetAddressBytes()); // fe80::1%12 == fe80::1
        return ip;
    }

    /// <summary>This PC's names and unicast addresses (all adapters that are up).</summary>
    public static (List<string> Names, List<IPAddress> Addresses) LocalIdentity()
    {
        var names = new List<string> { Environment.MachineName, Environment.MachineName + ".local" };
        var addrs = new List<IPAddress>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            if (!string.IsNullOrWhiteSpace(props.HostName))
            {
                names.Add(props.HostName);
                if (!string.IsNullOrWhiteSpace(props.DomainName)) names.Add($"{props.HostName}.{props.DomainName}");
            }
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses) addrs.Add(ua.Address);
            }
        }
        catch (NetworkInformationException) { /* names above still work */ }
        return (names, addrs);
    }
}
