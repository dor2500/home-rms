using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller;

public partial class MainWindow
{
    /// <summary>
    /// Screenshot mode (--screenshot-dir … --screenshot-set tv [--lang he]): Home with sample TV tiles, the Smart TVs group,
    /// the Add TV drawer with sample scan results, an LG session with a generated TV picture and the pointer, an
    /// Android TV remote-only session and its pairing-code card. No TV is contacted and nothing is saved.
    /// </summary>
    private async Task CaptureTvScreenshotsAsync(string outDir)
    {
        var lang = L.IsHebrew ? "he" : "en";
        async Task Shot(string name, int delay = 450)
        {
            await Task.Delay(delay);
            SaveWindowPng(Path.Combine(outDir, $"tv-{name}-{lang}.png"));
        }

        // A few sample computers, so Home looks like a real address book
        MachineProfile Pc(string name, string host, bool online, string os, EndpointKind kind = EndpointKind.WindowsAgent) => new()
        {
            Name = name, Host = host, Port = 7443, IsOnline = online, StatusLabel = online ? "Online" : "Offline", OsName = os, Kind = kind,
            LastSeenUtc = online ? DateTime.UtcNow : DateTime.UtcNow.AddHours(-20),
        };
        var office = Pc("Office-Workstation", "192.168.1.20", true, "Windows 11 Pro");
        var lab = Pc("Home-Lab-Server", "192.168.1.15", true, "Ubuntu 24.04 LTS (Linux)");
        foreach (var m in new[] { office, lab }) _machines.Add(m);
        office.Thumbnail = RenderSampleDesktop(480, 270, Color.FromRgb(30, 58, 138), Color.FromRgb(124, 58, 237));
        // No recent sessions or favourites, so the Smart TVs section is in view (kept in memory only)
        _ui.RecentEndpoints = new List<string>();
        _ui.FavoriteEndpoints = new List<string>();
        foreach (var m in _machines) ApplyHomeFlags(m);

        TvProfile Tv(string name, string host, TvBrand brand, string model, string mac, int daysAgo) => new()
        {
            Name = name, Host = host, Brand = brand, Model = model, Mac = mac,
            LastConnectedUtc = daysAgo < 0 ? null : DateTime.UtcNow.AddDays(-daysAgo),
        };
        var lg = Tv("Living Room OLED", "192.168.1.50", TvBrand.WebOs, "OLED55C6", "64:95:6C:12:34:56", 0);
        var google = Tv("Bedroom Google TV", "192.168.1.51", TvBrand.AndroidTv, "Chromecast with Google TV", "", 1);
        var roku = Tv("Kitchen Roku", "192.168.1.52", TvBrand.Roku, "Roku Express 4K", "", 3);
        var samsung = Tv("Den Samsung", "192.168.1.53", TvBrand.Samsung, "QN65Q80C", "", -1);
        var sony = Tv("Office BRAVIA", "192.168.1.54", TvBrand.Sony, "KD-55X85K", "", 9);
        var vizio = Tv("Guest Room Vizio", "192.168.1.55", TvBrand.Vizio, "V435-J01", "", -1);
        foreach (var t in new[] { lg, google, roku, samsung, sony, vizio }) _tvs.Add(t);
        lg.IsConnected = false;

        StatusText.Text = L.T("Central Relay ready. Scan LAN or select an endpoint in Fleet to open a tunnel.");

        // ---- Home with TV tiles, then the Smart TVs group ----
        NavHome.IsChecked = true;
        RefreshHome();
        await Shot("home", 700);
        HomeTilesScroll.ScrollToVerticalOffset(250);
        await Shot("home-scrolled");
        HomeTilesScroll.ScrollToTop();
        _homeGroup = "tvs";
        RefreshHome();
        await Shot("group");
        _homeGroup = "all";
        RefreshHome();

        // ---- Add TV drawer with sample scan results ----
        TvAddView.Offline = true;
        OpenTvDrawer(null);
        TvAddView.ShowSampleResults(
        [
            new TvDiscoveryResult("192.168.1.50", TvBrand.WebOs, "[LG] webOS TV OLED55C6", "OLED55C6", null),
            new TvDiscoveryResult("192.168.1.51", TvBrand.AndroidTv, "Bedroom Google TV", "Chromecast with Google TV", null),
            new TvDiscoveryResult("192.168.1.52", TvBrand.Roku, "Kitchen Roku", "Roku Express 4K", null),
            new TvDiscoveryResult("192.168.1.53", TvBrand.Samsung, "[TV] Samsung Q80C 65", "QN65Q80C", null),
        ]);
        LocalizationService.TranslateTree(TvAddOverlay);
        await Shot("add", 600);
        CloseTvDrawer();

        // ---- LG webOS session: sample TV picture, apps, inputs, remote ----
        TvApp[] apps =
        [
            new("netflix", "Netflix"), new("youtube.leanback.v4", "YouTube"), new("amazon", "Prime Video"), new("com.disney.disneyplus-prod", "Disney+"),
            new("spotify-beehive", "Spotify"), new("com.webos.app.livetv", "Live TV"), new("com.webos.app.browser", "Web Browser"),
            new("com.apple.appletv", "Apple TV"), new("cdp-30", "Plex"),
        ];
        TvInput[] inputs = [new("HDMI_1", "HDMI 1 · PlayStation 5"), new("HDMI_2", "HDMI 2"), new("HDMI_3", "HDMI 3 · Soundbar"), new("LIVE", "Live TV")];
        NavTv.Visibility = Visibility.Visible;
        NavTv.IsChecked = true;
        UpdateTvTab(lg);
        TargetTitleText.Text = lg.DisplayTitle;
        await TvView.ShowDemoAsync(lg, Caps(TvBrand.WebOs), Keys(TvBrand.WebOs), apps, inputs, RenderSampleTvScreen(1280, 720), runningApp: "youtube.leanback.v4");
        UpdateTvTab();
        SetBadge(L.T("TV connected"), Tone.Success);
        StatusText.Text = L.T("Connected to {0}", lg.DisplayTitle);
        LocalizationService.TranslateTree(TvPanel);
        await Shot("lg-session", 900);
        TvView.ShowDemoPointer(700, 470);
        StatusText.Text = L.T("Pointer mode: the mouse moves the TV's pointer. Press Esc to release it.");
        await Shot("lg-pointer", 500);
        TvView.SetPointerMode(false);

        // ---- Android TV / Google TV: remote only (no picture), common apps ----
        TvApp[] commonApps =
        [
            new("com.netflix.ninja", "Netflix"), new("com.google.android.youtube.tv", "YouTube"), new("com.amazon.amazonvideo.livingroom", "Prime Video"),
            new("com.disney.disneyplus", "Disney+"), new("com.spotify.tv.android", "Spotify"), new("com.plexapp.android", "Plex"),
        ];
        TvInput[] hdmi = [new("243", "HDMI 1"), new("244", "HDMI 2"), new("245", "HDMI 3"), new("246", "HDMI 4")];
        UpdateTvTab(google);
        TargetTitleText.Text = google.DisplayTitle;
        await TvView.ShowDemoAsync(google, Caps(TvBrand.AndroidTv), Keys(TvBrand.AndroidTv), commonApps, hdmi, null);
        UpdateTvTab();
        StatusText.Text = L.T("Connected to {0}", google.DisplayTitle);
        LocalizationService.TranslateTree(TvPanel);
        await Shot("android-remote", 800);
        await TvView.ShowDemoAsync(google, Caps(TvBrand.AndroidTv), Keys(TvBrand.AndroidTv), commonApps, hdmi, null, TvPairingKind.Code);
        UpdateTvTab();
        SetBadge(L.T("TV pairing"), Tone.Caution);
        StatusText.Text = L.T("Enter the code shown on the TV");
        LocalizationService.TranslateTree(TvPanel);
        await Shot("android-pairing", 600);

        // ---- Roku: remote only, no volume slider / inputs on a player ----
        UpdateTvTab(roku);
        await TvView.ShowDemoAsync(roku, Caps(TvBrand.Roku), Keys(TvBrand.Roku), commonApps.Take(5).ToList(), [], null);
        UpdateTvTab();
        SetBadge(L.T("TV connected"), Tone.Success);
        StatusText.Text = L.T("Connected to {0}", roku.DisplayTitle);
        LocalizationService.TranslateTree(TvPanel);
        await Shot("roku-remote", 700);
    }

