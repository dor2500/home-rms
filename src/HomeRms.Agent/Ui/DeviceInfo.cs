using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace HomeRms.Agent.Ui;

/// <summary>Display-only facts about this PC for the "This device" card (never used for authorization).</summary>
internal static class DeviceInfo
{
    /// <summary>The LAN address a Controller should dial ("192.168.1.122:7443"), preferring adapters with a gateway.</summary>
    public static string LanAddress(int port)
    {
        try
        {
            var best = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => (Props: n.GetIPProperties(), Nic: n))
                .SelectMany(x => x.Props.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    .Select(a => (Address: a.Address.ToString(), HasGateway: x.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))))
                .OrderByDescending(a => a.HasGateway)
                .Select(a => a.Address)
                .FirstOrDefault();
            if (best is not null) return $"{best}:{port}";
        }
        catch { }
        return $"{Environment.MachineName}:{port}";
    }

    /// <summary>
    /// A short, stable device ID for reading out over the phone ("482 913 057"), derived from the Windows
    /// MachineGuid (falls back to the computer name). It identifies the PC to a person; it grants nothing.
    /// </summary>
    public static string DeviceId()
    {
        string seed;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            seed = key?.GetValue("MachineGuid") as string ?? Environment.MachineName;
        }
        catch { seed = Environment.MachineName; }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("HomeRMS-device:" + seed));
        var n = BitConverter.ToUInt32(hash, 0) % 1_000_000_000u;
        var digits = n.ToString("D9", System.Globalization.CultureInfo.InvariantCulture);
        return $"{digits[..3]} {digits[3..6]} {digits[6..]}";
    }

    /// <summary>"3FA19C42…" → "3F:A1:9C:42 …" split over two lines for the paired-Controller card.</summary>
    public static string FormatFingerprint(string sha256)
    {
        var hex = new string(sha256.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length < 2) return sha256;
        var pairs = Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)).ToArray();
        var half = (pairs.Length + 1) / 2;
        return string.Join(":", pairs.Take(half)) + Environment.NewLine + string.Join(":", pairs.Skip(half));
    }
}
