using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HomeRms.Shared.Devices;

/// <summary>One IPv4 address of a network adapter of this computer.</summary>
public sealed record AdapterInfo(string Name, IPAddress Address, int PrefixLength, IPAddress? Gateway, bool IsVirtual = false);

/// <summary>One address to probe, and why.</summary>
public sealed record ScanTarget(IPAddress Address, bool IsGateway, string Adapter);

/// <summary>
/// Turns this computer's adapters into the list of LAN addresses to probe: the default gateway first (it is
/// flagged as the router), then every other host of each subnet. Large subnets are capped to the /24 around this
/// computer and the gateway, so a /16 office network is never swept; virtual (Hyper-V, WSL, Docker, VMware,
/// VirtualBox) and link-local adapters are skipped.
/// </summary>
public static class SubnetPlanner
{
    /// <summary>Subnets up to a /22 (1022 hosts) are scanned whole.</summary>
    public const int MaxHostsPerSubnet = 1022;

    private static readonly string[] VirtualMarkers =
        ["hyper-v", "vethernet", "virtualbox", "vmware", "wsl", "docker", "vboxnet", "virbr", "veth", "br-", "loopback", "npcap", "tailscale", "zerotier"];

    public static bool LooksVirtual(string name) =>
        VirtualMarkers.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>The IPv4 adapters that are up (read-only; nothing is sent).</summary>
    public static IReadOnlyList<AdapterInfo> FromSystem()
    {
        var list = new List<AdapterInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                var gateway = props.GatewayAddresses.Select(g => g.Address)
                    .FirstOrDefault(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var prefix = ua.PrefixLength > 0 ? ua.PrefixLength : 24;
                    list.Add(new AdapterInfo(nic.Name, ua.Address, prefix, gateway, LooksVirtual(nic.Name) || LooksVirtual(nic.Description)));
                }
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    private static uint ToUInt(IPAddress a) => BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());
    private static IPAddress FromUInt(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return new IPAddress(b);
    }

    /// <summary>True for addresses that are never scanned: loopback, link-local (169.254/16), multicast, 0/8.</summary>
    public static bool IsUnscannable(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        return b[0] == 0 || b[0] >= 224 || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>Network address and the first / last usable host of a subnet (/31 and /32 have no host range).</summary>
    public static (uint Network, uint First, uint Last)? HostRange(IPAddress address, int prefix)
    {
        if (prefix is < 8 or > 30) return null;
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var net = ToUInt(address) & mask;
        var broadcast = net | ~mask;
        return (net, net + 1, broadcast - 1);
    }

    /// <summary>
    /// The scan list for these adapters: gateways first, then the hosts of each subnet in address order, without
    /// this computer's own addresses and without duplicates. Adapters with a gateway come before the others;
    /// virtual adapters are used only when there is nothing else.
    /// </summary>
    public static IReadOnlyList<ScanTarget> Plan(IEnumerable<AdapterInfo> adapters, int maxHostsPerSubnet = MaxHostsPerSubnet)
    {
        var usable = adapters.Where(a => !IsUnscannable(a.Address) && a.PrefixLength is >= 8 and <= 30).ToList();
        if (usable.Any(a => !a.IsVirtual)) usable = usable.Where(a => !a.IsVirtual).ToList();
        usable = usable.OrderBy(a => a.Gateway is null ? 1 : 0).ToList();

        var own = new HashSet<uint>(adapters.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => ToUInt(a.Address)));
        var seen = new HashSet<uint>();
        var gateways = new List<ScanTarget>();
        var hosts = new List<ScanTarget>();

        foreach (var a in usable)
        {
            if (a.Gateway is { } gw && !IsUnscannable(gw) && !own.Contains(ToUInt(gw)) && seen.Add(ToUInt(gw)))
                gateways.Add(new ScanTarget(gw, true, a.Name));

            var ranges = new List<(uint First, uint Last)>();
            var full = HostRange(a.Address, a.PrefixLength);
            if (full is null) continue;
            if (full.Value.Last - full.Value.First + 1 <= (uint)maxHostsPerSubnet) ranges.Add((full.Value.First, full.Value.Last));
            else
            {
                // Too big to sweep: the /24 around this computer, and the gateway's /24 when it is elsewhere.
                foreach (var center in new[] { a.Address, a.Gateway }.OfType<IPAddress>().Where(c => !IsUnscannable(c)))
                {
                    var r = HostRange(center, 24)!.Value;
                    if (!ranges.Contains((r.First, r.Last))) ranges.Add((r.First, r.Last));
                }
            }

            foreach (var (first, last) in ranges)
                for (var v = first; v <= last && v >= first; v++)
                    if (!own.Contains(v) && seen.Add(v)) hosts.Add(new ScanTarget(FromUInt(v), false, a.Name));
        }
        return [.. gateways, .. hosts];
    }
}
