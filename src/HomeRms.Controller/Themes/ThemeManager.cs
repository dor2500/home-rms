using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace HomeRms.Controller.Themes;

/// <summary>
/// Switches the application between the "Aurora Glass" themes at runtime: System (follows Windows
/// Light/Dark), Dark ("Aurora", the default) and Light ("Aurora Light"). Settings saved by older
/// versions (Midnight, Nordic, Emerald) fall back to Dark.
/// </summary>
public static class ThemeManager
{
    public const string System = "System";
    public const string Dark = "Dark";
    public const string Light = "Light";

    public static readonly IReadOnlyList<(string Id, string Label)> Presets =
    [
        (System, "System"),
        (Dark, "Aurora"),
        (Light, "Aurora Light"),
    ];

    private static readonly Uri DarkTokensUri = new("/HomeRmsController;component/Themes/Tokens.xaml", UriKind.Relative);
    private static readonly Uri LightTokensUri = new("/HomeRmsController;component/Themes/Tokens.Light.xaml", UriKind.Relative);

    private static ResourceDictionary? _activeOverride;
    private static bool _listeningSystemTheme;

    public static string CurrentTheme { get; private set; } = Dark;
    public static bool IsLight { get; private set; }

    public static string Normalize(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "system" => System,
        "light" => Light,
        _ => Dark,
    };

    public static bool IsSystemLightMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    public static void Apply(string? theme, Window? window = null)
    {
        var chosen = Normalize(theme);
        CurrentTheme = chosen;
        var effective = chosen == System ? (IsSystemLightMode() ? Light : Dark) : chosen;
        IsLight = effective == Light;

        if (chosen == System && !_listeningSystemTheme)
        {
            _listeningSystemTheme = true;
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        }
        else if (chosen != System && _listeningSystemTheme)
        {
            _listeningSystemTheme = false;
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        }

        var app = Application.Current;
        if (app is not null)
        {
            app.ThemeMode = IsLight ? ThemeMode.Light : ThemeMode.Dark;

            var merged = app.Resources.MergedDictionaries;
            if (_activeOverride is not null)
            {
                merged.Remove(_activeOverride);
                _activeOverride = null;
            }
            var uri = effective == Light ? LightTokensUri : DarkTokensUri;
            var dict = new ResourceDictionary { Source = uri };
            merged.Add(dict);
            _activeOverride = dict;
        }

        Palette.Invalidate();

        if (window is not null)
            ApplyWindowChrome(window);
        else if (app?.MainWindow is { } mw)
            ApplyWindowChrome(mw);
    }

    private static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (CurrentTheme != System) return;
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(System));
    }

    /// <summary>True when the Windows 11 system backdrop (Mica) could be applied to the window frame.</summary>
    public static bool BackdropActive { get; private set; }

    /// <summary>
    /// Dark title bar, Windows 11 Mica system backdrop for the caption area (DWMWA_SYSTEMBACKDROP_TYPE)
    /// and themed caption / border colours. Every call is best effort: older Windows builds ignore the
    /// attributes they do not know, and the client area always paints its own aurora canvas.
    /// </summary>
    public static void ApplyWindowChrome(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsLight ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        // Windows 11 22H2+: Mica behind the title bar. Falls back to a solid caption colour elsewhere.
        BackdropActive = false;
        if (Environment.OSVersion.Version.Build >= 22621)
        {
            int backdrop = DwmsbtMainWindow;
            BackdropActive = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
        }

        var caption = Palette.ColorRef("CanvasBrush");
        var text = Palette.ColorRef("TextPrimaryBrush");
        var border = IsLight ? 0x00E6E0DA : 0x00342A21; // COLORREF (BGR): soft hairline around the window
        // With Mica active the caption keeps the translucent system material; otherwise it matches the canvas.
        if (!BackdropActive)
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2; // Mica

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
