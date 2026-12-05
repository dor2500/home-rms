using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using HomeRms.Shared.Devices;

namespace HomeRms.Controller.Views;

/// <summary>Category tints and icons shared by the device tiles, the Add device drawer and the device session.</summary>
public static class DeviceVisuals
{
    private static readonly Dictionary<DeviceCategory, Brush> Brushes = new();

    /// <summary>Fixed-hue gradient per category (reads on the dark and the light theme).</summary>
    public static Brush CategoryBrush(DeviceCategory category)
    {
        if (Brushes.TryGetValue(category, out var b)) return b;
        var (a, m, z) = category switch
        {
            DeviceCategory.Router => ("#FF0B2447", "#FF1D4ED8", "#FF38BDF8"),       // blue
            DeviceCategory.AccessPoint => ("#FF082F49", "#FF0369A1", "#FF22D3EE"),  // cyan
            DeviceCategory.Switch => ("#FF111827", "#FF374151", "#FF9CA3AF"),       // graphite
            DeviceCategory.Nas => ("#FF1E1B4B", "#FF4338CA", "#FF818CF8"),          // indigo
            DeviceCategory.Camera => ("#FF3B0A0A", "#FFB91C1C", "#FFF87171"),       // red
            DeviceCategory.Printer => ("#FF1C1917", "#FF57534E", "#FFD6D3D1"),      // stone
            DeviceCategory.SmartHomeHub => ("#FF042F2E", "#FF0F766E", "#FF2DD4BF"), // teal
            DeviceCategory.DnsFilter => ("#FF3B0764", "#FF7E22CE", "#FFC084FC"),    // purple
            DeviceCategory.Hypervisor => ("#FF431407", "#FFC2410C", "#FFFB923C"),   // orange
            DeviceCategory.Ups => ("#FF3F2A04", "#FFA16207", "#FFFACC15"),          // amber
            DeviceCategory.Media => ("#FF500724", "#FFBE185D", "#FFF472B6"),        // pink
            _ => ("#FF0F172A", "#FF334155", "#FF64748B"),                            // slate
        };
        var brush = new LinearGradientBrush(
            [
                new GradientStop(Hex(a), 0),
                new GradientStop(Hex(m), 0.55),
                new GradientStop(Hex(z), 1),
            ], new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        Brushes[category] = brush;
        return brush;
    }

    /// <summary>Resource key of the category's icon (Themes/Controls.xaml).</summary>
    public static string IconKey(DeviceCategory category) => category switch
    {
        DeviceCategory.Router => "GeoRouter",
        DeviceCategory.AccessPoint => "GeoWifi",
        DeviceCategory.Switch => "GeoSwitch",
        DeviceCategory.Nas => "GeoNas",
        DeviceCategory.Camera => "GeoCamera",
        DeviceCategory.Printer => "GeoPrinter",
        DeviceCategory.SmartHomeHub => "GeoSmartHome",
        DeviceCategory.DnsFilter => "GeoShield",
        DeviceCategory.Hypervisor => "GeoServer",
        DeviceCategory.Ups => "GeoUps",
        DeviceCategory.Media => "GeoMedia",
        _ => "GeoGlobe",
    };

    public static Geometry? Icon(DeviceCategory category) => Application.Current?.TryFindResource(IconKey(category)) as Geometry;

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);
}

/// <summary>DeviceCategory → tile gradient.</summary>
public sealed class DeviceCategoryBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        DeviceVisuals.CategoryBrush(value is DeviceCategory c ? c : DeviceCategory.Unknown);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>DeviceCategory → icon geometry.</summary>
public sealed class DeviceCategoryIconConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        DeviceVisuals.Icon(value is DeviceCategory c ? c : DeviceCategory.Unknown);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
