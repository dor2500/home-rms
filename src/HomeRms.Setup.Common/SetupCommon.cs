using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace HomeRms.Setup;

/// <summary>Command-line switches shared by both setup programs.</summary>
internal static class SetupArgs
{
    public static bool Has(string[] args, params string[] flags) =>
        args.Any(a => flags.Any(f => a.Equals(f, StringComparison.OrdinalIgnoreCase)));

    public static string? Value(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    /// <summary><c>--silent</c> (also <c>/S</c>, <c>/silent</c>, <c>--quiet</c>): no window, no prompts.</summary>
    public static bool IsSilent(string[] args) => Has(args, "--silent", "/S", "/silent", "--quiet", "/quiet");

    /// <summary><c>--dir &lt;folder&gt;</c> (also <c>/D=&lt;folder&gt;</c>): install folder, made absolute.</summary>
    public static string? Dir(string[] args)
    {
        var dir = Value(args, "--dir")
                  ?? args.FirstOrDefault(a => a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))?[3..];
        return string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')));
    }
}

/// <summary>Plain-text log for unattended runs: %TEMP%\&lt;setup name&gt;.log.</summary>
internal static class SetupLog
{
    public static string PathFor(string name) => Path.Combine(Path.GetTempPath(), name + ".log");

    public static string Name { get; set; } = "HomeRms-Setup";

    public static void Write(string line)
    {
        try { File.AppendAllText(PathFor(Name), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); }
        catch { /* logging must never break setup */ }
    }
}

/// <summary>File, process, shortcut and clean-up helpers used by the Controller and Agent setups.</summary>
internal static class SetupOps
{
    public const string Publisher = "Home RMS (dor2500)";
    public const string ProjectUrl = "https://github.com/dor2500/home-rms";

    /// <summary>"3.0.0" — the setup's own version (Directory.Build.props), which is also the payload's version.</summary>
    public static string Version
    {
        get
        {
            var v = (Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly()).GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    // ---------------- running instances ----------------

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>Full image path of a process; works for elevated processes of the same user too.</summary>
    public static string? ImagePath(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>Processes named like <paramref name="exePath"/> that run exactly that file (other copies are left alone).</summary>
    public static List<Process> FindRunning(string exePath)
    {
        var list = new List<Process>();
        var full = Path.GetFullPath(exePath);
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(full)))
        {
            if (p.Id == Environment.ProcessId) continue;
            var image = ImagePath(p.Id);
            if (image is not null && string.Equals(Path.GetFullPath(image), full, StringComparison.OrdinalIgnoreCase)) list.Add(p);
            else p.Dispose();
        }
        return list;
    }

    /// <summary>Ends the processes: a polite close first, then Kill. False when one is still running (e.g. it runs elevated).</summary>
    public static bool TryStop(IReadOnlyCollection<Process> processes, int waitMs = 4000)
    {
        foreach (var p in processes)
        {
            try { if (!p.HasExited && p.CloseMainWindow()) p.WaitForExit(waitMs); } catch { }
            try { if (!p.HasExited) { p.Kill(entireProcessTree: false); p.WaitForExit(waitMs); } } catch { }
        }
        return processes.All(HasExited);
    }

    /// <summary>
    /// Ends processes this (non-elevated) setup cannot touch, typically a Home RMS app running as administrator,
    /// through an elevated taskkill (one UAC prompt). False if the prompt is declined or the processes survive.
    /// </summary>
    public static bool TryStopElevated(IReadOnlyCollection<Process> processes, int waitMs = 6000)
    {
        var alive = processes.Where(p => !HasExited(p)).ToList();
        if (alive.Count == 0) return true;
        try
        {
            using var tk = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                Arguments = "/F " + string.Join(" ", alive.Select(p => $"/PID {p.Id}")),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            tk?.WaitForExit(waitMs);
        }
        catch { return false; } // UAC declined
        foreach (var p in alive) try { p.WaitForExit(waitMs); } catch { }
        return alive.All(HasExited);
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; } catch { return false; }
    }

    // ---------------- files ----------------

