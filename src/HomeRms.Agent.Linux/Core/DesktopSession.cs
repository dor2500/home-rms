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
    public static void Notify(string title, string body, Action<string>? log = null, string? replaceKey = null, bool persistent = true)
    {
        if (!HasDisplay) return;
        var t = SafeText(title);
        var b = SafeText(body);
        _ = Task.Run(() =>
        {
            try
            {
                if (TryNotifySend(t, b, replaceKey, persistent)) return;
                // zenity talks to X directly (no session bus needed); --timeout closes it by itself.
                Run("zenity", ["--info", "--no-wrap", "--timeout=15", $"--title={t}", $"--text={b}"], TimeSpan.FromSeconds(20));
            }
            catch (Exception ex)
            {
                log?.Invoke($"[notice] could not show desktop notice: {ex.Message}");
            }
        });
    }

    // notify-send ids per replace key: a new notice with the same key updates the old bubble in place
    // instead of stacking another one (critical notices never time out in Cinnamon / GNOME).
    private static readonly Dictionary<string, string> NoticeIds = new();
    private static readonly object NoticeLock = new();

    private static bool TryNotifySend(string title, string body, string? replaceKey, bool persistent)
    {
        var notify = new List<string> { "notify-send", "-a", "Home RMS", "-p" };
        notify.AddRange(persistent ? ["-u", "critical"] : ["-u", "normal", "-t", "6000"]);
        // stock freedesktop icons: a warning while the screen is watched, plain info once it ended
        notify.AddRange(["-i", persistent ? "dialog-warning" : "dialog-information"]);
        lock (NoticeLock)
        {
            if (replaceKey is not null && NoticeIds.TryGetValue(replaceKey, out var prev)) notify.AddRange(["-r", prev]);
            notify.AddRange(["--", title, body]);

            string? output;
            if (Environment.IsPrivilegedProcess && ResolveDesktopUser() is { } user)
            {
                // root has no session bus of its own: post into the desktop user's bus.
                var display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
                output = Capture("runuser",
                [
                    "-u", user.Name, "--", "env",
                    $"DISPLAY={display}",
                    $"DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/{user.Uid}/bus",
                    .. notify
                ]);
            }
            else
            {
                output = Capture(notify[0], notify.Skip(1));
            }
            if (output is null) return false;
            var id = output.Trim();
            if (replaceKey is not null && id.Length > 0 && id.All(char.IsAsciiDigit)) NoticeIds[replaceKey] = id;
            return true;
        }
    }

    private static int _viewers;
    private static CancellationTokenSource? _pendingEnd;

    /// <summary>
    /// Shows "screen is being viewed" once while any viewer is connected. Quick stream restarts (quality
    /// or monitor changes, reconnects) do not produce extra notices; "ended" is shown a few seconds after
    /// the last viewer leaves and replaces the "being viewed" bubble.
    /// </summary>
    public static void ViewingStarted(string op, Action<string>? log)
    {
        CancellationTokenSource? cancel;
        bool first;
        lock (NoticeLock)
        {
            cancel = _pendingEnd; _pendingEnd = null;
            first = ++_viewers == 1 && cancel is null;
        }
        cancel?.Cancel();
        if (first)
            Notify(PromptLanguage.T("Home RMS: screen is being viewed"),
                PromptLanguage.T("'{0}' is now viewing this screen remotely.\nStop it: sudo HomeRmsAgent --revoke-sessions", op), log, "viewing");
    }

    public static void ViewingEnded(string op, Action<string>? log)
    {
        CancellationTokenSource cts;
        lock (NoticeLock)
        {
            if (--_viewers > 0) return;
            _viewers = 0;
            _pendingEnd?.Cancel();
            _pendingEnd = cts = new CancellationTokenSource();
        }
        _ = Task.Delay(TimeSpan.FromSeconds(4), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (NoticeLock) { if (_pendingEnd != cts) return; _pendingEnd = null; }
            Notify(PromptLanguage.T("Home RMS: screen viewing ended"), PromptLanguage.T("'{0}' is no longer viewing this screen.", op), log, "viewing", persistent: false);
        }, TaskScheduler.Default);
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

    /// <summary>
    /// Runs an X11 client tool (xrandr) in the desktop user's X session: as that user via runuser when the agent
    /// is root (DISPLAY / XAUTHORITY passed explicitly), else directly with the agent's own environment.
    /// Returns (exit code or null when the tool is missing, stdout, stderr); -1 = timed out and killed.
    /// </summary>
    public static (int? ExitCode, string Output, string Error) RunX11(string tool, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var argv = new List<string>();
        var file = tool;
        if (Environment.IsPrivilegedProcess && ResolveDesktopUser() is { } user)
        {
            file = "runuser";
            argv.AddRange(["-u", user.Name, "--", "env",
                $"DISPLAY={Environment.GetEnvironmentVariable("DISPLAY") ?? ""}",
                $"XAUTHORITY={Environment.GetEnvironmentVariable("XAUTHORITY") ?? ""}",
                tool]);
        }
        argv.AddRange(args);
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in argv) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return (null, "", "");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, "", "timed out");
            }
            return (p.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        }
        catch (Win32Exception) { return (null, "", $"{file} is not installed"); }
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