    private static TvCapabilities Caps(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => TvCapabilities.Apps | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.VolumeSet |
                         TvCapabilities.Mute | TvCapabilities.ScreenOff | TvCapabilities.PowerOff | TvCapabilities.Pointer | TvCapabilities.Capture,
        TvBrand.AndroidTv => TvCapabilities.Apps | TvCapabilities.AppsCommon | TvCapabilities.Inputs | TvCapabilities.Text | TvCapabilities.TextDelete | TvCapabilities.PowerOff,
        TvBrand.Roku => TvCapabilities.Apps | TvCapabilities.Text | TvCapabilities.TextDelete,
        _ => TvCapabilities.Apps,
    };

    private static IReadOnlyList<string> Keys(TvBrand brand) => brand switch
    {
        TvBrand.WebOs => WebOsDriver.ButtonNames,
        TvBrand.AndroidTv => [.. AndroidTvDriver.Keys.Keys],
        TvBrand.Roku => [.. RokuDriver.Keys.Keys],
        TvBrand.Samsung => [.. SamsungDriver.Keys.Keys],
        TvBrand.Sony => [.. SonyDriver.Keys.Keys],
        _ => [.. VizioDriver.Keys.Keys],
    };

    /// <summary>A generic TV home screen (hero banner and an app row), so screenshots never show a real TV picture.</summary>
    private static BitmapSource RenderSampleTvScreen(int width, int height)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(12, 10, 28), Color.FromRgb(40, 16, 52), 30), null, new Rect(0, 0, width, height));

            // Hero banner: a sunset landscape with a title block
            var hero = new Rect(width * 0.05, height * 0.08, width * 0.9, height * 0.52);
            dc.PushClip(new RectangleGeometry(hero, 18, 18));
            dc.DrawRectangle(new LinearGradientBrush(
                [new GradientStop(Color.FromRgb(251, 146, 60), 0), new GradientStop(Color.FromRgb(219, 39, 119), 0.5), new GradientStop(Color.FromRgb(76, 29, 149), 1)],
                new Point(0, 0), new Point(0, 1)), null, hero);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(230, 254, 240, 138)), null, new Point(hero.X + hero.Width * 0.7, hero.Y + hero.Height * 0.48), 54, 54);
            var hills = new StreamGeometry();
            using (var g = hills.Open())
            {
                g.BeginFigure(new Point(hero.Left, hero.Bottom), true, true);
                g.LineTo(new Point(hero.Left, hero.Y + hero.Height * 0.66), true, false);
                g.BezierTo(new Point(hero.X + hero.Width * 0.25, hero.Y + hero.Height * 0.48), new Point(hero.X + hero.Width * 0.45, hero.Y + hero.Height * 0.86),
                    new Point(hero.X + hero.Width * 0.68, hero.Y + hero.Height * 0.62), true, false);
                g.BezierTo(new Point(hero.X + hero.Width * 0.82, hero.Y + hero.Height * 0.5), new Point(hero.X + hero.Width * 0.92, hero.Y + hero.Height * 0.7),
                    new Point(hero.Right, hero.Y + hero.Height * 0.6), true, false);
                g.LineTo(new Point(hero.Right, hero.Bottom), true, false);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(235, 30, 12, 48)), null, hills);
            dc.DrawRectangle(new LinearGradientBrush(Color.FromArgb(170, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 0), null,
                new Rect(hero.X, hero.Y, hero.Width * 0.55, hero.Height));
            dc.Pop();
            var white = new SolidColorBrush(Color.FromArgb(240, 255, 255, 255));
            var dim = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255));
            dc.DrawRoundedRectangle(white, null, new Rect(hero.X + 40, hero.Y + 60, 260, 26), 8, 8);
            dc.DrawRoundedRectangle(dim, null, new Rect(hero.X + 40, hero.Y + 100, 340, 12), 6, 6);
            dc.DrawRoundedRectangle(dim, null, new Rect(hero.X + 40, hero.Y + 122, 290, 12), 6, 6);
            dc.DrawRoundedRectangle(white, null, new Rect(hero.X + 40, hero.Y + 160, 120, 36), 18, 18);

            // App row
            Color[] tiles =
            [
                Color.FromRgb(229, 9, 20), Color.FromRgb(255, 0, 51), Color.FromRgb(0, 168, 225), Color.FromRgb(17, 60, 207),
                Color.FromRgb(29, 185, 84), Color.FromRgb(220, 38, 38), Color.FromRgb(37, 99, 235), Color.FromRgb(229, 160, 13),
            ];
            var tw = (width * 0.9 - 7 * 18) / 8;
            for (var i = 0; i < tiles.Length; i++)
            {
                var r = new Rect(width * 0.05 + i * (tw + 18), height * 0.68, tw, tw * 0.62);
                dc.DrawRoundedRectangle(new LinearGradientBrush(tiles[i], Color.FromArgb(255, (byte)(tiles[i].R * 0.6), (byte)(tiles[i].G * 0.6), (byte)(tiles[i].B * 0.6)), 90),
                    i == 1 ? new Pen(white, 4) : null, r, 12, 12);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), null, new Rect(r.X + r.Width * 0.3, r.Y + r.Height * 0.38, r.Width * 0.4, r.Height * 0.24), 5, 5);
            }
            // Launcher hint line
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), null, new Rect(width * 0.05, height * 0.92, width * 0.2, 8), 4, 4);
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
