using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Android.Content;
using Android.Net;

namespace HomeRms.Mobile.Android;

public enum ProbeStatus { Console, NotConsole, Unreachable }

public readonly record struct ProbeResult(ProbeStatus Status, bool AuthRequired);

/// <summary>The local IPv4 subnet to scan, e.g. 192.168.1.0/24 (own address excluded).</summary>
public sealed record ScanRange(string Label, IReadOnlyList<IPAddress> Hosts);

/// <summary>
/// Finds Home RMS consoles on the phone's current LAN by probing <c>GET /api/auth/status</c> on port 7480.
/// That route is the one unauthenticated JSON endpoint of the hub, and every hub response carries an
/// <c>X-HomeRms-Relay: CentralHub/...</c> header, so a random web server on :7480 is not mistaken for one.
/// No credentials or cookies are ever sent while probing.
/// </summary>
public static class HubDiscovery
{
    private const int MaxParallel = 48;

    public static ScanRange? GetLocalRange(Context context)
    {
        var (ip, prefix) = FromConnectivityManager(context) ?? FromNetworkInterfaces() ?? (null!, 0);
        if (ip is null) return null;

        // Very large subnets (e.g. /16) would take minutes: scan the /24 around us instead.
        if (prefix < 22) prefix = 24;
        if (prefix > 30) return null;

        var own = BitConverterBigEndian(ip.GetAddressBytes());
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var network = own & mask;
        var broadcast = network | ~mask;

        var hosts = new List<IPAddress>();
        for (var a = network + 1; a < broadcast; a++)
        {
            if (a == own) continue;
            hosts.Add(new IPAddress([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]));
        }
        var netIp = new IPAddress([(byte)(network >> 24), (byte)(network >> 16), (byte)(network >> 8), (byte)network]);
        return new ScanRange($"{netIp}/{prefix}", hosts);
    }

    public static async Task ScanAsync(ScanRange range, Action<int> onProgress, Action<HubAddress, bool> onFound, CancellationToken ct)
    {
        using var http = CreateProbeClient(TimeSpan.FromMilliseconds(1200));
        using var gate = new SemaphoreSlim(MaxParallel);
        var done = 0;

        var tasks = range.Hosts.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var address = HubAddress.FromEndpoint(ip, HubAddress.DefaultPort);
                var result = await ProbeAsync(http, address, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                if (result.Status == ProbeStatus.Console) onFound(address, result.AuthRequired);
            }
            finally
            {
                gate.Release();
                onProgress(Interlocked.Increment(ref done));
            }
        });

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public static async Task<ProbeResult> ProbeAsync(HubAddress address, TimeSpan timeout, CancellationToken ct)
    {
        using var http = CreateProbeClient(timeout);
        return await ProbeAsync(http, address, timeout, ct).ConfigureAwait(false);
    }

    private static async Task<ProbeResult> ProbeAsync(HttpClient http, HubAddress address, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, address.BaseUrl + "/api/auth/status");
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            var relayHeader = res.Headers.TryGetValues("X-HomeRms-Relay", out var v) && v.Any(h => h.StartsWith("CentralHub", StringComparison.OrdinalIgnoreCase));
            if (!res.IsSuccessStatusCode) return new(relayHeader ? ProbeStatus.Console : ProbeStatus.NotConsole, true);

            var body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (body.Length > 4096) return new(relayHeader ? ProbeStatus.Console : ProbeStatus.NotConsole, true);
            using var doc = JsonDocument.Parse(body);
            var hasShape = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("required", out _);
            var required = !hasShape || doc.RootElement.GetProperty("required").ValueKind != JsonValueKind.False;
            return new(relayHeader || hasShape ? ProbeStatus.Console : ProbeStatus.NotConsole, required);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (JsonException) { return new(ProbeStatus.NotConsole, true); }
        catch { return new(ProbeStatus.Unreachable, true); }
    }

    private static HttpClient CreateProbeClient(TimeSpan connectTimeout) =>
        new(new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromSeconds(10),
        })
        { Timeout = Timeout.InfiniteTimeSpan };

    private static (IPAddress, int)? FromConnectivityManager(Context context)
    {
        try
        {
            var cm = (ConnectivityManager?)context.GetSystemService(Context.ConnectivityService);
            var net = cm?.ActiveNetwork;
            if (cm is null || net is null) return null;
            var caps = cm.GetNetworkCapabilities(net);
            var lan = caps is not null && (caps.HasTransport(TransportType.Wifi) || caps.HasTransport(TransportType.Ethernet));
            if (!lan) return null;

            var lp = cm.GetLinkProperties(net);
            if (lp is null) return null;
            foreach (var la in lp.LinkAddresses)
            {
                if (la.Address is Java.Net.Inet4Address v4 && v4.GetAddress() is { Length: 4 } raw)
                {
                    var ip = new IPAddress(raw.Select(b => (byte)b).ToArray());
                    if (!IPAddress.IsLoopback(ip) && LanPolicy.IsPrivate(ip)) return (ip, la.PrefixLength);
                }
            }
        }
        catch { /* fall back to managed enumeration */ }
        return null;
    }

    private static (IPAddress, int)? FromNetworkInterfaces()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (!(ni.Name.StartsWith("wlan", StringComparison.Ordinal) || ni.Name.StartsWith("eth", StringComparison.Ordinal))) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !LanPolicy.IsPrivate(ua.Address) || IPAddress.IsLoopback(ua.Address)) continue;
                    var prefix = ua.PrefixLength > 0 ? ua.PrefixLength : 24;
                    return (ua.Address, prefix);
                }
            }
        }
        catch { }
        return null;
    }

    private static uint BitConverterBigEndian(byte[] b) => (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
}
