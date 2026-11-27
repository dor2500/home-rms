using System.Text;

namespace HomeRms.Agent.Core;

/// <summary>
/// Thread-safe, append-only record of everything the agent does on behalf of a
/// remote operator. It is surfaced live in the tray's activity window so the
/// person at the machine can always see what is happening. This visibility is a
/// core part of what makes the tool consent-based rather than covert.
/// <para>
/// The in-memory view keeps the last <see cref="MaxLines"/> lines; every line is also appended to a
/// daily file (<c>%ProgramData%\HomeRMS\logs</c> when elevated, else <c>%LOCALAPPDATA%\HomeRMS\logs</c>)
/// kept for <see cref="RetentionDays"/> days. Control characters in logged values are escaped, so a
/// remote shell command or certificate name cannot forge extra log lines.
/// </para>
/// </summary>
public sealed class ActivityLog
{
    public const int MaxLines = 5000;
    public const int RetentionDays = 30;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly string? _dir;
    private readonly string _filePrefix;
    private static readonly string? MirrorFile = Environment.GetEnvironmentVariable("HOMERMS_LOG_FILE");

    public event Action<string>? LineAdded;

    /// <summary>Logs to the default per-machine / per-user log folder.</summary>
    public ActivityLog() : this(DefaultDirectory()) { }

    /// <param name="logDirectory">Folder for the daily log files; null = memory only (tests).</param>
    public ActivityLog(string? logDirectory)
    {
        _filePrefix = OperatingSystem.IsWindows() && SecureDirectory.IsSystem() ? "agent-system-" : "agent-";
        _dir = logDirectory;
        if (_dir is null) return;
        try
        {
            Directory.CreateDirectory(_dir);
            PruneOldFiles(_dir, DateTime.Now);
        }
        catch { _dir = null; }
    }

    /// <summary>Folder of the daily log files, or null when logging to memory only.</summary>
    public string? LogDirectory => _dir;

    public static string DefaultDirectory()
    {
        if (OperatingSystem.IsWindows() && SecureDirectory.IsElevated())
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HomeRMS", "logs");
            try { SecureDirectory.EnsureAdminOnly(dir); } catch { /* best effort: still log there */ }
            return dir;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS", "logs");
    }

    public void Write(string message)
    {
        var now = DateTime.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss}  {Escape(message)}";
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines) _lines.Dequeue();

            if (_dir is not null)
            {
                try { File.AppendAllText(Path.Combine(_dir, $"{_filePrefix}{now:yyyyMMdd}.log"), line + Environment.NewLine); } catch { }
            }
            // Optional extra mirror for troubleshooting (set HOMERMS_LOG_FILE)
            if (MirrorFile is not null)
            {
                try { File.AppendAllText(MirrorFile, line + Environment.NewLine); } catch { }
            }
        }
        LineAdded?.Invoke(line);
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _lines.ToArray();
    }

    /// <summary>Escapes CR / LF / other control characters so one call always produces exactly one line.</summary>
    public static string Escape(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        if (!message.Any(char.IsControl)) return message;
        var sb = new StringBuilder(message.Length + 8);
        foreach (var c in message)
        {
            switch (c)
            {
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c)) sb.Append($"\\u{(int)c:X4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Deletes this agent's daily log files older than <see cref="RetentionDays"/>.</summary>
    public static int PruneOldFiles(string dir, DateTime now)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "agent-*.log"))
        {
            try
            {
                var stamp = Path.GetFileNameWithoutExtension(file).Split('-').Last();
                if (DateTime.TryParseExact(stamp, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day) && (now.Date - day).TotalDays > RetentionDays)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch { }
        }
        return removed;
    }
}
