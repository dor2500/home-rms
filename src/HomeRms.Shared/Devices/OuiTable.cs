using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace HomeRms.Shared.Devices;

/// <summary>
/// MAC address → maker, from a deliberately small built-in subset of the IEEE OUI registry: the makers of home
/// network gear, NAS, cameras, printers and smart-home hardware. A full registry is ~5 MB; the subset is a few KB and
/// only used for nicer names and icons, so an unknown prefix just means "no vendor".
/// Format: one maker per line, <c>Maker: PREFIX PREFIX …</c> (6 hex digits each, separators optional).
/// </summary>
public static partial class OuiTable
{
    private const string BuiltIn = """
        # Network gear
        AVM (FRITZ!Box): 00040E 3CA62F 7CFF4D C02506 2C91AB 3810D5 444E6D E0286D 989BCB 5C4979
        ASUS: 04D9F5 2CFDA1 107B44 1C872C AC220B 38D547 305A3A 50465D 08606E 6045CB 244BFE F02F74 704D7B 9C5C8E B06EBF D850E6 E03F49 A85E45 04421A 0C9D92
        MikroTik: 4C5E0C 64D154 D4CA6D 6C3B6B B869F4 CC2DE0 488F5A E48D8C 744D28 DC2C6E 2CC81B
        Netgear: 00146C 20E52A 9C3DCF A040A0 C03F0E 28C68E 4494FC E0469A 30469A 6CB0CE B07FB9 9CC9EB 80CC9C 94A67E
        TP-Link: 50C7BF 14CC20 98DAC4 6032B1 C006C3 F4F26D 30B5C2 B0BE76 EC086B 54AF97 A0F3C1 E848B8 1C3BF3 98254A 5C628B 3C846A AC84C6 18D6C7 003192 788CB5
        Ubiquiti: 24A43C 44D9E7 687251 788A20 802AA8 B4FBE4 DC9FDB F09FC2 FCECDA E063DA 18E829 7483C2 245A4C 74ACB9 70A741 0418D6 602232 D021F9
        # Storage, servers, virtual machines
        Synology: 001132 9009D0
        QNAP: 00089B 245EBE
        Proxmox: BC2411
        Raspberry Pi: B827EB DCA632 E45F01 D83ADD 2CCF67 28CDC1
        VMware: 005056 000C29
        Microsoft Hyper-V: 00155D
        QEMU / KVM: 525400
        # Cameras
        Hikvision: 4419B6 BCAD28 C056E3 4CBD8F 54C415 1868CB 2857BE A41437 8CE748
        Dahua: 3CEF8C E0508B 9002A9 4C11BF 38AF29 14A78B
        Axis: 00408C ACCC8E B8A44F E82725
        Reolink: EC71DB
        # Printers
        Brother: 008077 30055C 001BA9 3C2AF4
        Canon: 001E8F 888717 180CAC 2C9EFC
        Epson: 0026AB 64EB8C 381A52 AC1826 44D244
        # Smart home and media
        Signify (Philips Hue): 001788 ECB5FA
        Espressif (ESP32 / ESP8266): 240AC4 30AEA4 84CCA8 A4CF12 CC50E3 3C71BF 8CAAB5 246F28 7C9EBD 083AF2 C82B96 5CCF7F 600194 18FE34 ECFABC 483FDA 84F3EB BCDDC2 98F4AB 10521C 40F520 E8DB84 34865D C44F33 94B97E A47B9D
        Google: F4F5D8 F4F5E8 546009 1CF29A 48D6D5 3C5AB4 20DFB9 D86C63 44070B CCF411 6CADF8
        Amazon: 74C246 6854FD 44650D FC65DE 0C47C9 84D6D0 40B4CD F0272D 50F5DA B47C9C A002DC
        Sonos: 000E58 5CAAFD 949F3E 48A6B8 B8E937
        # Power
        APC (Schneider Electric): 00C0B7 282986
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Table = new(() => Parse(BuiltIn));

    /// <summary>Number of prefixes in the built-in subset.</summary>
    public static int Count => Table.Value.Count;

    /// <summary>Parses <c>Maker: PREFIX …</c> lines (comments start with #). Invalid prefixes are skipped.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.LastIndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) continue;
            var vendor = line[..colon].Trim();
            foreach (var token in line[(colon + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var hex = new string(token.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
                if (hex.Length == 6 && token.Count(Uri.IsHexDigit) == 6) map.TryAdd(hex, vendor);
            }
        }
        return map;
    }

    /// <summary>"AA:BB:CC:DD:EE:FF" from any common spelling (dashes, dots, no separators); null when not a MAC.</summary>
    public static string? NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var text = mac.Trim();
        string hex;
        if (CiscoMac().IsMatch(text)) hex = text.Replace(".", "");
        else if (SeparatedMac().IsMatch(text))
            hex = string.Concat(text.Split(':', '-').Select(p => p.PadLeft(2, '0')));
        else if (text.Length == 12 && text.All(Uri.IsHexDigit)) hex = text;
        else return null;
        hex = hex.ToUpperInvariant();
        if (hex.Length != 12 || hex == "000000000000" || hex == "FFFFFFFFFFFF") return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    [GeneratedRegex(@"^[0-9A-Fa-f]{4}\.[0-9A-Fa-f]{4}\.[0-9A-Fa-f]{4}$")] private static partial Regex CiscoMac();
    [GeneratedRegex(@"^[0-9A-Fa-f]{1,2}([:-])[0-9A-Fa-f]{1,2}(\1[0-9A-Fa-f]{1,2}){4}$")] private static partial Regex SeparatedMac();

    /// <summary>
    /// True for a locally administered address (second-lowest bit of the first byte), which phones and laptops use
    /// as a private Wi-Fi address: it has no maker.
    /// </summary>
    public static bool IsRandomized(string mac)
    {
        var n = NormalizeMac(mac);
        return n is not null && (Convert.ToByte(n[..2], 16) & 0x02) != 0;
    }

    /// <summary>The maker for a MAC address, or null when the prefix is not in <paramref name="table"/> (the built-in subset by default).</summary>
    public static string? Lookup(string? mac, IReadOnlyDictionary<string, string>? table = null)
    {
        var n = NormalizeMac(mac);
        if (n is null) return null;
        return (table ?? Table.Value).TryGetValue(n.Replace(":", "")[..6], out var vendor) ? vendor : null;
    }
}

/// <summary>
/// The IPv4 neighbour (ARP) cache, read without sending anything: GetIpNetTable on Windows, /proc/net/arp on Linux.
/// After a port scan every host that answered is in it, so no extra ARP requests are needed.
/// </summary>
public static partial class ArpTable
{
    /// <summary>IPv4 address → "AA:BB:CC:DD:EE:FF" for every resolved neighbour (empty when it cannot be read).</summary>
    public static IReadOnlyDictionary<string, string> Read()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindows();
            if (File.Exists("/proc/net/arp")) return ParseProcNetArp(File.ReadAllText("/proc/net/arp"));
        }
        catch { /* best effort: vendor names are cosmetic */ }
        return new Dictionary<string, string>();
    }

    /// <summary>Parses Linux /proc/net/arp (flags 0x0 = incomplete entries are skipped).</summary>
    public static IReadOnlyDictionary<string, string> ParseProcNetArp(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n').Skip(1))
        {
            var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 4 || cols[2] == "0x0" || !IPAddress.TryParse(cols[0], out _)) continue;
            if (OuiTable.NormalizeMac(cols[3]) is { } mac) map[cols[0]] = mac;
        }
        return map;
    }

    /// <summary>Parses the output of <c>arp -a</c> (Windows "192.168.1.1  aa-bb-…  dynamic" and BSD / macOS "? (192.168.1.1) at a:b:… on en0").</summary>
    public static IReadOnlyDictionary<string, string> ParseArpCommand(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var m = WindowsArpLine().Match(line);
            if (!m.Success) m = BsdArpLine().Match(line);
            if (!m.Success) continue;
            if (OuiTable.NormalizeMac(m.Groups["mac"].Value) is { } mac && !IsMulticastOrBroadcast(m.Groups["ip"].Value)) map[m.Groups["ip"].Value] = mac;
        }
        return map;
    }

    private static bool IsMulticastOrBroadcast(string ip) =>
        !IPAddress.TryParse(ip, out var a) || a.GetAddressBytes() is var b && (b[0] >= 224 || b[3] == 255);

    [GeneratedRegex(@"^(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-fA-F]{2}(?:-[0-9a-fA-F]{2}){5})\s+\w+")] private static partial Regex WindowsArpLine();
    [GeneratedRegex(@"\((?<ip>\d{1,3}(?:\.\d{1,3}){3})\)\s+at\s+(?<mac>[0-9a-fA-F]{1,2}(?::[0-9a-fA-F]{1,2}){5})")] private static partial Regex BsdArpLine();

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public int Index;
        public int PhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] PhysAddr;
        public uint Addr;
        public int Type; // 1 other, 2 invalid, 3 dynamic, 4 static
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

    private static Dictionary<string, string> ReadWindows()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var size = 0;
        _ = GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return map;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buffer, ref size, false) != 0) return map;
            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibIpNetRow>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(buffer + 4 + i * rowSize);
                if (row.Type == 2 || row.PhysAddrLen != 6) continue;
                var ip = new IPAddress(row.Addr);
                if (ip.AddressFamily != AddressFamily.InterNetwork || IsMulticastOrBroadcast(ip.ToString())) continue;
                if (OuiTable.NormalizeMac(Convert.ToHexString(row.PhysAddr, 0, 6)) is { } mac) map[ip.ToString()] = mac;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return map;
    }
}
