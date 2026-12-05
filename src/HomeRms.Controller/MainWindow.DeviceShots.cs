using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Controller.Views;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

public partial class MainWindow
{
    /// <summary>
    /// Screenshot mode (--screenshot-dir … --screenshot-set devices [--lang he]): Home with sample device tiles, the
    /// Smart home &amp; devices group, the Add device drawer with sample scan results, a device tab showing a local sample
    /// admin page, the self-signed certificate card (first use and changed), the Home Assistant dashboard and its connect
    /// card, and the missing-WebView2 card. No device is contacted and nothing is saved.
    /// </summary>
    private async Task CaptureDeviceScreenshotsAsync(string outDir)
    {
        var lang = L.IsHebrew ? "he" : "en";
        var trace = Path.Combine(Path.GetTempPath(), $"HomeRMS-devices-shots-{lang}.log");
        DeviceSessionView.Trace = line => File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        async Task Shot(string name, int delay = 450)
        {
            await Task.Delay(delay);
            SaveWindowPng(Path.Combine(outDir, $"devices-{name}-{lang}.png"));
        }

        MachineProfile Pc(string name, string host, bool online, string os) => new()
        {
            Name = name, Host = host, Port = 7443, IsOnline = online, StatusLabel = online ? "Online" : "Offline", OsName = os,
            LastSeenUtc = online ? DateTime.UtcNow : DateTime.UtcNow.AddHours(-20),
        };
        var office = Pc("Office-Workstation", "192.168.1.20", true, "Windows 11 Pro");
        _machines.Add(office);
        office.Thumbnail = RenderSampleDesktop(480, 270, Color.FromRgb(30, 58, 138), Color.FromRgb(124, 58, 237));
        _ui.RecentEndpoints = new List<string>();
        _ui.FavoriteEndpoints = new List<string>();
        foreach (var m in _machines) ApplyHomeFlags(m);

        NetworkDeviceProfile Dev(string name, string url, DeviceCategory category, string brand, string product, string model, string mac, bool? online,
            bool gateway = false)
        {
            var d = new NetworkDeviceProfile
            {
                Name = name, Url = url, Category = category, Brand = brand, Product = product, Model = model, Mac = mac, IsGateway = gateway,
            };
            if (online is { } o) d.IsOnline = o;
            return d;
        }
        var router = Dev("Home router", "https://192.168.1.1/", DeviceCategory.Router, "TP-Link", "", "Archer AX55", "50:C7:BF:10:20:30", true, gateway: true);
        var mesh = Dev("Upstairs mesh", "http://192.168.1.2/", DeviceCategory.AccessPoint, "TP-Link", "", "Deco X50", "", true);
        var nas = Dev("Family NAS", "https://192.168.1.10:5001/", DeviceCategory.Nas, "Synology", "Synology DSM", "DS923+", "00:11:32:AA:BB:CC", true);
        var ha = Dev("Home Assistant", "http://192.168.1.12:8123/", DeviceCategory.SmartHomeHub, "", "Home Assistant", "", "", true);
        var camera = Dev("Front door camera", "http://192.168.1.30/", DeviceCategory.Camera, "Reolink", "", "RLC-520A", "", false);
        var printer = Dev("Office printer", "http://192.168.1.40/", DeviceCategory.Printer, "Brother", "", "HL-L2350DW", "", true);
        var pihole = Dev("Pi-hole", "http://192.168.1.3/admin/", DeviceCategory.DnsFilter, "", "Pi-hole", "", "", true);
        var pve = Dev("Proxmox", "https://192.168.1.15:8006/", DeviceCategory.Hypervisor, "", "Proxmox VE", "", "", null);
        foreach (var d in new[] { router, mesh, nas, ha, camera, printer, pihole, pve }) _devices.Add(d);

        StatusText.Text = L.T("Central Relay ready. Scan LAN or select an endpoint in Fleet to open a tunnel.");

        // ---- Home with device tiles, then the Smart home & devices group ----
        NavHome.IsChecked = true;
        RefreshHome();
        HomeTilesScroll.ScrollToVerticalOffset(HomeDeviceSection.TranslatePoint(new Point(0, 0), HomeTilesScroll).Y - 8);
        await Shot("home", 700);
        HomeTilesScroll.ScrollToTop();
        _homeGroup = "devices";
        RefreshHome();
        await Shot("group");
        _homeGroup = "all";
        RefreshHome();

        // ---- Add device drawer with sample scan results ----
        DeviceAddView.Offline = true;
        OpenDeviceDrawer(null);
        DiscoveredDevice Found(string host, DeviceCategory category, string? brand, string? product, string? model, string name, string url, string? mac,
            bool gateway = false) =>
            new(new DeviceEvidence { Host = host, IsGateway = gateway, Mac = mac }, new DeviceClassification(category, brand, product, model, name, url, 20));
        DeviceAddView.ShowSampleResults(
        [
            Found("192.168.1.1", DeviceCategory.Router, "TP-Link", null, "Archer AX55", "Archer AX55", "https://192.168.1.1/", "50:C7:BF:10:20:30", gateway: true),
            Found("192.168.1.10", DeviceCategory.Nas, "Synology", "Synology DSM", "DS923+", "FamilyNAS", "https://192.168.1.10:5001/", "00:11:32:AA:BB:CC"),
            Found("192.168.1.12", DeviceCategory.SmartHomeHub, null, "Home Assistant", null, "Home", "http://192.168.1.12:8123/", null),
            Found("192.168.1.30", DeviceCategory.Camera, "Reolink", null, "RLC-520A", "Front door", "http://192.168.1.30/", null),
            Found("192.168.1.40", DeviceCategory.Printer, "Brother", null, "HL-L2350DW", "Brother HL-L2350DW series", "http://192.168.1.40/", null),
            Found("192.168.1.3", DeviceCategory.DnsFilter, null, "Pi-hole", null, "Pi-hole", "http://192.168.1.3/admin/", null),
        ], pick: 1);
        LocalizationService.TranslateTree(DeviceAddOverlay);
        await Shot("add", 600);
        CloseDeviceDrawer();

        // ---- Device tab: a local sample admin page (no network) ----
        NavDevice.Visibility = Visibility.Visible;
        NavDevice.IsChecked = true;
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, router);
        router.PinnedCertificates = [new PinnedCertificate("192.168.1.1:443", new string('A', 64), "CN=192.168.1.1", DateTime.UtcNow.AddDays(-40), DateTime.UtcNow.AddYears(5))];
        TargetTitleText.Text = router.DisplayTitle;
        var pageOk = await DeviceView.ShowDemoPageAsync(router, SampleRouterPage, "https://192.168.1.1/webpages/index.html#status");
        if (!pageOk)
        {
            // Some machines never hand WebView2 frames back (covered or dimmed desktop): render the same local page with
            // headless Edge instead, so the screenshot still shows the sample page.
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var size = DeviceView.PageSizePixels();
            if (await RenderHtmlWithEdgeAsync(SampleRouterPage, (int)(size.Width / dpi), (int)(size.Height / dpi), dpi) is { } png)
            {
                DeviceView.ShowDemoImage(png);
                pageOk = true;
            }
        }
        UpdateDeviceTab();
        StatusText.Text = pageOk ? L.T("Opened {0}", router.DisplayTitle) : L.T("The built-in browser could not start");
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("session", 700);

