using System.ComponentModel;
using System.Diagnostics;

namespace HomeRms.Agent.Linux.Core;

/// <summary>
/// The graphical session the agent can show dialogs / notifications on. Under systemd the agent runs as
/// root without a desktop; DISPLAY / XAUTHORITY (and optionally HOMERMS_DESKTOP_USER) come from
/// /etc/default/homerms-agent so consent prompts and "being watched" notices reach the logged-in user.
/// </summary>
public static class DesktopSession
{
    public static bool HasDisplay =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>Strips everything that could be read as shell, Pango markup or a CLI option.</summary>
    public static string SafeText(string s) =>
        new string((s ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' or ':' or '(' or ')' or ',' or '\'' or '\n')
            .ToArray()).TrimStart('-');

    /// <summary>
    /// Shows a desktop notification without blocking the caller (fire and forget). Uses notify-send in the
    /// desktop user's session bus (via runuser when the agent is root), falling back to a zenity info box.
    /// </summary>
    public static void Notify(string title, string body, Action<string>? log = null)
    {
        if (!HasDisplay) return;
        var t = SafeText(title);
        var b = SafeText(body);
        _ = Task.Run(() =>
        {
            try
            {
                if (TryNotifySend(t, b)) return;
                // zenity talks to X directly (no session bus needed); --timeout closes it by itself.
                Run("zenity", ["--info", "--no-wrap", "--timeout=15", $"--title={t}", $"--text={b}"], TimeSpan.FromSeconds(20));
            }
            catch (Exception ex)
            {
                log?.Invoke($"[notice] could not show desktop notice: {ex.Message}");
            }
        });
    }

    private static bool TryNotifySend(string title, string body)
    {
        string[] notify = ["notify-send", "-u", "critical", "-a", "Home RMS", "--", title, body];
        if (Environment.IsPrivilegedProcess && ResolveDesktopUser() is { } user)
        {
            // root has no session bus of its own: post into the desktop user's bus.
            var display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
            string[] args =
            [
                "-u", user.Name, "--", "env",
                $"DISPLAY={display}",
                $"DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/{user.Uid}/bus",
                .. notify
            ];
            return Run("runuser", args, TimeSpan.FromSeconds(10)) == 0;
        }
        return Run(notify[0], notify[1..], TimeSpan.FromSeconds(10)) == 0;
    }

    /// <summary>Numeric uid of the desktop user when the agent runs as root (null otherwise / unknown).</summary>
    public static string? DesktopUserId() => Environment.IsPrivilegedProcess ? ResolveDesktopUser()?.Uid : null;

    /// <summary>HOMERMS_DESKTOP_USER, else the owner of $XAUTHORITY (the user whose X display this is).</summary>
    private static (string Name, string Uid)? ResolveDesktopUser()
    {
        var name = Environment.GetEnvironmentVariable("HOMERMS_DESKTOP_USER");
        if (string.IsNullOrWhiteSpace(name))
        {
            var xauth = Environment.GetEnvironmentVariable("XAUTHORITY");
            if (string.IsNullOrWhiteSpace(xauth) || !File.Exists(xauth)) return null;
            name = Capture("stat", ["-c", "%U", "--", xauth])?.Trim();
        }
        if (string.IsNullOrWhiteSpace(name) || name == "root" || name.StartsWith('-')) return null;
        var uid = Capture("id", ["-u", "--", name])?.Trim();
        return string.IsNullOrEmpty(uid) || !uid.All(char.IsAsciiDigit) ? null : (name, uid);
    }

    /// <summary>
    /// Runs a tool and returns its exit code; null when the tool is not installed. A process still running
    /// after <paramref name="timeout"/> is killed (with its children) and reported as -1.
    /// </summary>
    public static int? Run(string tool, IEnumerable<string> args, TimeSpan timeout)
    {
        Process? proc;
        try
        {
            var psi = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            proc = Process.Start(psi);
        }
        catch (Win32Exception) { return null; } // not installed
        if (proc is null) return null;
        using (proc)
        {
            if (!proc.WaitForExit(timeout))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(2000); } catch { }
                return -1;
            }
            return proc.ExitCode;
        }
    }

    private static string? Capture(string tool, IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? output : null;
        }
        catch { return null; }
    }
}
