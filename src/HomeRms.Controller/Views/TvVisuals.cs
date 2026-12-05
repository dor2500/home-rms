using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeRms.Shared.Tv;

namespace HomeRms.Controller.Views;

/// <summary>Brand tints, app monograms and image decoding shared by the TV tiles, the Add TV drawer and the TV session.</summary>
public static class TvVisuals
{
    private static readonly Dictionary<TvBrand, Brush> BrandBrushes = new();

    /// <summary>Fixed-hue gradient for a brand (reads on the dark and the light theme).</summary>
    public static Brush BrandBrush(TvBrand brand)
    {
        if (BrandBrushes.TryGetValue(brand, out var b)) return b;
        var (a, m, z) = brand switch
        {
            TvBrand.WebOs => ("#FF4A0420", "#FFA50034", "#FFF43F5E"),     // LG magenta
            TvBrand.AndroidTv => ("#FF053B33", "#FF0F8A6A", "#FF34D399"), // Google TV green / teal
            TvBrand.Samsung => ("#FF0B1A4F", "#FF1428A0", "#FF3B82F6"),   // Samsung blue
            TvBrand.Roku => ("#FF2A0E4A", "#FF6C3C97", "#FFA78BFA"),      // Roku purple
            TvBrand.Sony => ("#FF0F172A", "#FF334155", "#FF94A3B8"),      // Sony slate
            _ => ("#FF4A2A04", "#FFB45309", "#FFFBBF24"),                  // Vizio amber
        };
        var brush = new LinearGradientBrush(
            [
                new GradientStop(Hex(a), 0),
                new GradientStop(Hex(m), 0.55),
                new GradientStop(Hex(z), 1),
            ], new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        BrandBrushes[brand] = brush;
        return brush;
    }

    /// <summary>Tile tint for an app without an icon: well-known apps keep their colour, others get a stable hue.</summary>
    public static Brush AppTint(string title)
    {
        var t = title.ToLowerInvariant();
        string? known =
            t.Contains("netflix") ? "#FFE50914" :
            t.Contains("youtube") ? "#FFFF0033" :
            t.Contains("prime") || t.Contains("amazon") ? "#FF00A8E1" :
            t.Contains("disney") ? "#FF113CCF" :
            t.Contains("spotify") ? "#FF1DB954" :
            t.Contains("plex") ? "#FFE5A00D" :
            t.Contains("apple") ? "#FF1C1C1E" :
            t.Contains("hbo") || t.Contains("max") ? "#FF5822B4" :
            t.Contains("twitch") ? "#FF9146FF" :
            t.Contains("browser") || t.Contains("chrome") || t.Contains("web") ? "#FF2563EB" :
            t.Contains("live tv") || t.Contains("tv guide") ? "#FFDC2626" : null;
        Color top;
        if (known is not null) top = Hex(known);
        else
        {
            var hash = 0;
            foreach (var c in title) hash = unchecked(hash * 31 + c);
            top = FromHsl(Math.Abs(hash % 360), 0.55, 0.42);
        }
        var bottom = Color.FromArgb(255, (byte)(top.R * 0.62), (byte)(top.G * 0.62), (byte)(top.B * 0.62));
        var brush = new LinearGradientBrush(top, bottom, 90);
        brush.Freeze();
        return brush;
    }

    /// <summary>One or two letters for an app tile ("Netflix" → "N", "Prime Video" → "PV").</summary>
    public static string Monogram(string title)
    {
        var words = title.Split([' ', '-', '_', '.', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 0 && char.IsLetterOrDigit(w[0])).ToList();
        if (words.Count == 0) return title.Length > 0 ? title[..1].ToUpperInvariant() : "?";
        if (words.Count == 1) return words[0][..1].ToUpperInvariant();
        return string.Concat(words[0][0], words[1][0]).ToUpperInvariant();
    }

    /// <summary>Decodes PNG / JPEG / BMP / GIF bytes into a frozen bitmap, or null (SVG, damaged data).</summary>
    public static BitmapSource? Decode(byte[]? data, int decodeWidth = 0)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(data);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);

    private static Color FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}

/// <summary>XAML: <c>Background="{Binding Brand, Converter={StaticResource TvBrandBrush}}"</c>.</summary>
public sealed class TvBrandBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is TvBrand b ? TvVisuals.BrandBrush(b) : Brushes.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
