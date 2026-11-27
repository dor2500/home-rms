using System.Diagnostics;

namespace HomeRms.Agent.Linux.Features;

/// <summary>Pure helpers for DeployPackage / KillProcess (public so the Linux checks can exercise them).</summary>
public static class LinuxProcessRules
{
    public static readonly IReadOnlySet<string> AllowedDeployExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".deb", ".rpm", ".sh", ".appimage"
    };

    /// <summary>The controller sends "AUTO" for "pick silent flags yourself" (a Windows-installer notion): no arguments here.</summary>
    public static string NormalizeDeployArgs(string? raw)
    {
        var a = (raw ?? "").Trim();
        return string.Equals(a, "AUTO", StringComparison.OrdinalIgnoreCase) ? "" : a;
    }

    /// <summary>
    /// Builds the installer command for a staged package. The package path is passed as a positional
    /// argument ("$1"), never spliced into a bash -c string; operator arguments only reach .sh / .AppImage.
    /// </summary>
    public static ProcessStartInfo BuildDeployCommand(string extension, string packagePath, string customArgs, out string display)
    {
        var name = Path.GetFileName(packagePath);
        var args = NormalizeDeployArgs(customArgs);
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        switch (extension.ToLowerInvariant())
        {
            case ".deb":
                psi.FileName = "/bin/bash";
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("export DEBIAN_FRONTEND=noninteractive; dpkg -i -- \"$1\" || apt-get install -f -y");
                psi.ArgumentList.Add("homerms-deploy");
                psi.ArgumentList.Add(packagePath);
                display = $"dpkg -i {name}";
                break;
            case ".rpm":
                psi.FileName = "/bin/bash";
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("rpm -Uvh -- \"$1\" || dnf install -y -- \"$1\"");
                psi.ArgumentList.Add("homerms-deploy");
                psi.ArgumentList.Add(packagePath);
                display = $"rpm -Uvh {name}";
                break;
            case ".appimage":
                // Executed directly (made executable by the caller); arguments are parsed, not shell-evaluated.
                psi.FileName = packagePath;
                psi.Arguments = args;
                display = args.Length == 0 ? name : $"{name} {args}";
                break;
            case ".sh":
                psi.FileName = "/bin/bash";
                psi.Arguments = $"\"{packagePath}\"{(args.Length == 0 ? "" : " " + args)}";
                display = args.Length == 0 ? $"bash {name}" : $"bash {name} {args}";
                break;
            default:
                throw new ArgumentException($"Unsupported package extension '{extension}'.", nameof(extension));
        }
        return psi;
    }

    /// <summary>
    /// Null when <paramref name="pid"/> may be terminated, else the reason it is refused: init (PID 1) and
    /// invalid PIDs, the agent itself and the agent's parent (systemd / the launching shell).
    /// </summary>
    public static string? KillRefusal(int pid, int selfPid, int? parentPid)
    {
        if (pid <= 1) return pid == 1 ? "PID 1 (init / systemd) cannot be terminated." : $"Invalid PID {pid}.";
        if (pid == selfPid) return "Refusing to terminate the Home RMS agent itself (stop the homerms-agent service on the device instead).";
        if (parentPid is { } ppid && pid == ppid) return "Refusing to terminate the Home RMS agent's parent process.";
        return null;
    }

    /// <summary>Parent PID from /proc/self/stat ("pid (comm) state ppid ..."); null when unavailable.</summary>
    public static int? ParentPid(string? statLine = null)
    {
        try
        {
            statLine ??= File.ReadAllText("/proc/self/stat");
            var close = statLine.LastIndexOf(')');
            if (close < 0) return null;
            var fields = statLine[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 2 && int.TryParse(fields[1], out var ppid) ? ppid : null;
        }
        catch { return null; }
    }
}
