using System.Text.RegularExpressions;

namespace HomeRms.Shared.Devices;

/// <summary>What one HTTP GET of a landing page returned (status, title, Server header, auth realm, the start of the body).</summary>
public sealed record HttpProbe(int Port, bool Https, int Status, string? Title = null, string? Server = null, string? Realm = null,
    string? Body = null, string? FinalUrl = null);

/// <summary>Everything discovery learned about one host.</summary>
public sealed record DeviceEvidence
{
    public required string Host { get; init; }
    public bool IsGateway { get; init; }
    public IReadOnlyList<int> OpenPorts { get; init; } = [];
    public IReadOnlyList<HttpProbe> Http { get; init; } = [];
    public UpnpInfo? Upnp { get; init; }
    public string? SsdpServer { get; init; }
    public IReadOnlyList<MdnsService> Mdns { get; init; } = [];
    public string? Mac { get; init; }
    /// <summary>Maker from the MAC prefix (<see cref="OuiTable"/>), when known.</summary>
    public string? Vendor { get; init; }
}

/// <summary>The verdict: category, maker, product (the software or line: "Synology DSM", "Pi-hole"), model and a suggested name and URL.</summary>
public sealed record DeviceClassification(DeviceCategory Category, string? Brand, string? Product, string? Model, string? Name, string? Url, int Score);

/// <summary>
/// Classifies a network device from passive, read-only evidence: HTTP landing page titles, Server headers and
/// auth realms, UPnP descriptions, mDNS service types / TXT records, the MAC vendor and whether the host is the
/// default gateway. Each matching rule adds its weight to a category; the strongest category wins and the strongest
/// product / brand rule names it. Pure function, no network access.
/// </summary>
public static partial class DeviceFingerprint
{
    private enum Field { Title, Server, Realm, Body, Upnp, UpnpType, MdnsType, Txt, Vendor, Port }

    private sealed record Rule(Field Field, Regex Pattern, DeviceCategory Category, int Weight, string? Brand = null, string? Product = null);

