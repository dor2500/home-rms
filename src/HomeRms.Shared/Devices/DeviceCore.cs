using System.Text.Json.Serialization;
using HomeRms.Shared.Localization;

namespace HomeRms.Shared.Devices;

/// <summary>What kind of network device a saved or discovered device is (icon, tile colour, Home grouping).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceCategory>))]
public enum DeviceCategory
{
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("router")] Router,
    [JsonStringEnumMemberName("accesspoint")] AccessPoint,
    [JsonStringEnumMemberName("switch")] Switch,
    [JsonStringEnumMemberName("nas")] Nas,
    [JsonStringEnumMemberName("camera")] Camera,
    [JsonStringEnumMemberName("printer")] Printer,
    [JsonStringEnumMemberName("smarthome")] SmartHomeHub,
    [JsonStringEnumMemberName("dnsfilter")] DnsFilter,
    [JsonStringEnumMemberName("hypervisor")] Hypervisor,
    [JsonStringEnumMemberName("ups")] Ups,
    [JsonStringEnumMemberName("media")] Media,
}

/// <summary>Labels and ids for <see cref="DeviceCategory"/>.</summary>
public static class DeviceCategories
{
    public static readonly IReadOnlyList<DeviceCategory> All =
    [
        DeviceCategory.Router, DeviceCategory.AccessPoint, DeviceCategory.Switch, DeviceCategory.Nas, DeviceCategory.Camera,
        DeviceCategory.Printer, DeviceCategory.SmartHomeHub, DeviceCategory.DnsFilter, DeviceCategory.Hypervisor,
        DeviceCategory.Ups, DeviceCategory.Media, DeviceCategory.Unknown,
    ];

    /// <summary>Translated display name ("Router / gateway").</summary>
    public static string DisplayName(DeviceCategory c) => c switch
    {
        DeviceCategory.Router => L.T("Router / gateway"),
        DeviceCategory.AccessPoint => L.T("Access point / mesh"),
        DeviceCategory.Switch => L.T("Network switch"),
        DeviceCategory.Nas => L.T("NAS / storage"),
        DeviceCategory.Camera => L.T("Camera / NVR"),
        DeviceCategory.Printer => L.T("Printer"),
        DeviceCategory.SmartHomeHub => L.T("Smart-home hub"),
        DeviceCategory.DnsFilter => L.T("DNS filter (Pi-hole / AdGuard)"),
        DeviceCategory.Hypervisor => L.T("Server / hypervisor"),
        DeviceCategory.Ups => L.T("UPS / power"),
        DeviceCategory.Media => L.T("Media / streaming"),
        _ => L.T("Web device"),
    };

    /// <summary>Stable id used in JSON and on the command line ("router", "nas"…).</summary>
    public static string Id(DeviceCategory c) => c switch
    {
        DeviceCategory.Router => "router",
        DeviceCategory.AccessPoint => "accesspoint",
        DeviceCategory.Switch => "switch",
        DeviceCategory.Nas => "nas",
        DeviceCategory.Camera => "camera",
        DeviceCategory.Printer => "printer",
        DeviceCategory.SmartHomeHub => "smarthome",
        DeviceCategory.DnsFilter => "dnsfilter",
        DeviceCategory.Hypervisor => "hypervisor",
        DeviceCategory.Ups => "ups",
        DeviceCategory.Media => "media",
        _ => "unknown",
    };

    public static DeviceCategory FromId(string? id) =>
        All.FirstOrDefault(c => string.Equals(Id(c), id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The web ports probed on every host. 7443, the Home RMS agent port, is deliberately not one of them: agents are
/// found by the agent discovery, not as web devices.
/// </summary>
public static class WebPorts
{
    public static readonly IReadOnlyList<int> Default = [80, 443, 8080, 8443, 8000, 8123, 5000, 5001, 8006, 9000, 81, 8081, 8008, 8888, 9443];

    /// <summary>Ports that normally speak TLS (tried as https first).</summary>
    public static bool PrefersHttps(int port) => port is 443 or 8443 or 5001 or 8006 or 9443;

    /// <summary>Lower is better: the port most likely to be the admin page for a device that has several open.</summary>
    public static int AdminRank(int port) => port switch
    {
        8123 => 0,  // Home Assistant
        8006 => 1,  // Proxmox VE
        5001 => 2,  // Synology / QNAP over https
        443 => 3,
        80 => 4,
        5000 => 5,
        8443 => 6,
        8080 => 7,
        9443 => 8,
        _ => 20 + port % 1000,
    };

    /// <summary>"http://192.168.1.1" / "https://192.168.1.10:5001" (IPv6 literals in brackets, default ports dropped).</summary>
    public static string BuildUrl(string host, int port, bool https)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        var scheme = https ? "https" : "http";
        return (https && port == 443) || (!https && port == 80) ? $"{scheme}://{h}/" : $"{scheme}://{h}:{port}/";
    }
}
