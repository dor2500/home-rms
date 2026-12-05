using System.IO;
using System.Windows;
using System.Windows.Media;
using HomeRms.Controller.Services;
using HomeRms.Controller.Views;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Printing;

namespace HomeRms.Controller;

public partial class MainWindow
{
    /// <summary>
    /// Screenshot mode (--screenshot-dir … --screenshot-set printers [--lang he]): the printer tab for a colour inkjet
    /// (ink gauges, trays, queue) and a mono laser with low toner, the Print dialog, a device's Quick actions menu, a
    /// quick-action result and the custom command editor. Sample data only: no device is contacted and nothing is saved.
    /// </summary>
    private async Task CapturePrinterScreenshotsAsync(string outDir)
    {
        var lang = L.IsHebrew ? "he" : "en";
        QuickActionService.Demo = (_, _) => new QuickResult(true, "", "");
        async Task Shot(string name, int delay = 450, FrameworkElement? overlay = null)
        {
            await Task.Delay(delay);
            var path = Path.Combine(outDir, $"printers-{name}-{lang}.png");
            if (overlay is not null) SaveWindowPngWithOverlay(path, overlay);
            else SaveWindowPng(path);
        }

        NetworkDeviceProfile Dev(string name, string url, DeviceCategory category, string brand, string product, string model)
        {
            var d = new NetworkDeviceProfile { Name = name, Url = url, Category = category, Brand = brand, Product = product, Model = model, IsOnline = true };
            _devices.Add(d);
            return d;
        }
        var inkjet = Dev("Living room printer", "http://192.168.1.41/", DeviceCategory.Printer, "Epson", "", "EcoTank ET-2850");
        var laser = Dev("Office laser", "https://192.168.1.40/", DeviceCategory.Printer, "Brother", "", "HL-L2350DW");
        var pihole = Dev("Pi-hole", "http://192.168.1.3/admin/", DeviceCategory.DnsFilter, "", "Pi-hole", "");
        pihole.ProtectedToken = "sample"; // shows the token-backed actions as available (never decrypted in screenshot runs)
        var reboot = new CustomQuickCommand
        {
            Name = "Update block lists", Kind = QuickCommandKind.Ssh, SshCommand = "pihole -g", RequiresConfirmation = true,
        };
        var api = new CustomQuickCommand
        {
            Name = "Top blocked domains", Kind = QuickCommandKind.Http, Method = "GET", Path = "/api/stats/top_domains?blocked=true&count=5",
        };
        api.Headers.Add(new QuickHeader { Name = "Accept", Value = "application/json" });
        api.Headers.Add(new QuickHeader { Name = "X-FTL-SID", IsSecret = true, ProtectedValue = "sample" });
        pihole.QuickCommands.Add(reboot);
        pihole.QuickCommands.Add(api);
        pihole.SshUser = "pi";
        pihole.SshHostKey = "SHA256:q4N0mJ3w8x0kq0yYw4m3t7mX0VZ2c1f5k8qQe2W9b7A";

        var now = DateTime.UtcNow;
        var color = new PrinterStatus
        {
            Source = PrinterStatusSource.Ipp,
            State = PrinterState.Printing,
            Reasons = PrinterReasons.Parse(["marker-supply-low-warning"]),
            MakeAndModel = "EPSON ET-2850 Series",
            Name = inkjet.Name,
            Location = "Living room",
            Supplies =
            [
                new PrinterSupply("Black ink", "#000000", "ink", 64), new PrinterSupply("Cyan ink", "#00FFFF", "ink", 41),
                new PrinterSupply("Magenta ink", "#FF00FF", "ink", 9), new PrinterSupply("Yellow ink", "#FFFF00", "ink", 77),
                new PrinterSupply("Maintenance box", null, "waste-ink", 22),
            ],
            Trays = [new PrinterTray("Rear paper feed", "A4", -3, 100)],
            MediaReady = ["iso_a4_210x297mm"],
            QueuedJobs = 3,
            PageCount = 4812,
            DocumentFormats = [PrintPlanner.Pdf, PrintPlanner.Jpeg, PrintPlanner.Pwg, PrintPlanner.Urf],
            ColorSupported = true,
            SidesSupported = ["one-sided", "two-sided-long-edge", "two-sided-short-edge"],
            MaxCopies = 99,
            PrinterUri = "ipp://192.168.1.41/ipp/print",
        };
        var me = IppClient.DefaultUserName;
        IReadOnlyList<PrintJobInfo> colorJobs =
        [
            new(214, "Boarding pass.pdf", me, "processing", 1, now.AddMinutes(-2)),
            new(215, "Holiday photos.jpg", me, "pending", 4, now.AddMinutes(-1)),
            new(216, "Homework.docx", "Noa", "pending", 3, now.AddSeconds(-30)),
        ];
        var mono = new PrinterStatus
        {
            Source = PrinterStatusSource.Snmp,
            State = PrinterState.Idle,
            Reasons = PrinterReasons.Parse(["toner-low-warning", "media-empty-warning"]),
            Alerts = ["Toner Low", "No Paper Tray 1"],
            MakeAndModel = "Brother HL-L2350DW series",
            Name = laser.Name,
            Supplies = [new PrinterSupply("Black Toner Cartridge", "#000000", "toner", 7), new PrinterSupply("Drum Unit", null, "opc", -3)],
            Trays = [new PrinterTray("Tray 1", "A4", 0, 250), new PrinterTray("Manual feed slot", null, -2, 1)],
            PageCount = 48211,
        };

        NavHome.IsChecked = true;
        RefreshHome();
        StatusText.Text = L.T("Central Relay ready. Scan LAN or select an endpoint in Fleet to open a tunnel.");

        // ---- Colour inkjet: status, ink, paper, queue ----
        NavDevice.Visibility = Visibility.Visible;
        NavDevice.IsChecked = true;
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, inkjet);
        TargetTitleText.Text = inkjet.DisplayTitle;
        DeviceView.ShowDemoPrinter(inkjet, color, colorJobs);
        UpdateDeviceTab();
        StatusText.Text = $"{inkjet.DisplayTitle}: {color.StateText}";
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("inkjet", 700);
        DeviceView.ShowDemoPrinterQueue();
        await Shot("queue", 400);

