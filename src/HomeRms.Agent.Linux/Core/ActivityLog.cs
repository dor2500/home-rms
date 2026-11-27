namespace HomeRms.Agent.Linux.Core;

/// <summary>
/// Thread-safe record of everything the Linux agent does on behalf of a remote operator.
/// Surfaced live to stdout (journald under systemd), kept in memory up to <see cref="MaxLines"/>
/// lines, and optionally appended to a private (0600) log file.
/// </summary>
public sealed class ActivityLog : IDisposable
{
    public const int MaxLines = 5000;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private StreamWriter? _file;

    /// <param name="filePath">Optional log file (e.g. from <c>--log-file</c>); null = stdout/journald only.</param>
    public ActivityLog(string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var full = Path.GetFullPath(filePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var options = new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.Read,
            };
            // Typed shell commands end up in this log: never world-readable.
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _file = new StreamWriter(new FileStream(full, options)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[log] could not open log file '{filePath}': {ex.Message} (logging to stdout only)");
        }
    }

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines) _lines.Dequeue();
            try { _file?.WriteLine(line); }
            catch { /* disk full / revoked: keep running, stdout still has it */ }
        }
        Console.WriteLine(line);
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _lines.ToArray();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }
}
