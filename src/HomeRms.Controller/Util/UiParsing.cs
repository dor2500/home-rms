using HomeRms.Shared.Localization;
using System.Globalization;
using System.IO;
using System.Text.Json;
using HomeRms.Controller.Services;
using HomeRms.Shared;

namespace HomeRms.Controller.Util;

/// <summary>Culture-independent parsing of numbers typed into settings fields.</summary>
public static class UiParsing
{
    /// <summary>
    /// Parses a decimal number written with either '.' or ',' as the decimal separator, whatever the
    /// Windows region is ("85.5" and "85,5" both mean 85.5). Thousands separators are not accepted.
    /// </summary>
    public static bool TryParseDouble(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().Replace(',', '.');
        if (s.Count(c => c == '.') > 1) return false;
        return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                   CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }
}

/// <summary>
/// Console auto-lock after inactivity (no input anywhere on this PC): Off / 5 / 15 / 30 minutes / 1 / 2 / 4 hours.
/// Persisted on its own in %AppData%\HomeRMS\auto-lock.json (UiSettings lives in Services/, owned elsewhere;
/// fold <see cref="Minutes"/> into it when convenient).
/// </summary>
public static class AutoLockSetting
{
    public const int DefaultMinutes = 30;
    public static IReadOnlyList<int> Choices { get; } = [0, 5, 15, 30, 60, 120, 240];

    /// <summary>Any stored value becomes one of <see cref="Choices"/> (unknown values fall back to the default).</summary>
    public static int Normalize(int minutes) => Choices.Contains(minutes) ? minutes : DefaultMinutes;

    public static string Label(int minutes) => minutes <= 0 ? L.T("Off") : minutes == 60 ? L.T("1 hour") : minutes > 60 ? L.T("{0} hours", minutes / 60) : L.T("{0} minutes", minutes);

    private sealed class Stored
    {
        public int Minutes { get; set; } = DefaultMinutes;
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeRMS", "auto-lock.json");

    public static int Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return Normalize(JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath))?.Minutes ?? DefaultMinutes);
        }
        catch (Exception ex)
        {
            LogBus.Publish(LogBus.Activity, "Settings", $"auto-lock.json could not be read ({ex.Message}); using {DefaultMinutes} minutes.");
        }
        return DefaultMinutes;
    }

    public static void Save(int minutes)
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(new Stored { Minutes = Normalize(minutes) }));
        }
        catch (Exception ex)
        {
            LogBus.Publish(LogBus.Activity, "Settings", $"Could not save auto-lock.json: {ex.Message}");
        }
    }
}
