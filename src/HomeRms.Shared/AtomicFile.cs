using System.Text;

namespace HomeRms.Shared;

/// <summary>
/// Crash-safe settings persistence: content is written to a temp file in the same directory,
/// flushed to disk and then moved over the target, so a crash or power loss mid-write never
/// leaves a truncated (unreadable) settings file behind.
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string contents, bool privateOnly = false) =>
        WriteAllBytes(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents), privateOnly);

    public static void WriteAllBytes(string path, byte[] bytes, bool privateOnly = false)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            // Private files are created 0600 from the start (no window in which the content is world-readable).
            if (privateOnly && !OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmp, options))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort cleanup */ }
        }
    }

    /// <summary>
    /// Creates <paramref name="dir"/> (and parents) and, on Linux/macOS, restricts it to the owner (0700)
    /// so secrets inside it are not listable or readable by other local users. No-op ACL-wise on Windows.
    /// </summary>
    public static void EnsurePrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, ownerOnly);
        try
        {
            if ((File.GetUnixFileMode(dir) & ~ownerOnly) != 0)
                File.SetUnixFileMode(dir, ownerOnly); // tighten a directory created by an older version
        }
        catch { /* not the owner / read-only FS: the 0600 file modes still apply */ }
    }

    /// <summary>
    /// Copies an unreadable settings file aside (<c>name.corrupt-yyyyMMdd-HHmmss</c>) before it gets
    /// replaced by defaults, so the user's data can still be recovered by hand. Returns the backup
    /// path, or null when the file does not exist or could not be copied.
    /// </summary>
    public static string? PreserveCorrupt(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var backup = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, backup, overwrite: true);
            return backup;
        }
        catch
        {
            return null;
        }
    }
}
