using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using HomeRms.Shared.Devices;

/// <summary>
/// Smart home &amp; network devices (HomeRms.Shared/Devices): fingerprint classification from sample HTTP answers,
/// UPnP descriptions and mDNS records; SSDP / mDNS packet parsing; subnet planning from adapter info; the OUI subset
/// and ARP table parsing; certificate-pinning decisions; Home Assistant request building, state parsing and service
/// calls against a local fake server; protected token storage; discovery against a loopback fake device.
/// Nothing here touches a real device.
/// </summary>
internal static class DeviceChecks
{
    private static DeviceClassification Classify(string host, bool gateway = false, IEnumerable<HttpProbe>? http = null, UpnpInfo? upnp = null,
        IEnumerable<MdnsService>? mdns = null, string? mac = null, IEnumerable<int>? ports = null, string? ssdpServer = null) =>
        DeviceFingerprint.Classify(new DeviceEvidence
        {
            Host = host, IsGateway = gateway, Http = http?.ToList() ?? [], Upnp = upnp, Mdns = mdns?.ToList() ?? [], Mac = mac,
            Vendor = mac is null ? null : OuiTable.Lookup(mac), OpenPorts = ports?.ToList() ?? http?.Select(h => h.Port).ToList() ?? [], SsdpServer = ssdpServer,
        });

