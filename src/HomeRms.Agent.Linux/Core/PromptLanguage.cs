using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Linux.Core;

/// <summary>
/// Language of the consent / pairing dialogs and desktop notices: the person at the screen reads them,
/// so it follows the desktop session's locale, not the (root, systemd) agent's own.
/// Order: <c>--lang</c> / <c>HOMERMS_LANG</c>, then LC_ALL / LC_MESSAGES / LANG of the desktop user's
/// session processes, then the agent's own environment, then /etc/default/locale or /etc/locale.conf.
/// </summary>
public static class PromptLanguage
{
    /// <summary>Set from <c>--lang</c> (en, he, auto) at startup; HOMERMS_LANG is read when this is null.</summary>
    public static string? Override { get; set; }

    private static readonly object Gate = new();
    private static (string Lang, DateTime At)? _cached;

    /// <summary>"he" or "en" for the next prompt (cached for a minute: the desktop user rarely changes).</summary>
    public static string Current
    {
        get
        {
            var forced = L.Normalize(Override ?? Environment.GetEnvironmentVariable("HOMERMS_LANG"));
            if (forced is not null) return forced;
            lock (Gate)
            {
                if (_cached is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(1)) return c.Lang;
                var lang = Detect();
                _cached = (lang, DateTime.UtcNow);
                return lang;
            }
        }
    }

    /// <summary>Translates for the desktop user (see <see cref="Current"/>).</summary>
    public static string T(string english) => L.In(Current, english);

    public static string T(string englishFormat, params object?[] args) => L.In(Current, englishFormat, args);

    private static string Detect()
    {
        try
        {
            if (DesktopSession.DesktopUserId() is { } uid && FromUserProcesses(uid) is { } fromSession) return fromSession;
        }
        catch { /* fall through */ }

        var own = FromVariables(Environment.GetEnvironmentVariable("LC_ALL"), Environment.GetEnvironmentVariable("LC_MESSAGES"),
            Environment.GetEnvironmentVariable("LANG"));
        if (own is not null) return own;

        foreach (var f in new[] { "/etc/default/locale", "/etc/locale.conf" })
        {
            try
            {
                if (File.Exists(f) && FromEnvironText(File.ReadAllText(f).Replace('\n', '\0')) is { } sys) return sys;
            }
            catch { }
        }
        return L.English;
    }

    /// <summary>The first of LC_ALL, LC_MESSAGES, LANG that is set decides ("he_IL.UTF-8" → he; "C" → English).</summary>
    public static string? FromVariables(string? lcAll, string? lcMessages, string? lang)
    {
        var v = !string.IsNullOrWhiteSpace(lcAll) ? lcAll : !string.IsNullOrWhiteSpace(lcMessages) ? lcMessages : lang;
        if (string.IsNullOrWhiteSpace(v)) return null;
        return L.Normalize(v) ?? L.English;
    }

    /// <summary>Parses NUL-separated KEY=VALUE text (/proc/&lt;pid&gt;/environ, or a locale file with newlines → NUL).</summary>
    public static string? FromEnvironText(string environ)
    {
        string? lcAll = null, lcMsg = null, lang = null;
        foreach (var entry in environ.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var e = entry.Trim();
            var eq = e.IndexOf('=');
            if (eq <= 0) continue;
            var key = e[..eq];
            var val = e[(eq + 1)..].Trim().Trim('"', '\'');
            switch (key)
            {
                case "LC_ALL": lcAll = val; break;
                case "LC_MESSAGES": lcMsg = val; break;
                case "LANG": lang = val; break;
            }
        }
        return FromVariables(lcAll, lcMsg, lang);
    }

    /// <summary>Locale of the desktop user's graphical session: a process of that uid that has DISPLAY / WAYLAND_DISPLAY.</summary>
    private static string? FromUserProcesses(string uid)
    {
        if (!Directory.Exists("/proc")) return null;
        string? fallback = null;
        var checkedCount = 0;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            var pid = Path.GetFileName(dir);
            if (pid.Length == 0 || !pid.All(char.IsAsciiDigit)) continue;
            string status;
            try { status = File.ReadAllText(Path.Combine(dir, "status")); }
            catch { continue; }
            var uidLine = status.Split('\n').FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
            if (uidLine is null || uidLine.Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) != uid) continue;
            if (++checkedCount > 400) break;
            string environ;
            try { environ = File.ReadAllText(Path.Combine(dir, "environ")); }
            catch { continue; }
            var lang = FromEnvironText(environ);
            if (lang is null) continue;
            if (environ.Contains("DISPLAY=", StringComparison.Ordinal)) return lang; // a graphical-session process
            fallback ??= lang;
        }
        return fallback;
    }
}