    /// <summary>
    /// Writes <paramref name="target"/> from <paramref name="content"/>. When the old file is still locked by a
    /// running copy, it is renamed to "&lt;name&gt;.old-&lt;ticks&gt;" first (Windows allows renaming a running exe), and
    /// removed by the next install / uninstall.
    /// </summary>
    public static void WriteFile(string target, Stream content)
    {
        var temp = target + ".new";
        using (var fs = File.Create(temp)) content.CopyTo(fs);
        try
        {
            File.Move(temp, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var aside = $"{target}.old-{DateTime.UtcNow.Ticks}";
            File.Move(target, aside);
            File.Move(temp, target);
            SetupLog.Write($"{Path.GetFileName(target)} was in use; the old copy was moved to {Path.GetFileName(aside)}");
        }
        foreach (var old in OldCopies(target)) TryDelete(old);
    }

    /// <summary>Leftovers of earlier versions next to <paramref name="exe"/>: *.old-*, *.bak*, *.new.</summary>
    public static IEnumerable<string> OldCopies(string exe)
    {
        var dir = Path.GetDirectoryName(exe)!;
        if (!Directory.Exists(dir)) return [];
        var name = Path.GetFileName(exe);
        return Directory.EnumerateFiles(dir, name + ".*")
            .Where(f =>
            {
                var suffix = Path.GetFileName(f)[name.Length..];
                return suffix.StartsWith(".old", StringComparison.OrdinalIgnoreCase)
                       || suffix.StartsWith(".bak", StringComparison.OrdinalIgnoreCase)
                       || suffix.Equals(".new", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>Removes <paramref name="dir"/> only when it is empty (never a folder with other files in it).</summary>
    public static void DeleteDirIfEmpty(string? dir)
    {
        try
        {
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    /// <summary>
    /// Deletes files that are still in use, e.g. the running Uninstall.exe itself: a hidden PowerShell waits for
    /// this process to exit, deletes the files, then removes the folders that ended up empty (in the given order).
    /// </summary>
    public static void DeleteAfterExit(IEnumerable<string> files, IEnumerable<string?> dirsIfEmpty)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var f = string.Join(",", files.Select(Q));
        var d = string.Join(",", dirsIfEmpty.Where(x => !string.IsNullOrEmpty(x)).Select(x => Q(x!)));
        var script =
            $"$p = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; if ($p) {{ [void]$p.WaitForExit(60000) }}\n" +
            $"foreach ($f in @({f})) {{ for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $f); $i++) {{ Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; if (Test-Path -LiteralPath $f) {{ Start-Sleep -Milliseconds 250 }} }} }}\n" +
            $"foreach ($d in @({d})) {{ if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force)) {{ Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue }} }}\n";
        RunPowerShell(script, wait: false);
    }

    /// <summary>
    /// The single-file setup unpacks itself (WPF runtime + the embedded payload, several hundred MB) to
    /// %TEMP%\.net\&lt;name&gt;\&lt;hash&gt;. Remove that copy once this process has exited, so nothing large is left behind.
    /// </summary>
    public static void CleanExtractionAfterExit()
    {
        try
        {
            var dir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var netRoot = Path.Combine(Path.GetTempPath(), ".net") + Path.DirectorySeparatorChar;
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            if (!dir.StartsWith(netRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dir, Path.TrimEndingDirectorySeparator(exeDir ?? ""), StringComparison.OrdinalIgnoreCase))
                return; // not an extracted single-file bundle
            static string Q(string s) => "'" + s.Replace("'", "''") + "'";
            RunPowerShell(
                $"$p = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; if ($p) {{ [void]$p.WaitForExit(60000) }}\n" +
                $"for ($i = 0; $i -lt 20 -and (Test-Path -LiteralPath {Q(dir)}); $i++) {{ Remove-Item -LiteralPath {Q(dir)} -Recurse -Force -ErrorAction SilentlyContinue; if (Test-Path -LiteralPath {Q(dir)}) {{ Start-Sleep -Milliseconds 500 }} }}\n" +
                $"$parent = {Q(Path.GetDirectoryName(dir)!)}; if ((Test-Path -LiteralPath $parent) -and -not (Get-ChildItem -LiteralPath $parent -Force)) {{ Remove-Item -LiteralPath $parent -Force -ErrorAction SilentlyContinue }}\n",
                wait: false);
        }
        catch { }
    }

    // ---------------- shortcuts ----------------

    public static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
        RunPowerShell(
            "$ws = New-Object -ComObject WScript.Shell\n" +
            $"$s = $ws.CreateShortcut({Q(shortcutPath)})\n" +
            $"$s.TargetPath = {Q(targetPath)}\n" +
            $"$s.WorkingDirectory = {Q(workingDir)}\n" +
            $"$s.IconLocation = {Q(targetPath + ",0")}\n" +
            $"$s.Description = {Q(description)}\n" +
            "$s.Save()\n", wait: true);
    }

    /// <summary>Deletes a .lnk only when it points into <paramref name="installDir"/> (a shortcut of another copy stays).</summary>
    public static void DeleteShortcutInto(string shortcutPath, string installDir)
    {
        if (!File.Exists(shortcutPath)) return;
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var target = RunPowerShell($"(New-Object -ComObject WScript.Shell).CreateShortcut({Q(shortcutPath)}).TargetPath", wait: true)?.Trim();
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir)) + Path.DirectorySeparatorChar;
        if (string.IsNullOrEmpty(target) || target.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
            TryDelete(shortcutPath);
    }

    /// <summary>Runs a script in a hidden PowerShell (-EncodedCommand: no quoting problems with odd paths).</summary>
    private static string? RunPowerShell(string script, bool wait)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        try
        {
            var proc = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = wait,
                WorkingDirectory = Path.GetTempPath(), // never hold the install folder open
            });
            if (proc is null || !wait) { proc?.Dispose(); return null; }
            using (proc)
            {
                var output = proc.StandardOutput.ReadToEndAsync();
                proc.WaitForExit(15000);
                return output.Wait(1000) ? output.Result : null;
            }
        }
        catch (Exception ex)
        {
            SetupLog.Write($"powershell failed: {ex.Message}");
            return null;
        }
    }
}
