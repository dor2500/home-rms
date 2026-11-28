using System.Globalization;
using System.IO;
using System.Text.Json;

namespace HomeRms.Shared.Localization;

/// <summary>
/// Shared English / Hebrew (עברית) string catalog for every Home RMS app.
/// <para>
/// English is the source of truth: the key of every entry IS the English text, so
/// <c>L.T("Connect")</c> returns "Connect" in English and "התחבר" in Hebrew, and a string that
/// has no Hebrew entry simply stays English. Formatted strings use <c>{0}</c> placeholders:
/// <c>L.T("Connected to {0}", host)</c>.
/// </para>
/// The Hebrew values live in embedded <c>Localization/*.he.json</c> files (one object per file,
/// English key → Hebrew value), split by app only to keep them readable.
/// </summary>
public static class L
{
    public const string English = "en";
    public const string Hebrew = "he";

    /// <summary>Settings value meaning "follow the operating system language".</summary>
    public const string Auto = "auto";

    private static readonly object Gate = new();
    private static Dictionary<string, string>? _enToHe;
    private static Dictionary<string, string>? _heToEn;
    private static string _language = DetectOsLanguage();

    /// <summary>Active UI language: <see cref="English"/> or <see cref="Hebrew"/>.</summary>
    public static string Language => _language;

    public static bool IsHebrew => _language == Hebrew;

    /// <summary>True when the active language is written right to left.</summary>
    public static bool IsRightToLeft => IsHebrew;

    /// <summary>Raised after <see cref="SetLanguage"/> changes the active language.</summary>
    public static event Action? LanguageChanged;

    /// <summary>
    /// Normalizes a stored preference or culture name: "he", "iw", "he-IL", "he_IL.UTF-8" → "he";
    /// "en*" → "en"; anything else (null, "", "auto", unknown) → null, meaning "follow the OS".
    /// </summary>
    public static string? Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return null;
        var l = lang.Trim().ToLowerInvariant();
        if (l is Auto or "system" or "c" or "posix") return null;
        if (l.StartsWith("he") || l.StartsWith("iw")) return Hebrew;
        if (l.StartsWith("en")) return English;
        return null;
    }

    /// <summary>Hebrew when the OS UI culture is Hebrew (he / legacy iw), otherwise English.</summary>
    public static string DetectOsLanguage()
    {
        try
        {
            var c = CultureInfo.CurrentUICulture;
            return Normalize(c.TwoLetterISOLanguageName) ?? Normalize(c.Name) ?? English;
        }
        catch
        {
            return English;
        }
    }

    /// <summary>The language a preference resolves to: the preference itself, or the OS language for auto / unknown.</summary>
    public static string Resolve(string? preference) => Normalize(preference) ?? DetectOsLanguage();

    /// <summary>Sets the active language from a preference ("en", "he", "auto"/null = OS).</summary>
    public static void SetLanguage(string? preference)
    {
        var next = Resolve(preference);
        if (next == _language) return;
        _language = next;
        LanguageChanged?.Invoke();
    }

    /// <summary>Translates English text into the active language (falls back to English).</summary>
    public static string T(string english) => In(_language, english);

    /// <summary>Translates a composite format string, then fills its {0}, {1}… placeholders.</summary>
    public static string T(string englishFormat, params object?[] args) => In(_language, englishFormat, args);

    /// <summary>Translates English text into a specific language (used when the audience differs from the app's own language).</summary>
    public static string In(string? language, string english)
    {
        if (string.IsNullOrEmpty(english) || Normalize(language) != Hebrew) return english;
        return EnToHe.TryGetValue(english, out var he) ? he : english;
    }

    public static string In(string? language, string englishFormat, params object?[] args)
    {
        var fmt = In(language, englishFormat);
        if (args is null || args.Length == 0) return fmt;
        try
        {
            return string.Format(CultureInfo.CurrentCulture, fmt, args);
        }
        catch (FormatException)
        {
            // A broken translation must never hide the message: fall back to the English format.
            try { return string.Format(CultureInfo.CurrentCulture, englishFormat, args); }
            catch (FormatException) { return englishFormat; }
        }
    }

    /// <summary>Looks up the Hebrew text for an exact English string.</summary>
    public static bool TryGetHebrew(string english, out string hebrew)
    {
        if (english is not null && EnToHe.TryGetValue(english, out var he)) { hebrew = he; return true; }
        hebrew = english ?? "";
        return false;
    }

    /// <summary>Reverse lookup (Hebrew → English) used when switching an already-translated UI back to English.</summary>
    public static bool TryGetEnglish(string hebrew, out string english)
    {
        if (hebrew is not null && HeToEn.TryGetValue(hebrew, out var en)) { english = en; return true; }
        english = hebrew ?? "";
        return false;
    }

    /// <summary>The whole English → Hebrew catalog (read-only; for tests and tooling).</summary>
    public static IReadOnlyDictionary<string, string> HebrewCatalog => EnToHe;

    /// <summary>Raw catalog files (resource name → JSON text), so tests can look for duplicate keys the dictionary hides.</summary>
    public static IEnumerable<(string Name, string Json)> CatalogSources()
    {
        var asm = typeof(L).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.EndsWith(".he.json", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n))
        {
            using var s = asm.GetManifestResourceStream(name);
            if (s is null) continue;
            using var r = new StreamReader(s);
            yield return (name, r.ReadToEnd());
        }
    }

    private static Dictionary<string, string> EnToHe
    {
        get
        {
            if (_enToHe is not null) return _enToHe;
            lock (Gate)
            {
                if (_enToHe is not null) return _enToHe;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (_, json) in CatalogSources())
                {
                    try
                    {
                        var part = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                        if (part is null) continue;
                        foreach (var (en, he) in part)
                            if (!string.IsNullOrEmpty(he)) map[en] = he;
                    }
                    catch (JsonException)
                    {
                        // A damaged catalog file only costs its translations (English stays).
                    }
                }
                _enToHe = map;
                return map;
            }
        }
    }

    private static Dictionary<string, string> HeToEn
    {
        get
        {
            if (_heToEn is not null) return _heToEn;
            lock (Gate)
            {
                if (_heToEn is not null) return _heToEn;
                var d = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (en, he) in EnToHe) d.TryAdd(he, en);
                _heToEn = d;
                return d;
            }
        }
    }
}

/// <summary>
/// Per-app language preference ("en", "he" or "auto"), stored as a one-word text file under the
/// user's application-data folder (%AppData%\HomeRMS on Windows, ~/.config/HomeRMS on Linux/macOS).
/// </summary>
public static class LanguagePreference
{
    public static string PathFor(string app) => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HomeRMS", $"{app}.language");

    /// <summary>The stored preference, or "auto" when none / unreadable.</summary>
    public static string Load(string app)
    {
        try
        {
            var p = PathFor(app);
            if (File.Exists(p))
            {
                var v = File.ReadAllText(p).Trim();
                return L.Normalize(v) ?? L.Auto;
            }
        }
        catch { /* best effort */ }
        return L.Auto;
    }

    public static void Save(string app, string preference)
    {
        try
        {
            var p = PathFor(app);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
            File.WriteAllText(p, L.Normalize(preference) ?? L.Auto);
        }
        catch { /* best effort: the language simply is not remembered */ }
    }

    /// <summary>Loads the preference for <paramref name="app"/> and activates it.</summary>
    public static string Apply(string app)
    {
        var pref = Load(app);
        L.SetLanguage(pref);
        return pref;
    }
}