    private static Rule R(Field f, string pattern, DeviceCategory c, int w, string? brand = null, string? product = null) =>
        new(f, new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), c, w, brand, product);

    // Title-ish fields: page title, auth realm and UPnP names are checked together by the TRU helper.
    private static IEnumerable<Rule> TRU(string pattern, DeviceCategory c, int w, string? brand = null, string? product = null) =>
        [R(Field.Title, pattern, c, w, brand, product), R(Field.Realm, pattern, c, w, brand, product), R(Field.Upnp, pattern, c, w, brand, product)];

    private static readonly IReadOnlyList<Rule> Rules = BuildRules();

    private static List<Rule> BuildRules()
    {
        const DeviceCategory hub = DeviceCategory.SmartHomeHub, nas = DeviceCategory.Nas, cam = DeviceCategory.Camera, prn = DeviceCategory.Printer,
            rtr = DeviceCategory.Router, ap = DeviceCategory.AccessPoint, sw = DeviceCategory.Switch, dns = DeviceCategory.DnsFilter,
            hv = DeviceCategory.Hypervisor, ups = DeviceCategory.Ups, media = DeviceCategory.Media;
        var r = new List<Rule>();

        // ---- Smart-home hubs ----
        r.AddRange(TRU(@"home assistant", hub, 12, "Home Assistant", "Home Assistant"));
        r.Add(R(Field.Body, @"home-assistant|<ha-launch-screen|hass-frontend", hub, 10, "Home Assistant", "Home Assistant"));
        r.Add(R(Field.MdnsType, @"^_home-assistant\._tcp$", hub, 14, "Home Assistant", "Home Assistant"));
        r.Add(R(Field.Port, @"^8123$", hub, 3));
        r.AddRange(TRU(@"hubitat", hub, 12, "Hubitat", "Hubitat Elevation"));
        r.AddRange(TRU(@"\bhomey\b", hub, 10, "Athom", "Homey"));
        r.AddRange(TRU(@"philips hue|hue bridge", hub, 12, "Philips Hue", "Hue Bridge"));
        r.Add(R(Field.MdnsType, @"^_hue\._tcp$", hub, 12, "Philips Hue", "Hue Bridge"));
        r.AddRange(TRU(@"\bshelly", hub, 10, "Shelly", "Shelly"));
        r.Add(R(Field.MdnsType, @"^_shelly\._tcp$", hub, 12, "Shelly", "Shelly"));
        r.AddRange(TRU(@"tasmota", hub, 10, "Tasmota", "Tasmota"));
        r.Add(R(Field.Body, @"tasmota", hub, 8, "Tasmota", "Tasmota"));
        r.Add(R(Field.MdnsType, @"^_esphomelib\._tcp$", hub, 12, "ESPHome", "ESPHome"));
        r.AddRange(TRU(@"esphome", hub, 10, "ESPHome", "ESPHome"));
        r.AddRange(TRU(@"openhab", hub, 10, "openHAB", "openHAB"));
        r.AddRange(TRU(@"homebridge", hub, 10, "Homebridge", "Homebridge"));
        r.AddRange(TRU(@"zigbee2mqtt", hub, 10, "Zigbee2MQTT", "Zigbee2MQTT"));
        r.AddRange(TRU(@"smartthings", hub, 8, "Samsung", "SmartThings"));
        r.Add(R(Field.MdnsType, @"^_hap\._tcp$", hub, 3));
        r.Add(R(Field.Vendor, @"signify|philips", hub, 5, "Philips Hue"));
        r.Add(R(Field.Vendor, @"espressif", hub, 2));

        // ---- DNS filters ----
        r.AddRange(TRU(@"pi-hole|pihole", dns, 14, "Pi-hole", "Pi-hole"));
        r.Add(R(Field.Body, @"pi-hole|pihole", dns, 10, "Pi-hole", "Pi-hole"));
        r.AddRange(TRU(@"adguard home", dns, 14, "AdGuard", "AdGuard Home"));
        r.Add(R(Field.Body, @"adguard home", dns, 8, "AdGuard", "AdGuard Home"));
        r.AddRange(TRU(@"technitium dns", dns, 12, "Technitium", "Technitium DNS"));

        // ---- Servers and hypervisors ----
        r.AddRange(TRU(@"proxmox", hv, 14, "Proxmox", "Proxmox VE"));
        r.Add(R(Field.Body, @"proxmox|pve-manager", hv, 10, "Proxmox", "Proxmox VE"));
        r.Add(R(Field.Server, @"pve-api-daemon", hv, 14, "Proxmox", "Proxmox VE"));
        r.Add(R(Field.Port, @"^8006$", hv, 3));
        r.AddRange(TRU(@"vmware esxi|esxi host", hv, 14, "VMware", "VMware ESXi"));
        r.AddRange(TRU(@"portainer", hv, 10, "Portainer", "Portainer"));
        r.AddRange(TRU(@"cockpit", hv, 8, null, "Cockpit"));
        r.AddRange(TRU(@"webmin", hv, 8, null, "Webmin"));

        // ---- NAS ----
        r.AddRange(TRU(@"synology router|\bsrm\b", rtr, 16, "Synology", "Synology SRM"));
        r.AddRange(TRU(@"synology|diskstation|rackstation", nas, 12, "Synology", "Synology DSM"));
        r.Add(R(Field.Body, @"synology|syno_", nas, 8, "Synology", "Synology DSM"));
        r.Add(R(Field.Vendor, @"synology", nas, 6, "Synology"));
        r.Add(R(Field.Txt, @"vendor=synology", nas, 10, "Synology", "Synology DSM"));
        r.AddRange(TRU(@"qnap|\bqts\b|quts", nas, 12, "QNAP", "QNAP QTS"));
        r.Add(R(Field.Vendor, @"qnap", nas, 6, "QNAP"));
        r.AddRange(TRU(@"truenas|freenas", nas, 14, "iXsystems", "TrueNAS"));
        r.AddRange(TRU(@"unraid", nas, 14, "Lime Technology", "Unraid"));
        r.AddRange(TRU(@"openmediavault", nas, 14, null, "OpenMediaVault"));
        r.AddRange(TRU(@"my ?cloud|wd ?nas|western digital", nas, 8, "Western Digital", "WD My Cloud"));
        r.AddRange(TRU(@"asustor", nas, 12, "ASUSTOR", "ASUSTOR ADM"));
        r.AddRange(TRU(@"terramaster|\btos\b", nas, 10, "TerraMaster", "TerraMaster TOS"));
        r.AddRange(TRU(@"readynas", nas, 12, "Netgear", "ReadyNAS"));
        r.Add(R(Field.MdnsType, @"^_(afpovertcp|smb)\._tcp$", nas, 2));
        r.Add(R(Field.Txt, @"model=(xserve|rackmac|timecapsule)", nas, 4));

        // ---- Cameras / NVRs ----
        r.AddRange(TRU(@"hikvision|hik-?connect", cam, 12, "Hikvision", "Hikvision"));
        r.Add(R(Field.Server, @"hikvision|app-webs|dnvrs-webs|dvrdvs-webs", cam, 12, "Hikvision", "Hikvision"));
        r.Add(R(Field.Body, @"hikvision|webcomponents", cam, 6, "Hikvision", "Hikvision"));
        r.Add(R(Field.Vendor, @"hikvision", cam, 6, "Hikvision"));
        r.AddRange(TRU(@"dahua", cam, 12, "Dahua", "Dahua"));
        r.Add(R(Field.Vendor, @"dahua", cam, 6, "Dahua"));
        r.AddRange(TRU(@"reolink", cam, 12, "Reolink", "Reolink"));
        r.Add(R(Field.Vendor, @"reolink", cam, 6, "Reolink"));
        r.AddRange(TRU(@"axis (communications|camera|network)|\baxis\b.*(camera|video)", cam, 12, "Axis", "Axis"));
        r.Add(R(Field.MdnsType, @"^_axis-video\._tcp$", cam, 12, "Axis", "Axis"));
        r.Add(R(Field.Vendor, @"^axis", cam, 6, "Axis"));
        r.AddRange(TRU(@"amcrest", cam, 12, "Amcrest", "Amcrest"));
        r.AddRange(TRU(@"foscam", cam, 12, "Foscam", "Foscam"));
        r.AddRange(TRU(@"unifi protect|\bunvr\b", cam, 14, "Ubiquiti", "UniFi Protect"));
        r.AddRange(TRU(@"blue ?iris", cam, 12, null, "Blue Iris"));
        r.AddRange(TRU(@"frigate", cam, 12, null, "Frigate NVR"));
        r.AddRange(TRU(@"ip ?camera|network camera|netcam|webcam|\bnvr\b|\bdvr\b|surveillance", cam, 6));
        r.Add(R(Field.MdnsType, @"^_rtsp\._tcp$", cam, 3));

        // ---- Printers ----
        r.Add(R(Field.MdnsType, @"^_(ipp|ipps|printer|pdl-datastream)\._tcp$", prn, 10));
        r.Add(R(Field.UpnpType, @":printer:", prn, 10));
        r.AddRange(TRU(@"laserjet|officejet|deskjet|hp envy|hp smart tank|designjet|pagewide", prn, 12, "HP", "HP printer"));
        r.Add(R(Field.Title, @"embedded web server|\bhp ews\b", prn, 6, "HP", "HP printer"));
        r.AddRange(TRU(@"brother (hl|mfc|dcp)|brother printer", prn, 12, "Brother", "Brother printer"));
        r.Add(R(Field.Vendor, @"brother", prn, 5, "Brother"));
        r.AddRange(TRU(@"canon.*(remote ui|pixma|imagerunner|maxify|i-sensys|lbp|mf\d)|remote ui", prn, 10, "Canon", "Canon printer"));
        r.Add(R(Field.Vendor, @"canon", prn, 4, "Canon"));
        r.AddRange(TRU(@"epson|ecotank|workforce", prn, 10, "Epson", "Epson printer"));
        r.Add(R(Field.Vendor, @"epson", prn, 5, "Epson"));
        r.AddRange(TRU(@"xerox|versalink|altalink|workcentre", prn, 12, "Xerox", "Xerox printer"));
        r.AddRange(TRU(@"kyocera|command center", prn, 10, "Kyocera", "Kyocera printer"));
        r.AddRange(TRU(@"lexmark", prn, 12, "Lexmark", "Lexmark printer"));
        r.AddRange(TRU(@"ricoh|web image monitor", prn, 10, "Ricoh", "Ricoh printer"));
        r.AddRange(TRU(@"syncthru", prn, 10, "Samsung", "Samsung printer"));
        r.AddRange(TRU(@"\bcups\b", prn, 8, null, "CUPS print server"));
        r.Add(R(Field.Server, @"\bcups\b", prn, 8, null, "CUPS print server"));
        r.AddRange(TRU(@"octoprint", prn, 12, null, "OctoPrint"));
        r.AddRange(TRU(@"\bprinter\b", prn, 5));

        // ---- UPS / power ----
        r.AddRange(TRU(@"network management card|powerchute|\bapc\b", ups, 12, "APC", "APC Network Management Card"));
        r.Add(R(Field.Vendor, @"^apc", ups, 6, "APC"));
        r.AddRange(TRU(@"cyberpower|powerpanel", ups, 12, "CyberPower", "CyberPower"));
        r.AddRange(TRU(@"eaton|network-m2", ups, 10, "Eaton", "Eaton"));
        r.AddRange(TRU(@"network ups tools|\bnut\b|\bups\b", ups, 6, null, "UPS"));

        // ---- Switches ----
        r.AddRange(TRU(@"managed switch|smart switch|easy smart|prosafe|\btl-sg\d|\bgs\d{3}|\bjgs\d|swos", sw, 10));

        // ---- Access points and mesh ----
        r.Add(R(Field.UpnpType, @"wlanaccesspoint", ap, 8));
        r.AddRange(TRU(@"\bdeco\b", ap, 10, "TP-Link", "Deco"));
        r.AddRange(TRU(@"omada|\beap\d{3}", ap, 10, "TP-Link", "Omada"));
        r.AddRange(TRU(@"\borbi\b", ap, 10, "Netgear", "Orbi"));
        r.AddRange(TRU(@"\beero\b", ap, 10, "eero", "eero"));
        r.AddRange(TRU(@"google wifi|nest wifi", ap, 10, "Google", "Nest Wifi"));
        r.AddRange(TRU(@"unifi network|\bunifi\b", ap, 6, "Ubiquiti", "UniFi"));
        r.AddRange(TRU(@"access point|range extender|repeater|\bextender\b", ap, 6));
        r.Add(R(Field.Vendor, @"ubiquiti", ap, 3, "Ubiquiti"));

        // ---- Routers / gateways ----
        r.Add(R(Field.UpnpType, @"internetgatewaydevice|wandevice", rtr, 8));
        r.AddRange(TRU(@"dream machine|\budm\b|unifi os|cloud gateway|edgerouter|edgeos", rtr, 12, "Ubiquiti", "UniFi OS"));
        r.AddRange(TRU(@"fritz!?box|fritz", rtr, 14, "AVM", "FRITZ!Box"));
        r.Add(R(Field.Vendor, @"^avm", rtr, 6, "AVM"));
        r.AddRange(TRU(@"asuswrt|asus router|\brt-a[cx]\d|\bgt-a[cx]\d|zenwifi|\btuf-ax", rtr, 12, "ASUS", "ASUSWRT"));
        r.AddRange(TRU(@"routeros|mikrotik|webfig", rtr, 12, "MikroTik", "RouterOS"));
        r.Add(R(Field.Vendor, @"mikrotik", rtr, 5, "MikroTik"));
        r.AddRange(TRU(@"openwrt|\bluci\b", rtr, 12, null, "OpenWrt"));
        r.Add(R(Field.Body, @"/cgi-bin/luci", rtr, 6, null, "OpenWrt"));
        r.AddRange(TRU(@"pfsense", rtr, 14, "Netgate", "pfSense"));
        r.AddRange(TRU(@"opnsense", rtr, 14, "Deciso", "OPNsense"));
        r.AddRange(TRU(@"dd-wrt", rtr, 12, null, "DD-WRT"));
        r.AddRange(TRU(@"draytek|vigor", rtr, 12, "DrayTek", "Vigor"));
        r.AddRange(TRU(@"\barcher\b|tp-?link.*router", rtr, 10, "TP-Link", "Archer"));
        r.AddRange(TRU(@"nighthawk|routerlogin|netgear router", rtr, 10, "Netgear", "Nighthawk"));
        r.AddRange(TRU(@"linksys|smart wi-?fi", rtr, 10, "Linksys", "Linksys"));
        r.AddRange(TRU(@"sagemcom|technicolor|arris|zte|huawei|nokia|askey|sercomm|zyxel|altice|\bmeo\b", rtr, 6));
        r.AddRange(TRU(@"bezeq|\bbe router|hot ?(box|fiber)|cellcom|partner|113 ?fiber", rtr, 8));
        r.AddRange(TRU(@"\brouter\b|gateway|\bmodem\b|\bont\b|\bwi-?fi\b", rtr, 4));

        // ---- Media / streaming ----
        r.AddRange(TRU(@"\bplex\b", media, 12, "Plex", "Plex Media Server"));
        r.AddRange(TRU(@"jellyfin", media, 12, "Jellyfin", "Jellyfin"));
        r.AddRange(TRU(@"\bemby\b", media, 12, "Emby", "Emby"));
        r.AddRange(TRU(@"\bkodi\b", media, 10, "Kodi", "Kodi"));
        r.Add(R(Field.MdnsType, @"^_googlecast\._tcp$", media, 10, "Google", "Google Cast"));
        r.Add(R(Field.Server, @"airtunes", media, 8, "Apple", "AirPlay receiver"));
        r.AddRange(TRU(@"\bsonos\b", media, 10, "Sonos", "Sonos"));
        r.Add(R(Field.Vendor, @"sonos", media, 5, "Sonos"));
        r.Add(R(Field.Vendor, @"^google|^amazon", media, 2));

        // ---- Makers only (no category) ----
        foreach (var (pattern, brand) in new[]
                 {
                     (@"tp-?link", "TP-Link"), (@"netgear", "Netgear"), (@"\basus\b", "ASUS"), (@"ubiquiti|unifi", "Ubiquiti"),
                     (@"d-?link", "D-Link"), (@"tenda", "Tenda"), (@"xiaomi|\bmi router", "Xiaomi"), (@"huawei", "Huawei"), (@"zyxel", "Zyxel"),
                 })
            r.AddRange(TRU(pattern, DeviceCategory.Unknown, 1, brand));
        return r;
    }

    private static readonly Dictionary<string, string> VendorBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Signify (Philips Hue)"] = "Philips Hue", ["APC (Schneider Electric)"] = "APC", ["AVM (FRITZ!Box)"] = "AVM",
        ["Espressif (ESP32 / ESP8266)"] = "Espressif",
    };

    [GeneratedRegex(@"^\(?(.+?)\)?$")] private static partial Regex Parens();

    /// <summary>Classifies the evidence. The default gateway leans towards Router unless a strong product rule says otherwise.</summary>
    public static DeviceClassification Classify(DeviceEvidence e)
    {
        var titles = e.Http.Select(h => h.Title).OfType<string>().ToList();
        var servers = e.Http.Select(h => h.Server).Append(e.SsdpServer).OfType<string>().ToList();
        var realms = e.Http.Select(h => h.Realm).OfType<string>().ToList();
        var bodies = e.Http.Select(h => h.Body).OfType<string>().ToList();
        var upnp = e.Upnp is { } u
            ? new[] { u.FriendlyName, u.Manufacturer, u.ModelName, u.ModelNumber, u.ModelDescription }.OfType<string>().ToList()
            : [];
        var upnpType = e.Upnp?.DeviceType is { } dt ? new List<string> { dt } : [];
        var mdnsTypes = e.Mdns.Select(m => m.ServiceType).Distinct().ToList();
        var txt = e.Mdns.SelectMany(m => m.Txt ?? new Dictionary<string, string>()).Select(kv => $"{kv.Key}={kv.Value}").ToList();
        var vendor = e.Vendor is null ? [] : new List<string> { e.Vendor };
        var ports = e.OpenPorts.Select(p => p.ToString()).ToList();

        IReadOnlyList<string> Values(Field f) => f switch
        {
            Field.Title => titles, Field.Server => servers, Field.Realm => realms, Field.Body => bodies, Field.Upnp => upnp,
            Field.UpnpType => upnpType, Field.MdnsType => mdnsTypes, Field.Txt => txt, Field.Vendor => vendor, _ => ports,
        };

        var scores = new Dictionary<DeviceCategory, int>();
        var matched = new List<Rule>();
        var counted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in Rules)
        {
            if (!Values(rule.Field).Any(v => rule.Pattern.IsMatch(v))) continue;
            matched.Add(rule);
            // The title, realm and UPnP variants of one pattern (TRU) count once
            var key = rule.Field is Field.Title or Field.Realm or Field.Upnp ? $"tru|{rule.Pattern}|{rule.Category}" : $"{rule.Field}|{rule.Pattern}|{rule.Category}";
            if (rule.Category != DeviceCategory.Unknown && counted.Add(key)) scores[rule.Category] = scores.GetValueOrDefault(rule.Category) + rule.Weight;
        }
        if (e.IsGateway) scores[DeviceCategory.Router] = scores.GetValueOrDefault(DeviceCategory.Router) + 7;

        var category = DeviceCategory.Unknown;
        var score = 0;
        foreach (var (cat, points) in scores)
            if (points > score) (category, score) = (cat, points);
        // A mesh node or switch that is also the default gateway is the router
        if (e.IsGateway && category is DeviceCategory.AccessPoint or DeviceCategory.Switch or DeviceCategory.Unknown) category = DeviceCategory.Router;
        // A router-like box that is not the gateway, without a strong router match, is an access point / mesh node / extender
        else if (!e.IsGateway && category == DeviceCategory.Router && score < 12) category = DeviceCategory.AccessPoint;

        // Product only when it belongs to the winning category (a router page mentioning "Synology" stays a router)
        var product = matched.Where(r => r.Product is not null && r.Category == category).MaxBy(r => r.Weight)?.Product;
        var brand = matched.Where(r => r.Brand is not null && (r.Category == category || r.Category == DeviceCategory.Unknown || r.Field == Field.Vendor))
                        .MaxBy(r => r.Weight)?.Brand
                    ?? CleanManufacturer(e.Upnp?.Manufacturer)
                    ?? (e.Vendor is { } v ? VendorBrands.GetValueOrDefault(v, v) : null);

        // A UPnP description that names another product (the Plex server on a Pi-hole box) does not describe the device
        var upnpRelevant = !matched.Any(r => r.Field == Field.Upnp && r.Product is not null && r.Category != category && r.Category != DeviceCategory.Unknown)
                           || matched.Any(r => r.Field == Field.Upnp && r.Category == category);
        var evidence = upnpRelevant ? e : e with { Upnp = null };
        var model = ModelOf(evidence);
        return new DeviceClassification(category, brand, product, model, NameOf(evidence, product, model, brand), UrlOf(e, product), score);
    }

    private static string? CleanManufacturer(string? m)
    {
        if (string.IsNullOrWhiteSpace(m)) return null;
        var t = Regex.Replace(m, @"\s*(,?\s*(inc|ltd|llc|corp|corporation|co|gmbh|s\.?a|b\.?v)\.?)+\s*$", "", RegexOptions.IgnoreCase).Trim();
        return t.Length is 0 or > 40 ? null : t;
    }

    private static string? ModelOf(DeviceEvidence e)
    {
        if (e.Upnp is { ModelName: { } mn })
        {
            var number = e.Upnp.ModelNumber;
            return number is not null && !mn.Contains(number, StringComparison.OrdinalIgnoreCase) && number.Length <= 24 ? $"{mn} {number}" : mn;
        }
        foreach (var key in new[] { "model", "md", "ty", "product", "usb_MDL" })
            foreach (var m in e.Mdns)
                if (m.TxtValue(key) is { Length: > 0 and <= 60 } v && !IgnoredModels.Contains(v))
                    return Parens().Match(v).Groups[1].Value.Trim();
        return null;
    }

    /// <summary>TXT "model" values that name a file-sharing personality, not the hardware.</summary>
    private static readonly HashSet<string> IgnoredModels = new(StringComparer.OrdinalIgnoreCase) { "Xserve", "RackMac", "MacSamba", "TimeCapsule" };

    private static readonly string[] GenericNames = ["index", "login", "log in", "sign in", "home", "web", "welcome", "loading", "redirect", "document", "untitled", "main", "default"];
    private static readonly string[] GenericWords = ["error", "not found", "forbidden", "filtered", "unauthorized", "access denied", "wps access point", "302 found", "moved"];

    /// <summary>A title / friendly name that says nothing about the device ("Login", "Error!", "WPS Access Point").</summary>
    public static bool IsGenericName(string name)
    {
        var t = name.Trim().TrimEnd('!', '.', ' ').ToLowerInvariant();
        return t.Length < 3 || GenericNames.Contains(t) || GenericWords.Any(w => t.Contains(w)) || t.All(c => char.IsDigit(c) || c == ' ');
    }

    private static string? NameOf(DeviceEvidence e, string? product, string? model, string? brand)
    {
        if (e.Upnp?.FriendlyName is { Length: > 0 and <= 60 } fn && !IsGenericName(fn)) return fn;
        foreach (var m in e.Mdns)
        {
            if (m.TxtValue("location_name") is { Length: > 0 } loc) return loc; // Home Assistant
            if (m.TxtValue("fn") is { Length: > 0 } castName) return castName;   // Google Cast
        }
        var instance = e.Mdns.Select(m => m.Instance).FirstOrDefault(i => i.Length is > 0 and <= 60);
        if (instance is not null) return instance;
        var title = e.Http.Where(h => h.Status is < 400 or 401 or 404).Select(h => h.Title).OfType<string>()
            .FirstOrDefault(t => t.Length <= 60 && !IsGenericName(t));
        if (title is not null) return title;
        if (product is not null) return product;
        if (model is not null) return brand is not null && !model.StartsWith(brand, StringComparison.OrdinalIgnoreCase) ? $"{brand} {model}" : model;
        return null;
    }

    /// <summary>
    /// The admin URL: the landing page of the product's own port when that answered, otherwise the best-ranked port
    /// that answered (following its same-host redirect, e.g. Pi-hole's /admin/), otherwise the UPnP presentation URL.
    /// </summary>
    private static string? UrlOf(DeviceEvidence e, string? product)
    {
        var preferredPort = product switch
        {
            "Home Assistant" => 8123,
            "Proxmox VE" => 8006,
            "Synology DSM" => 5001,
            "QNAP QTS" => 443,
            _ => -1,
        };
        var answered = e.Http.Where(h => h.Status is > 0 and < 500).ToList();
        var best = answered.FirstOrDefault(h => h.Port == preferredPort)
                   ?? (product == "Synology DSM" ? answered.FirstOrDefault(h => h.Port == 5000) : null)
                   ?? answered.OrderBy(h => WebPorts.AdminRank(h.Port)).ThenBy(h => h.Https ? 0 : 1).FirstOrDefault();
        if (best is not null)
        {
            // Pi-hole v6 answers 404 on / and serves its dashboard under /admin/
            if (product == "Pi-hole" && best.FinalUrl is { } pf && Uri.TryCreate(pf, UriKind.Absolute, out var pu0) && pu0.AbsolutePath == "/")
                return new Uri(pu0, "/admin/").ToString();
            if (best.FinalUrl is { } final && Uri.TryCreate(final, UriKind.Absolute, out var fu) && fu.Host.Trim('[', ']').Equals(e.Host, StringComparison.OrdinalIgnoreCase))
                return fu.GetLeftPart(UriPartial.Path);
            return WebPorts.BuildUrl(e.Host, best.Port, best.Https);
        }
        if (e.Upnp?.PresentationUrl is { } pres && Uri.TryCreate(pres, UriKind.Absolute, out var pu) && pu.Scheme is "http" or "https"
            && pu.Host.Equals(e.Host, StringComparison.OrdinalIgnoreCase))
            return pu.ToString();
        var open = e.OpenPorts.Where(p => WebPorts.Default.Contains(p)).OrderBy(WebPorts.AdminRank).FirstOrDefault();
        return open > 0 ? WebPorts.BuildUrl(e.Host, open, WebPorts.PrefersHttps(open)) : null;
    }
}