        // ---- Print dialog ----
        var sampleDir = Path.Combine(Path.GetTempPath(), "HomeRMS-shots-print");
        Directory.CreateDirectory(sampleDir);
        var sample = Path.Combine(sampleDir, "Boarding pass.pdf");
        await File.WriteAllBytesAsync(sample, TestPage.Pdf("sample", DateTime.Now));
        DeviceView.ShowDemoPrintDialog(sample, 2, mono: false);
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("print-dialog", 500);

        // ---- Mono laser, low toner, out of paper (read over SNMP) ----
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, laser);
        TargetTitleText.Text = laser.DisplayTitle;
        DeviceView.ShowDemoPrinter(laser, mono, []);
        UpdateDeviceTab();
        StatusText.Text = $"{laser.DisplayTitle}: {mono.Summary}";
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("laser", 600);

        // ---- Quick actions: menu, result, custom command editor (Pi-hole) ----
        foreach (var d in _devices) d.IsOpen = ReferenceEquals(d, pihole);
        TargetTitleText.Text = pihole.DisplayTitle;
        var pageOk = await DeviceView.ShowDemoPageAsync(pihole, SamplePiHolePage, "http://192.168.1.3/admin/");
        if (!pageOk)
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var size = DeviceView.PageSizePixels();
            if (await RenderHtmlWithEdgeAsync(SamplePiHolePage, (int)(size.Width / dpi), (int)(size.Height / dpi), dpi) is { } png)
                DeviceView.ShowDemoImage(png);
        }
        UpdateDeviceTab();
        StatusText.Text = L.T("Opened {0}", pihole.DisplayTitle);
        LocalizationService.TranslateTree(DevicePanel);
        Activate();
        var menu = DeviceView.ShowDemoQuickMenu();
        LocalizationService.TranslateTree(menu);
        await Shot("quick-menu", 900, overlay: menu);
        menu.IsOpen = false;

        const string piholeJson = """
            {
              "queries": { "total": 18402, "blocked": 4317, "percent_blocked": 23.46, "unique_domains": 1893, "forwarded": 9120, "cached": 4965 },
              "clients": { "active": 14, "total": 22 },
              "gravity": { "domains_being_blocked": 164201, "last_update": 1764892800 }
            }
            """;
        DeviceView.ShowDemoResult(new QuickResult(true, L.T("Status and today's numbers"),
            QuickCommandRunner.SummarizePiHoleV6(piholeJson, "{\"blocking\":\"enabled\"}"),
            piholeJson, 200, TimeSpan.FromMilliseconds(84)));
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("result", 500);
        DeviceView.HideDemoResult();

        DeviceView.ShowDemoEditor(api.Id);
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("editor-http", 600);
        DeviceView.ShowDemoEditor(reboot.Id);
        LocalizationService.TranslateTree(DevicePanel);
        await Shot("editor-ssh", 500);
        DeviceView.HideDemoEditor();
        try { File.Delete(sample); } catch { }
    }

    /// <summary>
    /// The window plus an open popup (a menu), both rendered by WPF into one picture. The screen is never captured, so
    /// whatever else is on the desktop cannot end up in the screenshot.
    /// </summary>
    private void SaveWindowPngWithOverlay(string filePath, FrameworkElement overlay)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)(RootGrid.ActualWidth * dpi.DpiScaleX);
        var h = (int)(RootGrid.ActualHeight * dpi.DpiScaleY);
        if (w <= 0 || h <= 0 || overlay.ActualWidth <= 0) { SaveWindowPng(filePath); return; }
        var window = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        window.Render(this);
        var ow = (int)Math.Ceiling(overlay.ActualWidth * dpi.DpiScaleX);
        var oh = (int)Math.Ceiling(overlay.ActualHeight * dpi.DpiScaleY);
        var menu = new System.Windows.Media.Imaging.RenderTargetBitmap(ow, oh, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        menu.Render(overlay);
        // Where the popup sits over the window, in window units (screen pixels → device-independent units).
        // (left edge = the smaller of both corners, so right-to-left layouts work too)
        static Point TopLeft(FrameworkElement e)
        {
            var a = e.PointToScreen(new Point(0, 0));
            var b = e.PointToScreen(new Point(e.ActualWidth, 0));
            return new Point(Math.Min(a.X, b.X), a.Y);
        }
        var at = TopLeft(overlay);
        var origin = TopLeft(RootGrid);
        var x = (at.X - origin.X) / dpi.DpiScaleX;
        var y = (at.Y - origin.Y) / dpi.DpiScaleY;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(window, new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight));
            dc.DrawImage(menu, new Rect(x, y, overlay.ActualWidth, overlay.ActualHeight));
        }
        var result = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        result.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(result));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private const string SamplePiHolePage = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        body{margin:0;font-family:"Segoe UI",sans-serif;background:#ecf0f5;color:#333}
        header{background:#367fa9;color:#fff;padding:14px 24px;font-size:20px;font-weight:600}
        .row{display:flex;gap:16px;padding:20px 24px}
        .box{flex:1;border-radius:4px;color:#fff;padding:16px 18px}
        .box b{display:block;font-size:30px}
        .g{background:#00a65a}.b{background:#00c0ef}.y{background:#f39c12}.r{background:#dd4b39}
        .panel{margin:0 24px;background:#fff;border-radius:4px;padding:18px;height:300px}
        .bars{display:flex;align-items:flex-end;gap:6px;height:220px;margin-top:20px}
        .bars div{flex:1;background:#3c8dbc}
        </style></head><body><header>Pi-hole &nbsp;·&nbsp; Dashboard</header>
        <div class="row"><div class="box g">Total queries<b>18,402</b></div><div class="box b">Queries blocked<b>4,317</b></div>
        <div class="box y">Percentage blocked<b>23.5%</b></div><div class="box r">Domains on lists<b>164,201</b></div></div>
        <div class="panel">Total queries over last 24 hours<div class="bars">
        <div style="height:30%"></div><div style="height:22%"></div><div style="height:15%"></div><div style="height:12%"></div><div style="height:18%"></div>
        <div style="height:35%"></div><div style="height:58%"></div><div style="height:72%"></div><div style="height:64%"></div><div style="height:60%"></div>
        <div style="height:66%"></div><div style="height:70%"></div><div style="height:62%"></div><div style="height:58%"></div><div style="height:68%"></div>
        <div style="height:80%"></div><div style="height:92%"></div><div style="height:88%"></div><div style="height:76%"></div><div style="height:60%"></div>
        <div style="height:48%"></div><div style="height:40%"></div><div style="height:36%"></div><div style="height:32%"></div></div></div></body></html>
        """;
}