    public static void Run(Action<bool, string> check)
    {
        // ---------------- Fingerprints ----------------
        var synologyXml = """
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <specVersion><major>1</major><minor>0</minor></specVersion>
              <device>
                <deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType>
                <friendlyName>HomeNAS (DS220+)</friendlyName>
                <manufacturer>Synology Inc</manufacturer>
                <modelName>DS220+</modelName>
                <modelNumber>DS220+</modelNumber>
                <presentationURL>http://192.168.1.10:5000/</presentationURL>
                <deviceList><device><friendlyName>embedded</friendlyName></device></deviceList>
              </device>
            </root>
            """;
        var syn = DeviceProtocols.ParseUpnpDescription(synologyXml);
        check(syn is { FriendlyName: "HomeNAS (DS220+)", Manufacturer: "Synology Inc", ModelName: "DS220+", DeviceType: "urn:schemas-upnp-org:device:Basic:1", PresentationUrl: "http://192.168.1.10:5000/" },
            "UPnP description: root device fields (namespace-agnostic, embedded devices ignored)");
        check(DeviceProtocols.ParseUpnpDescription("""<?xml version="1.0"?><!DOCTYPE r [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]><root><device><friendlyName>&x;</friendlyName></device></root>""") is null
              && DeviceProtocols.ParseUpnpDescription("not xml") is null,
            "UPnP description: DTDs / external entities and junk are refused");
        var nas = Classify("192.168.1.10", http: [new(5000, false, 200, "HomeNAS - Synology DiskStation", "nginx"), new(5001, true, 200, "HomeNAS - Synology DiskStation", "nginx")],
            upnp: syn, mac: "00:11:32:AA:BB:CC");
        check(nas.Category == DeviceCategory.Nas && nas.Brand == "Synology" && nas.Product == "Synology DSM" && nas.Model == "DS220+" && nas.Name == "HomeNAS (DS220+)"
              && nas.Url == "https://192.168.1.10:5001/",
            $"fingerprint: Synology NAS from title + UPnP + OUI, DSM over https :5001 ({nas.Category}, {nas.Brand}, {nas.Model}, {nas.Url})");

        var ha = Classify("192.168.1.30", http: [new(8123, false, 200, "Home Assistant", null, null, "<html><ha-launch-screen></ha-launch-screen>")],
            mdns: [new("_home-assistant._tcp", "Home", 8123, new Dictionary<string, string> { ["location_name"] = "Our House", ["version"] = "2026.11.3" })]);
        check(ha.Category == DeviceCategory.SmartHomeHub && ha.Product == "Home Assistant" && ha.Name == "Our House" && ha.Url == "http://192.168.1.30:8123/",
            $"fingerprint: Home Assistant from title + mDNS, named by location_name, URL on :8123 ({ha.Name}, {ha.Url})");

        var pihole = Classify("192.168.1.3", http: [new(80, false, 404, "Pi-hole Parizat-Server", null, null, "<title>Pi-hole Parizat-Server</title>", "http://192.168.1.3/")],
            upnp: new UpnpInfo("Plex Media Server: Media", "Plex, Inc.", "Plex Media Server", null, null, "urn:schemas-upnp-org:device:MediaServer:1"),
            mdns: [new("_device-info._tcp", "PARIZAT-SERVER", 0, new Dictionary<string, string> { ["model"] = "MacSamba" })]);
        check(pihole.Category == DeviceCategory.DnsFilter && pihole.Product == "Pi-hole" && pihole.Url == "http://192.168.1.3/admin/" && pihole.Model is null
              && pihole.Name == "PARIZAT-SERVER",
            $"fingerprint: Pi-hole v6 (404 + title) → /admin/, named by its mDNS host; a Plex UPnP description on the same box is not taken as its name or model ({pihole.Model}, {pihole.Name})");

        var cam = Classify("192.168.1.64", http: [new(80, false, 200, "", "App-webs/", null, "<script src=\"/doc/script/lib/webcomponents.js\">")], mac: "44:19:B6:01:02:03");
        check(cam.Category == DeviceCategory.Camera && cam.Brand == "Hikvision", $"fingerprint: Hikvision camera from the App-webs Server header and OUI ({cam.Category})");

        var printer = Classify("192.168.1.70", http: [new(80, false, 200, "HP Color LaserJet MFP M283fdw", "HP HTTP Server; HP Color LaserJet MFP M283fdw")],
            mdns: [new("_ipp._tcp", "HP Color LaserJet MFP M283fdw (4F2A11)", 631, new Dictionary<string, string> { ["ty"] = "HP Color LaserJet MFP M283fdw", ["product"] = "(HP Color LaserJet MFP M283fdw)" })]);
        check(printer.Category == DeviceCategory.Printer && printer.Brand == "HP" && printer.Model == "HP Color LaserJet MFP M283fdw",
            $"fingerprint: HP printer from IPP mDNS (model from TXT) and title ({printer.Model})");

        var gw = Classify("192.168.1.1", gateway: true, http: [new(80, false, 401, null, "micro_httpd", "Archer AX55")]);
        check(gw.Category == DeviceCategory.Router && gw.Brand == "TP-Link" && gw.Url == "http://192.168.1.1/",
            $"fingerprint: default gateway with an 'Archer AX55' auth realm → TP-Link router ({gw.Category}, {gw.Brand})");
        var isp = Classify("192.168.1.1", gateway: true, http: [new(443, true, 401, null, "micro_httpd"), new(80, false, 401, null, "micro_httpd")],
            upnp: new UpnpInfo("WPS Access Point", "AlticeLabs", "AlticeLabs GR140DG", null, null, "urn:schemas-wifialliance-org:device:WFADevice:1"));
        check(isp.Category == DeviceCategory.Router && isp.Name == "AlticeLabs GR140DG" && isp.Url == "https://192.168.1.1/",
            $"fingerprint: an ISP gateway whose UPnP name is 'WPS Access Point' is a router named by its model, https preferred ({isp.Category}, {isp.Name})");
        var fritz = Classify("192.168.178.1", gateway: true, http: [new(80, false, 200, "FRITZ!Box", null)]);
        check(fritz.Category == DeviceCategory.Router && fritz.Product == "FRITZ!Box" && fritz.Brand == "AVM", "fingerprint: FRITZ!Box");

        var ap = Classify("192.168.1.117", http: [new(443, true, 200, "Archer C6", null), new(80, false, 200, "Archer C6", null)], mac: "98:25:4A:24:E8:70");
        check(ap.Category == DeviceCategory.AccessPoint && ap.Brand == "TP-Link",
            $"fingerprint: a second router-like TP-Link box that is not the gateway is an access point / mesh node ({ap.Category})");

        var pve = Classify("192.168.1.40", http: [new(8006, true, 200, "pve1 - Proxmox Virtual Environment", "pve-api-daemon/3.0")], ports: [8006]);
        check(pve.Category == DeviceCategory.Hypervisor && pve.Product == "Proxmox VE" && pve.Url == "https://192.168.1.40:8006/", "fingerprint: Proxmox VE on :8006");

        var hue = Classify("192.168.1.80", http: [new(80, false, 200, "hue personal wireless lighting", null)],
            upnp: new UpnpInfo("Philips hue (192.168.1.80)", "Signify", "Philips hue bridge 2015", "BSB002", null, "urn:schemas-upnp-org:device:Basic:1"), mac: "EC:B5:FA:00:00:01");
        check(hue.Category == DeviceCategory.SmartHomeHub && hue.Product == "Hue Bridge" && hue.Brand == "Philips Hue", $"fingerprint: Philips Hue bridge ({hue.Product})");

        var apc = Classify("192.168.1.90", http: [new(80, false, 200, "APC | Log On", null)], mac: "00:C0:B7:12:34:56");
        check(apc.Category == DeviceCategory.Ups && apc.Brand == "APC", "fingerprint: APC network management card (UPS)");

        var unknown = Classify("192.168.1.99", http: [new(8080, false, 200, "Dashboard", "Kestrel")]);
        check(unknown.Category == DeviceCategory.Unknown && unknown.Name == "Dashboard" && unknown.Url == "http://192.168.1.99:8080/",
            "fingerprint: an unrecognised web page stays 'web device' with its title as the name");
        check(!NetworkDeviceDiscovery.IsWorthListing(new DeviceEvidence { Host = "192.168.1.5", Http = [new(8008, false, 404), new(8443, true, 404)] },
                  Classify("192.168.1.5", http: [new(8008, false, 404), new(8443, true, 404)], mdns: [new("_googlecast._tcp", "TV")]))
              && NetworkDeviceDiscovery.IsWorthListing(new DeviceEvidence { Host = "192.168.1.3", Http = [new(80, false, 404, "Pi-hole")] }, pihole),
            "listing: a casting-only TV (404 everywhere) is skipped; a 404 page with a title is kept");
        check(DeviceFingerprint.IsGenericName("Error!") && DeviceFingerprint.IsGenericName("Login") && DeviceFingerprint.IsGenericName("WPS Access Point")
              && !DeviceFingerprint.IsGenericName("Living room hub"), "generic page titles are not used as names");

        // ---------------- SSDP / mDNS packets ----------------
        var ssdp = DeviceProtocols.ParseSsdp("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://192.168.1.1:1900/gatedesc.xml\r\nSERVER: Linux/4.1 UPnP/1.0 MiniUPnPd/2.1\r\nST: upnp:rootdevice\r\nUSN: uuid:abc::upnp:rootdevice\r\n\r\n");
        check(ssdp is { Location: "http://192.168.1.1:1900/gatedesc.xml", Target: "upnp:rootdevice", Server: "Linux/4.1 UPnP/1.0 MiniUPnPd/2.1" }
              && DeviceProtocols.ParseSsdp("M-SEARCH * HTTP/1.1\r\nST: ssdp:all\r\n\r\n") is null,
            "SSDP: answer headers parsed; a search request is not an answer");
        var search = Encoding.ASCII.GetString(DeviceProtocols.SsdpSearch());
        check(search.StartsWith("M-SEARCH * HTTP/1.1\r\n") && search.Contains("ST: ssdp:all\r\n") && search.EndsWith("\r\n\r\n"), "SSDP: M-SEARCH for ssdp:all");

        var query = DeviceProtocols.MdnsQuery(["_http._tcp.local", "_ipp._tcp.local"]);
        check(query[5] == 2 && query[2] == 0 && query.Length == 12 + Name("_http._tcp.local").Length + Name("_ipp._tcp.local").Length + 8, "mDNS: one query with two PTR questions");
        var answer = BuildMdnsAnswer();
        var services = DeviceProtocols.ParseMdns(answer);
        var printerSvc = services.FirstOrDefault(s => s.ServiceType == "_ipp._tcp");
        var webSvc = services.FirstOrDefault(s => s.ServiceType == "_http._tcp");
        check(printerSvc is { Instance: "Office Printer", Port: 631 } && printerSvc.TxtValue("ty") == "Brother HL-L2350DW" && webSvc is { Instance: "nas", Port: 5000 },
            $"mDNS: PTR + SRV + TXT records (with name compression) → instances, ports and TXT values ({services.Count} services)");
        check(DeviceProtocols.ParseMdns(query).Count == 0 && DeviceProtocols.ParseMdns([1, 2, 3]).Count == 0 && DeviceProtocols.ParseMdns(Truncate(answer, 40)).Count <= 2,
            "mDNS: queries, short and truncated packets do not crash or invent services");
        check(DeviceProtocols.ExtractTitle("<html><head><TITLE>\n  Synology&nbsp;DiskStation &amp; more </title>") == "Synology DiskStation & more"
              && DeviceProtocols.ExtractTitle("<p>no title</p>") is null,
            "HTML title: decoded and on one line");
        check(DeviceProtocols.ExtractRealm("Basic realm=\"TP-LINK Archer C7\"") == "TP-LINK Archer C7" && DeviceProtocols.ExtractRealm("Bearer") is null, "WWW-Authenticate realm");

        // ---------------- Subnets from adapter info ----------------
        var plan = SubnetPlanner.Plan(
        [
            new AdapterInfo("Ethernet", IPAddress.Parse("192.168.1.4"), 24, IPAddress.Parse("192.168.1.1")),
            new AdapterInfo("vEthernet (WSL)", IPAddress.Parse("172.28.0.1"), 20, null, IsVirtual: true),
            new AdapterInfo("Ethernet 4", IPAddress.Parse("169.254.27.186"), 16, null),
        ]);
        check(plan.Count == 253 && plan[0] is { IsGateway: true } && plan[0].Address.ToString() == "192.168.1.1" && plan.All(t => t.Address.ToString().StartsWith("192.168.1."))
              && !plan.Any(t => t.Address.ToString() is "192.168.1.4" or "192.168.1.0" or "192.168.1.255") && plan.Count(t => t.Address.ToString() == "192.168.1.1") == 1,
            $"subnets: /24 → gateway first, 253 hosts without this PC, network and broadcast; virtual and link-local adapters skipped ({plan.Count})");
        var big = SubnetPlanner.Plan([new AdapterInfo("Office", IPAddress.Parse("10.20.30.40"), 16, IPAddress.Parse("10.20.0.1"))]);
        check(big.Count == 1 + 253 + 253 && big[0].Address.ToString() == "10.20.0.1" && big.All(t => t.Address.ToString().StartsWith("10.20.30.") || t.Address.ToString().StartsWith("10.20.0.")),
            $"subnets: a /16 is capped to the /24 of this PC and of the gateway ({big.Count} targets)");
        var small = SubnetPlanner.Plan([new AdapterInfo("p2p", IPAddress.Parse("10.0.0.1"), 30, null), new AdapterInfo("Wi-Fi", IPAddress.Parse("192.168.50.20"), 23, IPAddress.Parse("192.168.50.1"))]);
        check(small[0].Address.ToString() == "192.168.50.1" && small.Any(t => t.Address.ToString() == "10.0.0.2") && small.Any(t => t.Address.ToString() == "192.168.51.254") && small.Count == 1 + 508 + 1,
            $"subnets: adapters with a gateway first, a /23 scanned whole, a /30 has one other host ({small.Count})");
        check(SubnetPlanner.Plan([new AdapterInfo("vEthernet", IPAddress.Parse("172.19.48.1"), 20, null, true)]).Count == 253,
            "subnets: a virtual adapter is used when it is the only one (a /20 is capped to its /24)");

        // ---------------- OUI subset and ARP ----------------
        check(OuiTable.Count > 150, $"OUI subset is compact but useful ({OuiTable.Count} prefixes)");
        var table = OuiTable.Parse("# comment\nAcme Corp: 00-11-22 aabbcc\nBad: 12345 zz\nTwo: Words: 001122\n");
        check(table.Count == 2 && table["001122"] == "Acme Corp" && table["AABBCC"] == "Acme Corp", "OUI parse: prefixes with separators, comments and invalid tokens");
        check(OuiTable.NormalizeMac("00-11-32-aa-bb-cc") == "00:11:32:AA:BB:CC" && OuiTable.NormalizeMac("0011.32aa.bbcc") == "00:11:32:AA:BB:CC"
              && OuiTable.NormalizeMac("1:2:3:a:b:c") == "01:02:03:0A:0B:0C" && OuiTable.NormalizeMac("001132AABBCC") == "00:11:32:AA:BB:CC"
              && OuiTable.NormalizeMac("ff:ff:ff:ff:ff:ff") is null && OuiTable.NormalizeMac("00:11:32") is null && OuiTable.NormalizeMac("00:11-32:aa:bb:cc") is null,
            "MAC normalisation: colon, dash, Cisco dots, short groups and bare hex; broadcast and malformed rejected");
        check(OuiTable.Lookup("00:11:32:01:02:03") == "Synology" && OuiTable.Lookup("B8-27-EB-00-00-01") == "Raspberry Pi" && OuiTable.Lookup("02:00:00:00:00:01") is null
              && OuiTable.IsRandomized("DA:A1:19:00:00:01") && !OuiTable.IsRandomized("00:11:32:00:00:01"),
            "OUI lookup: makers found; locally administered (private Wi-Fi) addresses recognised");
        var proc = ArpTable.ParseProcNetArp("IP address       HW type     Flags       HW address            Mask     Device\n192.168.1.1      0x1         0x2         c8:70:23:19:16:cf     *        eth0\n192.168.1.9      0x1         0x0         00:00:00:00:00:00     *        eth0\n");
        var win = ArpTable.ParseArpCommand("Interface: 192.168.1.4 --- 0x5\n  Internet Address      Physical Address      Type\n  192.168.1.1           c8-70-23-19-16-cf     dynamic\n  192.168.1.255         ff-ff-ff-ff-ff-ff     static\n  224.0.0.22            01-00-5e-00-00-16     static\n");
        var bsd = ArpTable.ParseArpCommand("? (192.168.1.2) at b8:ae:ed:71:8c:bb on en0 ifscope [ethernet]\n? (192.168.1.7) at (incomplete) on en0 ifscope [ethernet]\n");
        check(proc.Count == 1 && proc["192.168.1.1"] == "C8:70:23:19:16:CF" && win.Count == 1 && win["192.168.1.1"] == "C8:70:23:19:16:CF"
              && bsd.Count == 1 && bsd["192.168.1.2"] == "B8:AE:ED:71:8C:BB",
            "ARP: /proc/net/arp, Windows and BSD 'arp -a' parsed; incomplete, broadcast and multicast entries skipped");

        // ---------------- Certificate pinning ----------------
        var device = new Uri("https://192.168.1.10:5001/");
        const string fp1 = "A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90";
        const string fp2 = "0000C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90";
        var none = Array.Empty<PinnedCertificate>();
        var pins = CertificatePinning.Pin(none, "192.168.1.10:5001", CertificatePinning.Display(fp1), "CN=synology", null, DateTime.UtcNow);
        check(CertificatePinning.Decide(device, new Uri("https://192.168.1.10:5001/webman/"), CertificateProblem.UntrustedIssuer, fp1, none) == PinDecision.AskFirstUse,
            "pinning: first self-signed certificate → ask the user (trust on first use)");
        check(CertificatePinning.Decide(device, new Uri("https://192.168.1.10:5001/x"), CertificateProblem.NameMismatch, fp1, pins) == PinDecision.AllowPinned
              && pins[0].Sha256 == fp1 && pins[0].Origin == "192.168.1.10:5001",
            "pinning: the pinned certificate (stored normalised) is accepted for its origin");
        check(CertificatePinning.Decide(device, new Uri("https://192.168.1.10:5001/"), CertificateProblem.UntrustedIssuer, fp2, pins) == PinDecision.WarnChanged,
            "pinning: a different certificate for a pinned origin → warning, not accepted");
        check(CertificatePinning.Decide(device, new Uri("https://evil.example/"), CertificateProblem.UntrustedIssuer, fp1, pins) == PinDecision.NotThisDevice
              && CertificatePinning.Decide(device, new Uri("https://192.168.1.11:5001/"), CertificateProblem.UntrustedIssuer, fp1, pins) == PinDecision.NotThisDevice,
            "pinning: other hosts are never covered by a device pin (normal validation)");
        check(CertificatePinning.Decide(device, new Uri("https://192.168.1.10:443/"), CertificateProblem.UntrustedIssuer, fp1, pins) == PinDecision.AskFirstUse,
            "pinning: another port on the same device is its own origin (asked separately)");
        check(CertificatePinning.Decide(device, new Uri("https://192.168.1.10:5001/"), CertificateProblem.Revoked, fp1, pins) == PinDecision.Block
              && CertificatePinning.Decide(device, new Uri("https://192.168.1.10:5001/"), CertificateProblem.Invalid, fp1, pins) == PinDecision.Block,
            "pinning: revoked or invalid certificates are never accepted, even when pinned");
        var replaced = CertificatePinning.Pin(pins, "192.168.1.10:5001", fp2, null, null, DateTime.UtcNow);
        check(replaced.Count == 1 && replaced[0].Sha256 == fp2 && CertificatePinning.FingerprintsEqual("a1:b2:" + fp1[4..], fp1) && !CertificatePinning.FingerprintsEqual("", ""),
            "pinning: re-pinning replaces the origin's pin; fingerprints compare without separators / case");
        var der = Encoding.ASCII.GetBytes("not really a certificate, just bytes");
        var pem = "-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks) + "\n-----END CERTIFICATE-----\n";
        check(CertificatePinning.Sha256FromPem(pem) == CertificatePinning.Sha256(der) && CertificatePinning.Sha256FromPem("garbage") is null
              && CertificatePinning.Display(fp1).Length == 95 && CertificatePinning.OriginOf(new Uri("http://x/")) is null,
            "pinning: SHA-256 from PEM, display format, http has no origin");

        // ---------------- Home Assistant parsing and service calls ----------------
        var states = HaApi.ParseStates(SampleStates);
        var light = states.Single(s => s.EntityId == "light.living_room");
        var thermostat = states.Single(s => s.EntityId == "climate.hallway");
        var temp = states.Single(s => s.EntityId == "sensor.outdoor_temperature");
        check(states.Count == 6 && light is { Domain: "light", Name: "Living room", IsOn: true, BrightnessPercent: 50, Dimmable: true }
              && thermostat.CurrentTemperature == 21.4 && thermostat.TargetTemperature == 22 && thermostat.HvacModes.SequenceEqual(["off", "heat", "auto"])
              && HaApi.DisplayState(temp).StartsWith("18") && HaApi.DisplayState(temp).EndsWith(" °C"),
            "Home Assistant: /api/states parsed (invalid ids dropped; brightness %, climate, sensor value + unit)");
        var b = HaApi.SetBrightness(light, 140);
        var t = HaApi.SetTemperature(thermostat, 22.26);
        check(b.Path == "/api/services/light/turn_on" && b.Data["brightness_pct"]!.GetValue<int>() == 100 && b.Data["entity_id"]!.ToString() == "light.living_room"
              && t.Path == "/api/services/climate/set_temperature" && t.Data["temperature"]!.GetValue<double>() == 22.5
              && HaApi.Toggle(light, false).Path == "/api/services/light/turn_off" && HaApi.Cover(states.Single(s => s.Domain == "cover"), "stop").Path == "/api/services/cover/stop_cover"
              && HaApi.Activate(states.Single(s => s.Domain == "scene")).Path == "/api/services/scene/turn_on",
            "Home Assistant: service calls (brightness clamped, temperature snapped to the step, on/off, cover stop, scene)");
        var rejectsBadMode = Throws(() => HaApi.SetHvacMode(thermostat, "cool"));
        var rejectsBadEntity = Throws(() => HaApi.Toggle(new HaEntity("light.x/../../api", "on", new JsonObject()), true));
        var rejectsSensor = Throws(() => HaApi.Toggle(temp, true));
        check(rejectsBadMode && rejectsBadEntity && rejectsSensor, "Home Assistant: unsupported modes, malformed entity ids and read-only sensors are refused");
        var areas = HaApi.ParseAreas("""[{"name":"Living Room","entities":["light.living_room","bad id"]},{"name":"","entities":[]},{"name":"Bedroom","entities":[]}]""");
        check(areas.Count == 2 && areas[0].Name == "Bedroom" && areas[1].EntityIds.SequenceEqual(["light.living_room"]) && HaApi.ParseAreas("TemplateError").Count == 0,
            "Home Assistant: areas template answer parsed (sorted, invalid ids dropped, errors → no areas)");
        using (var client = new HaClient(new Uri("http://ha.local:8123/lovelace/0"), "abc.def.ghi"))
        {
            using var req = client.BuildRequest(HttpMethod.Post, "/api/services/light/turn_on", b.Data);
            check(req.RequestUri!.ToString() == "http://ha.local:8123/api/services/light/turn_on" && req.Headers.Authorization?.ToString() == "Bearer abc.def.ghi"
                  && req.Content!.Headers.ContentType!.MediaType == "application/json" && Throws(() => client.BuildRequest(HttpMethod.Get, "/auth/token")),
                "Home Assistant: requests carry the Bearer token to /api paths of the instance only");
        }
        check(Throws(() => new HaClient(new Uri("http://ha/"), "")) && Throws(() => new HaClient(new Uri("http://ha/"), "a b")), "Home Assistant: empty or malformed tokens refused");

        // ---------------- Saved devices and protected token ----------------
        var path = Path.Combine(Path.GetTempPath(), $"homerms-devices-{Guid.NewGuid():N}.json");
        try
        {
            var store = new NetworkDeviceStore(path);
            var p = new NetworkDeviceProfile { Name = "Home", Url = "192.168.1.30:8123", Category = DeviceCategory.SmartHomeHub, Product = "Home Assistant", Mac = "B8-AE-ED-71-8C-BB" };
            p.SetToken("eyJhbGciOiJIUzI1NiJ9.secret-token");
            p.PinnedCertificates = CertificatePinning.Pin([], "192.168.1.30:8123", fp1, "CN=ha", null, DateTime.UtcNow);
            store.Save([p]);
            var raw = File.ReadAllText(path);
            var back = store.Load().Single();
            check(!raw.Contains("secret-token") && raw.Contains("dpapi:") && back.GetToken() == "eyJhbGciOiJIUzI1NiJ9.secret-token" && back.IsHomeAssistant
                  && back.Url == "http://192.168.1.30:8123/",
                "devices.json: the Home Assistant token is stored DPAPI-protected (never plain) and round-trips");
            check(back.PinnedCertificates.Count == 1 && back.PinnedCertificates[0].Sha256 == fp1 && back.Category == DeviceCategory.SmartHomeHub && raw.Contains("\"smarthome\""),
                "devices.json: pins and category survive a save / load");
            var other = new NetworkDeviceProfile { ProtectedToken = back.ProtectedToken.Replace("dpapi:", "dpapi:AAAA") };
            check(other.GetToken() is null, "devices.json: a tampered token does not decrypt");
            check(NetworkDeviceProfile.NormalizeUrl("192.168.1.1") == "http://192.168.1.1/" && NetworkDeviceProfile.NormalizeUrl("nas.local:5001") == "https://nas.local:5001/"
                  && NetworkDeviceProfile.NormalizeUrl("https://pi.hole/admin/?x=1") == "https://pi.hole/admin/?x=1" && NetworkDeviceProfile.NormalizeUrl("ftp://x") is null
                  && NetworkDeviceProfile.NormalizeUrl("") is null,
                "addresses: IP, host:port and full URLs normalised; other schemes refused");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    // =====================================================================
    //  Local fakes: Home Assistant REST and a web device on loopback
    // =====================================================================
    public static async Task RunAsync(Action<bool, string> check)
    {
        await FakeHomeAssistantAsync(check);
        await FakeWebDeviceAsync(check);
    }

    private static async Task FakeHomeAssistantAsync(Action<bool, string> check)
    {
        var calls = new List<(string Method, string Path, string Auth, string Body)>();
        await using var server = await MiniHttpServer.StartAsync(req =>
        {
            lock (calls) calls.Add((req.Method, req.Path, req.Headers.GetValueOrDefault("authorization") ?? "", req.Body));
            if (req.Headers.GetValueOrDefault("authorization") != "Bearer good-token") return (401, "application/json", """{"message":"Invalid authentication"}""");
            return (req.Method, req.Path) switch
            {
                ("GET", "/api/config") => (200, "application/json", """{"location_name":"Our House","version":"2026.11.3"}"""),
                ("GET", "/api/states") => (200, "application/json", SampleStates),
                ("POST", "/api/template") => (200, "text/plain", """[{"name":"Living Room","entities":["light.living_room","media_player.tv"]}]"""),
                ("POST", "/api/services/light/turn_on") => (200, "application/json", "[]"),
                _ => (404, "text/plain", "not found"),
            };
        });
        try
        {
            using var ha = new HaClient(new Uri($"http://127.0.0.1:{server.Port}/"), "good-token");
            var config = await ha.GetConfigAsync();
            var states = await ha.GetStatesAsync();
            var areas = await ha.GetAreasAsync();
            var light = states.Single(s => s.EntityId == "light.living_room");
            await ha.CallServiceAsync(HaApi.SetBrightness(light, 30));
            var post = calls.Last();
            check(config.LocationName == "Our House" && states.Count == 6 && areas is [{ Name: "Living Room" }] && post.Path == "/api/services/light/turn_on"
                  && JsonNode.Parse(post.Body)!["brightness_pct"]!.GetValue<int>() == 30 && calls.All(c => c.Auth == "Bearer good-token"),
                "fake Home Assistant: config, states, areas and a brightness service call with the Bearer token");
            var templateBody = JsonNode.Parse(calls.First(c => c.Path == "/api/template").Body)!["template"]!.ToString();
            check(templateBody == HaApi.AreasTemplate, "fake Home Assistant: the areas template is sent as JSON");
            using var bad = new HaClient(new Uri($"http://127.0.0.1:{server.Port}/"), "wrong-token");
            HaErrorCode? code = null;
            try { await bad.GetStatesAsync(); } catch (HaException ex) { code = ex.Code; }
            check(code == HaErrorCode.Unauthorized, "fake Home Assistant: a refused token is reported as Unauthorized");
            using var gone = new HaClient(new Uri($"http://127.0.0.1:{FreePort()}/"), "good-token", timeout: TimeSpan.FromSeconds(3));
            code = null;
            try { await gone.GetStatesAsync(); } catch (HaException ex) { code = ex.Code; }
            check(code is HaErrorCode.Unreachable or HaErrorCode.Timeout, $"fake Home Assistant: no server → Unreachable ({code})");
        }
        catch (Exception ex)
        {
            check(false, "fake Home Assistant flow: " + ex.Message);
        }
    }

    private static async Task FakeWebDeviceAsync(Action<bool, string> check)
    {
        await using var server = await MiniHttpServer.StartAsync(req => req.Path switch
        {
            "/" => (302, "text/html", "Location: /login.html"),
            "/login.html" => (200, "text/html", "<html><head><title>Pi-hole Test-Box</title></head><body>pi-hole admin</body></html>"),
            _ => (404, "text/html", ""),
        });
        try
        {
            var found = await NetworkDeviceDiscovery.DiscoverAsync(new DiscoveryOptions
            {
                Targets = [new ScanTarget(IPAddress.Loopback, true, "test")],
                Ports = [server.Port, FreePort()],
                UseMulticast = false,
                HttpTimeout = TimeSpan.FromSeconds(3),
            });
            var d = found.SingleOrDefault();
            check(d is not null && d.Category == DeviceCategory.DnsFilter && d.Classification.Product == "Pi-hole" && d.Evidence.OpenPorts.SequenceEqual([server.Port])
                  && d.Evidence.Http.Single().FinalUrl == $"http://127.0.0.1:{server.Port}/login.html" && d.IsGateway,
                $"discovery: port scan of a loopback fake → open port found, same-host redirect followed, title classified ({d?.Category}, {d?.Url})");
            var single = await NetworkDeviceDiscovery.IdentifyAsync($"127.0.0.1:{server.Port}");
            check(single?.Classification.Product == "Pi-hole", "discovery: a device typed by hand (host:port) is identified the same way");
            check(await NetworkDeviceDiscovery.IdentifyAsync($"127.0.0.1:{FreePort()}") is null, "discovery: nothing listening → not identified");
        }
        catch (Exception ex)
        {
            check(false, "fake web device flow: " + ex.Message);
        }
    }

    // =====================================================================
    //  Helpers
    // =====================================================================
    private const string SampleStates = """
        [
          {"entity_id":"light.living_room","state":"on","attributes":{"friendly_name":"Living room","brightness":128,"supported_color_modes":["brightness"]}},
          {"entity_id":"climate.hallway","state":"heat","attributes":{"friendly_name":"Hallway","current_temperature":21.4,"temperature":22,"hvac_modes":["off","heat","auto"],"min_temp":7,"max_temp":30,"target_temp_step":0.5}},
          {"entity_id":"sensor.outdoor_temperature","state":"18.25","attributes":{"friendly_name":"Outdoor","unit_of_measurement":"°C","device_class":"temperature"}},
          {"entity_id":"cover.garage","state":"closed","attributes":{"friendly_name":"Garage door"}},
          {"entity_id":"scene.movie_night","state":"2026-12-01T20:00:00+00:00","attributes":{"friendly_name":"Movie night"}},
          {"entity_id":"media_player.tv","state":"playing","attributes":{"friendly_name":"TV","volume_level":0.35,"media_title":"News"}},
          {"entity_id":"Bad ID","state":"on","attributes":{}}
        ]
        """;

    private static bool Throws(Action a)
    {
        try { a(); return false; }
        catch (HaException) { return true; }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static byte[] Truncate(byte[] b, int n) => b.Take(Math.Min(n, b.Length)).ToArray();

    private static byte[] Name(string name) =>
    [
        .. name.Split('.').SelectMany(l => new[] { (byte)Encoding.UTF8.GetByteCount(l) }.Concat(Encoding.UTF8.GetBytes(l))), 0,
    ];

    /// <summary>An mDNS answer: PTR for an IPP printer and a web service, SRV + TXT in the additional section (one name compressed).</summary>
    private static byte[] BuildMdnsAnswer()
    {
        using var ms = new MemoryStream();
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        void Record(byte[] name, int type, byte[] data)
        {
            ms.Write(name);
            U16(type); U16(0x8001); U16(0); U16(120); U16(data.Length); ms.Write(data);
        }
        ms.Write([0, 0, 0x84, 0, 0, 0, 0, 2, 0, 0, 0, 4]);
        var ippType = Name("_ipp._tcp.local");
        var typeOffset = (int)ms.Position;
        var printerInstance = Name("Office Printer._ipp._tcp.local");
        Record(ippType, 12, printerInstance);
        Record(Name("_http._tcp.local"), 12, Name("nas._http._tcp.local"));
        // SRV for the printer, with the service-type part of the name compressed to the first record's owner name
        var compressed = new byte[] { 14 }.Concat(Encoding.UTF8.GetBytes("Office Printer")).Concat(new byte[] { (byte)(0xC0 | (typeOffset >> 8)), (byte)typeOffset }).ToArray();
        Record(compressed, 33, [0, 0, 0, 0, 0x02, 0x77, .. Name("printer.local")]);
        var txt = new MemoryStream();
        foreach (var entry in new[] { "txtvers=1", "ty=Brother HL-L2350DW", "product=(Brother HL-L2350DW series)" })
        {
            txt.WriteByte((byte)entry.Length);
            txt.Write(Encoding.UTF8.GetBytes(entry));
        }
        Record(compressed, 16, txt.ToArray());
        Record(Name("nas._http._tcp.local"), 33, [0, 0, 0, 0, 0x13, 0x88, .. Name("nas.local")]);
        Record(Name("nas.local"), 1, [192, 168, 1, 10]);
        return ms.ToArray();
    }
}

/// <summary>A minimal HTTP/1.1 server on loopback for checks (one request per connection, canned answers).</summary>
internal sealed class MiniHttpServer : IAsyncDisposable
{
    public sealed record Request(string Method, string Path, Dictionary<string, string> Headers, string Body);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public int Port { get; }

    private MiniHttpServer(TcpListener listener, Func<Request, (int Status, string Type, string Body)> handler)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { return; }
                _ = Task.Run(() => ServeAsync(client, handler));
            }
        });
    }

    public static Task<MiniHttpServer> StartAsync(Func<Request, (int Status, string Type, string Body)> handler)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return Task.FromResult(new MiniHttpServer(l, handler));
    }

    private static async Task ServeAsync(TcpClient client, Func<Request, (int Status, string Type, string Body)> handler)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new MemoryStream();
                var one = new byte[1];
                while (!head.ToArray().AsSpan().EndsWith("\r\n\r\n"u8) && head.Length < 65536)
                {
                    if (await stream.ReadAsync(one) == 0) return;
                    head.WriteByte(one[0]);
                }
                var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                var first = lines[0].Split(' ');
                var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
                var length = int.TryParse(headers.GetValueOrDefault("content-length"), out var n) ? n : 0;
                var body = new byte[length];
                for (var read = 0; read < length;) read += await stream.ReadAsync(body.AsMemory(read));
                var (status, type, text) = handler(new Request(first[0], first[1], headers, Encoding.UTF8.GetString(body)));
                var extra = "";
                if (status is >= 300 and < 400 && text.StartsWith("Location: ")) { extra = text + "\r\n"; text = ""; }
                var payload = Encoding.UTF8.GetBytes(text);
                var response = $"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {payload.Length}\r\n{extra}Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                await stream.WriteAsync(payload);
            }
            catch { /* a broken check connection */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
    }
}