        // ---- Self-signed certificate: first use, then changed ----
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, nas);
        TargetTitleText.Text = nas.DisplayTitle;
        DeviceView.ShowDemoCertificate(nas, "192.168.1.10:5001",
            "3F9A2C71B04E8D65A1C93F07E2B58D4C6A17F09E33B2D8C5417E6A90BC2F15D8",
            "CN=synology, OU=IT, O=Synology Inc., C=TW", "CN=Synology Inc. CA, O=Synology Inc., C=TW", new DateTime(2027, 9, 14));
        UpdateDeviceTab();
        StatusText.Text = L.T("Check the certificate of {0}", nas.DisplayTitle);
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("certificate", 500);
        DeviceView.ShowDemoCertificate(nas, "192.168.1.10:5001",
            "C41D0E9B7A2F68E35D1B90C4A7E26F08B3D59A1C7E04F28B6D93A5C1E7F02B49",
            "CN=synology, OU=IT, O=Synology Inc., C=TW", "CN=Synology Inc. CA, O=Synology Inc., C=TW", new DateTime(2028, 1, 3),
            previousSha256: "3F9A2C71B04E8D65A1C93F07E2B58D4C6A17F09E33B2D8C5417E6A90BC2F15D8");
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("certificate-changed", 500);

        // ---- Home Assistant: native dashboard and the connect card ----
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, ha);
        TargetTitleText.Text = ha.DisplayTitle;
        var (entities, areas) = SampleHomeAssistant();
        DeviceView.ShowDemoDashboard(ha, entities, areas);
        UpdateDeviceTab();
        StatusText.Text = L.T("Connected to Home Assistant {0}", "2026.11.3");
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("ha-dashboard", 800);
        DeviceView.ShowDemoDashboard(ha, entities, areas, area: "Living room");
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("ha-room", 600);
        DeviceView.ShowDemoDashboard(ha, entities, areas);
        DeviceView.Dashboard.ShowDemoConnect(ha);
        StatusText.Text = L.T("Paste a Home Assistant access token to use the dashboard.");
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("ha-connect", 500);

        // ---- No WebView2 runtime ----
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, printer);
        TargetTitleText.Text = printer.DisplayTitle;
        DeviceView.ShowDemoRuntimeMissing(printer);
        StatusText.Text = L.T("The built-in browser is not installed");
        UpdateDeviceTab();
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("no-webview", 500);
    }

    /// <summary>Screenshot runs only: a local HTML file rendered by headless Edge (temp profile, nothing fetched).</summary>
    private static async Task<byte[]?> RenderHtmlWithEdgeAsync(string html, int width, int height, double scale)
    {
        var edge = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
        }.FirstOrDefault(File.Exists);
        if (edge is null || width <= 0 || height <= 0) return null;
        var dir = Path.Combine(Path.GetTempPath(), "HomeRMS-shots-edge");
        Directory.CreateDirectory(dir);
        var page = Path.Combine(dir, "sample.html");
        var png = Path.Combine(dir, "sample.png");
        await File.WriteAllTextAsync(page, html);
        File.Delete(png);
        var psi = new System.Diagnostics.ProcessStartInfo(edge) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[]
                 {
                     "--headless", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--force-device-scale-factor=" + scale.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "--user-data-dir=" + Path.Combine(dir, "profile"), "--screenshot=" + png, $"--window-size={width},{height}", new Uri(page).AbsoluteUri,
                 })
            psi.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null) return null;
        var exited = process.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(30000)) != exited) { try { process.Kill(true); } catch { } return null; }
        // The launcher may exit before the renderer has written the file.
        for (var i = 0; i < 60 && !(File.Exists(png) && new FileInfo(png).Length > 0); i++) await Task.Delay(250);
        await Task.Delay(300);
        return File.Exists(png) ? await File.ReadAllBytesAsync(png) : null;
    }

    private static (IReadOnlyList<HaEntity> Entities, IReadOnlyList<HaArea> Areas) SampleHomeAssistant()
    {
        static HaEntity E(string id, string state, string name, params (string Key, JsonNode? Value)[] attrs)
        {
            var o = new JsonObject { ["friendly_name"] = name };
            foreach (var (k, v) in attrs) o[k] = v;
            return new HaEntity(id, state, o);
        }
        static JsonArray Arr(params string[] items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

        HaEntity[] entities =
        [
            E("light.living_room_ceiling", "on", "Living room ceiling", ("brightness", 191), ("supported_color_modes", Arr("brightness"))),
            E("light.sofa_lamp", "on", "Sofa lamp", ("brightness", 89), ("supported_color_modes", Arr("color_temp"))),
            E("light.kitchen_spots", "off", "Kitchen spots", ("supported_color_modes", Arr("brightness"))),
            E("light.porch", "off", "Porch light", ("supported_color_modes", Arr("onoff"))),
            E("switch.coffee_machine", "on", "Coffee machine"),
            E("switch.water_heater", "off", "Water heater"),
            E("cover.living_room_blinds", "open", "Living room blinds", ("current_position", 70), ("supported_features", 15)),
            E("cover.bedroom_shutter", "closed", "Bedroom shutter", ("current_position", 0), ("supported_features", 15)),
            E("climate.living_room_ac", "cool", "Living room AC", ("current_temperature", 25.5), ("temperature", 23.0), ("min_temp", 16), ("max_temp", 30),
                ("target_temp_step", 0.5), ("hvac_modes", Arr("off", "cool", "heat", "fan_only", "auto"))),
            E("media_player.living_room_tv", "playing", "Living room TV", ("volume_level", 0.32), ("media_title", "Evening news"), ("supported_features", 21437)),
            E("scene.movie_night", "2026-12-05T18:00:00+00:00", "Movie night"),
            E("scene.good_morning", "2026-12-05T06:30:00+00:00", "Good morning"),
            E("script.leave_home", "off", "Leave home"),
            E("sensor.living_room_temperature", "24.1", "Living room temperature", ("unit_of_measurement", "°C"), ("device_class", "temperature")),
            E("sensor.living_room_humidity", "48", "Living room humidity", ("unit_of_measurement", "%"), ("device_class", "humidity")),
            E("sensor.solar_power", "2.84", "Solar power", ("unit_of_measurement", "kW"), ("device_class", "power")),
            E("binary_sensor.front_door", "off", "Front door", ("device_class", "door")),
            E("binary_sensor.hallway_motion", "on", "Hallway motion", ("device_class", "motion")),
        ];
        HaArea[] areas =
        [
            new("Living room", ["light.living_room_ceiling", "light.sofa_lamp", "cover.living_room_blinds", "climate.living_room_ac", "media_player.living_room_tv",
                "sensor.living_room_temperature", "sensor.living_room_humidity"]),
            new("Kitchen", ["light.kitchen_spots", "switch.coffee_machine"]),
            new("Bedroom", ["cover.bedroom_shutter"]),
            new("Outside", ["light.porch", "binary_sensor.front_door", "sensor.solar_power"]),
        ];
        return (entities, areas);
    }

    /// <summary>A generic router status page for screenshots (local HTML, no network, no real product's look).</summary>
    private const string SampleRouterPage = """
        <!DOCTYPE html>
        <html><head><meta charset="utf-8"><title>Router status</title>
        <style>
        body{margin:0;font-family:"Segoe UI",Arial,sans-serif;background:#eef1f5;color:#1f2937}
        header{background:#0f4c81;color:#fff;padding:14px 28px;display:flex;align-items:center;gap:18px}
        header b{font-size:20px;letter-spacing:.3px} header span{opacity:.8;font-size:13px}
        nav{display:flex;gap:4px;background:#13609f;padding:0 20px}
        nav a{color:#dbeafe;padding:11px 16px;font-size:14px;text-decoration:none} nav a.on{background:#eef1f5;color:#0f4c81;border-radius:6px 6px 0 0;font-weight:600}
        main{padding:22px 28px;display:grid;grid-template-columns:repeat(3,1fr);gap:18px}
        .card{background:#fff;border-radius:10px;padding:16px 18px;box-shadow:0 1px 3px rgba(0,0,0,.08)}
        .card h3{margin:0 0 10px;font-size:15px;color:#0f4c81} .row{display:flex;justify-content:space-between;font-size:13px;padding:5px 0;border-bottom:1px solid #f0f2f5}
        .ok{color:#15803d;font-weight:600} .big{font-size:28px;font-weight:600;color:#111827} .wide{grid-column:span 2}
        table{width:100%;border-collapse:collapse;font-size:13px} td,th{text-align:left;padding:6px 4px;border-bottom:1px solid #f0f2f5} th{color:#6b7280;font-weight:600}
        .bar{height:8px;background:#e5e7eb;border-radius:4px;overflow:hidden} .bar i{display:block;height:8px;background:#3b82f6}
        </style></head>
        <body>
        <header><b>AX3000 Wi-Fi Router</b><span>Firmware 1.4.2 Build 20261012</span></header>
        <nav><a class="on">Status</a><a>Internet</a><a>Wireless</a><a>Clients</a><a>Security</a><a>System</a></nav>
        <main>
        <div class="card"><h3>Internet</h3><div class="row"><span>Status</span><span class="ok">Connected</span></div>
        <div class="row"><span>Connection type</span><span>PPPoE</span></div><div class="row"><span>IP address</span><span>203.0.113.42</span></div>
        <div class="row"><span>Uptime</span><span>12 days 04:31</span></div></div>
        <div class="card"><h3>Wireless</h3><div class="row"><span>2.4 GHz</span><span class="ok">On · HomeNet</span></div>
        <div class="row"><span>5 GHz</span><span class="ok">On · HomeNet-5G</span></div><div class="row"><span>Guest network</span><span>Off</span></div>
        <div class="row"><span>Channel</span><span>Auto (36)</span></div></div>
        <div class="card"><h3>Clients</h3><div class="big">23</div><div style="font-size:13px;color:#6b7280;margin-top:4px">17 wireless · 6 wired</div>
        <div style="margin-top:14px;font-size:13px">CPU</div><div class="bar"><i style="width:18%"></i></div>
        <div style="margin-top:8px;font-size:13px">Memory</div><div class="bar"><i style="width:46%"></i></div></div>
        <div class="card wide"><h3>Connected devices</h3><table>
        <tr><th>Name</th><th>IP address</th><th>Band</th><th>Speed</th></tr>
        <tr><td>Office-Workstation</td><td>192.168.1.20</td><td>Wired</td><td>1 Gbps</td></tr>
        <tr><td>Family NAS</td><td>192.168.1.10</td><td>Wired</td><td>1 Gbps</td></tr>
        <tr><td>Living room TV</td><td>192.168.1.50</td><td>5 GHz</td><td>866 Mbps</td></tr>
        <tr><td>Phone</td><td>192.168.1.71</td><td>5 GHz</td><td>1201 Mbps</td></tr>
        <tr><td>Front door camera</td><td>192.168.1.30</td><td>2.4 GHz</td><td>72 Mbps</td></tr>
        </table></div>
        <div class="card"><h3>LAN</h3><div class="row"><span>IP address</span><span>192.168.1.1</span></div>
        <div class="row"><span>Subnet mask</span><span>255.255.255.0</span></div><div class="row"><span>DHCP server</span><span class="ok">On</span></div>
        <div class="row"><span>DNS</span><span>192.168.1.3</span></div></div>
        </main></body></html>
        """;
}
