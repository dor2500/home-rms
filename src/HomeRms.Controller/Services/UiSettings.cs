using System.IO;
using System.Text.Json;
using HomeRms.Shared;

namespace HomeRms.Controller.Services;

/// <summary>Shell layout preferences, persisted to %AppData%\HomeRMS\ui-settings.json.</summary>
public sealed class UiSettings
{
    public bool ConsoleOpen { get; set; }
    public double ConsoleHeight { get; set; } = 220;
    public string ConsoleFilter { get; set; } = "All";
    public bool SidebarCollapsed { get; set; } = true;
    /// <summary>Active UI theme: "Dark" (default) or "Light".</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>UI language: "auto" (follow Windows, default), "en" or "he".</summary>
    public string Language { get; set; } = "auto";
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    /// <summary>Remote desktop picture scaling when sizes differ: "Fit" (letterbox, default) or "Fill" (stretch).</summary>
    public string RemoteScaleMode { get; set; } = "Fit";
    /// <summary>Full screen asks the agent to switch to this monitor's resolution (restored on exit).</summary>
    public bool MatchResolutionInFullScreen { get; set; } = true;
    /// <summary>Windowed viewer asks the agent for the viewer's size whenever the window is resized.</summary>
    public bool MatchResolutionToWindow { get; set; }
    /// <summary>Full-screen connection bar stays visible instead of auto-hiding.</summary>
    public bool ConnectionBarPinned { get; set; }

    /// <summary>Remote-desktop quality preset chosen per endpoint (key: StreamPresets.EndpointKey, value: StreamPreset name).</summary>
    public Dictionary<string, string> StreamPresetByEndpoint { get; set; } = new();

    /// <summary>Home: most recent sessions first (key: StreamPresets.EndpointKey).</summary>
    public List<string> RecentEndpoints { get; set; } = new();
    /// <summary>Home: favourite endpoints (key: StreamPresets.EndpointKey).</summary>
    public List<string> FavoriteEndpoints { get; set; } = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeRMS", "ui-settings.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? new UiSettings();
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable: fall back to defaults (the file is rewritten on the next save).
            LogBus.Publish(LogBus.Activity, "Settings", $"ui-settings.json could not be read ({ex.Message}); using default layout.");
        }
        return new UiSettings();
    }

    /// <summary>Screenshot runs: never write overrides (--lang / --theme) back to disk.</summary>
    public static bool ReadOnly { get; set; }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            // Preferences are best-effort, but say so instead of failing silently.
            LogBus.Publish(LogBus.Activity, "Settings", $"Could not save ui-settings.json: {ex.Message}");
        }
    }
}
