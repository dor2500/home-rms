using HomeRms.Agent.Linux.Core;
using HomeRms.Shared.Display;
using HomeRms.Shared.Protocol;

namespace HomeRms.Agent.Linux.Features;

/// <summary>
/// Size of the X screen as last set by <see cref="LinuxDisplayResolution"/>. The continuous ffmpeg capture
/// grabs a fixed size, so StreamScreen watches <see cref="Version"/> and restarts the capture at the new size;
/// SendInput maps mouse positions with the new bounds.
/// </summary>
public static class ScreenGeometry
{
    private static long _version;
    private static (int W, int H)? _size;
    private static readonly object Gate = new();

    public static long Version => Interlocked.Read(ref _version);

    /// <summary>The size set by the last resolution change (null = never changed: query the X server).</summary>
    public static (int Width, int Height)? Size
    {
        get { lock (Gate) return _size; }
    }

    public static void Changed(int width, int height)
    {
        lock (Gate) _size = (width, height);
        Interlocked.Increment(ref _version);
    }

    /// <summary>The current X screen size: the last applied size, else what the X server reports.</summary>
    public static (int Width, int Height) Current()
    {
        if (Size is { } s) return s;
        using var cap = new LinuxScreenCapturer();
        return cap.PrimaryBounds;
    }
}

/// <summary>
/// "Match my display" on X11 with xrandr: switches the primary (or first connected) output to the requested
/// size, creating the mode with <c>cvt</c> + <c>xrandr --newmode / --addmode</c> when the output does not list it
/// (headless boxes with a forced HDMI output usually only know a few modes). Only that one output's mode is
/// changed (never <c>--off</c> / <c>--auto</c> / other outputs), the original mode is restored on request,
/// a few seconds after the last viewer leaves, when sessions are revoked and when the agent exits, and the
/// desktop shell (Cinnamon) is checked after every change: if it died, the original mode is put back.
/// </summary>
public sealed class LinuxDisplayResolution
{
    public static readonly TimeSpan RestoreDelayAfterLastViewer = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(10);

    public delegate (int? ExitCode, string Output, string Error) Runner(string tool, IReadOnlyList<string> args, TimeSpan timeout);

    private readonly ActivityLog _log;
    private readonly Runner _run;
    private readonly object _gate = new();
    private (string Output, string Mode, string? Rate, int W, int H)? _original;
    private int _viewers;
    private CancellationTokenSource? _pendingRestore;

    public LinuxDisplayResolution(ActivityLog log, Runner? runner = null)
    {
        _log = log;
        _run = runner ?? DesktopSession.RunX11;
    }

    public DisplayResolutionReply Change(int width, int height, string op)
    {
        if (DisplayModes.Validate(width, height) is { } invalid) return Fail(invalid);
        if (!IsX11) return Fail("Resolution changes need an X11 session (DISPLAY set, not Wayland).");

        lock (_gate)
        {
            CancelPendingRestoreLocked();
            if (QueryOutput(out var error) is not { } output) return Fail(error!);
            if (output.CurrentMode is { } cur && cur.Width == width && cur.Height == height)
                return Reply(true, width, height, "Already at the requested resolution.");

            var mode = XrandrModes.FindExact(output, width, height)?.Name;
            if (mode is null)
            {
                mode = CreateMode(output.Name, width, height, out error);
                if (mode is null) return Fail(error!, output.Width, output.Height);
            }

            var original = _original ?? (output.CurrentMode is { } c && XrandrModes.IsSafeName(c.Name)
                ? (output.Name, c.Name, c.CurrentRate, c.Width, c.Height)
                : ((string, string, string?, int, int)?)null);

            var shellWasRunning = CinnamonRunning();
            if (!SetMode(output.Name, mode, null, out error))
            {
                _log.Write($"[display] '{op}' could not switch {output.Name} to {mode}: {error}");
                return Fail(error!, output.Width, output.Height);
            }
            _original = original;
            ScreenGeometry.Changed(width, height);
            _log.Write($"[display] '{op}' switched {output.Name} from {original?.W}x{original?.H} to {width}x{height} ({mode}); restored when viewing ends");

            if (shellWasRunning && !WaitForShell())
            {
                _log.Write("[display] the desktop shell (cinnamon) stopped after the resolution change: restoring the original mode");
                RestoreLocked("desktop shell stopped after the change");
                return Fail("The desktop shell stopped after the change, so the original resolution was restored.");
            }
            return Reply(true, width, height, $"Switched {output.Name} to {width}x{height}.");
        }
    }

    public DisplayResolutionReply Restore(string op)
    {
        lock (_gate)
        {
            CancelPendingRestoreLocked();
            if (_original is null)
            {
                var (w, h) = ScreenGeometry.Current();
                return Reply(true, w, h, "Nothing to restore: the resolution was not changed.");
            }
            var o = _original.Value;
            var error = RestoreLocked($"requested by '{op}'");
            return error is null ? Reply(true, o.W, o.H, $"Restored {o.W}x{o.H}.") : Fail(error);
        }
    }

    public void RestoreAll(string reason)
    {
        lock (_gate)
        {
            CancelPendingRestoreLocked();
            if (_original is not null) RestoreLocked(reason);
        }
    }

    /// <summary>A screen stream opened: keep a changed resolution.</summary>
    public void ViewerStarted()
    {
        lock (_gate)
        {
            _viewers++;
            CancelPendingRestoreLocked();
        }
    }

    /// <summary>A screen stream closed: after the last one, restore after a short grace period (stream restarts).</summary>
    public void ViewerEnded()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            _viewers = Math.Max(0, _viewers - 1);
            if (_viewers > 0 || _original is null) return;
            CancelPendingRestoreLocked();
            _pendingRestore = cts = new CancellationTokenSource();
        }
        _ = Task.Delay(RestoreDelayAfterLastViewer, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (_gate)
            {
                if (!ReferenceEquals(_pendingRestore, cts) || _viewers > 0) return;
                _pendingRestore = null;
                if (_original is not null) RestoreLocked("viewing ended");
            }
        }, TaskScheduler.Default);
    }

    private void CancelPendingRestoreLocked()
    {
        _pendingRestore?.Cancel();
        _pendingRestore = null;
    }

    private string? RestoreLocked(string reason)
    {
        if (_original is not { } o) return null;
        if (!SetMode(o.Output, o.Mode, o.Rate, out var error))
        {
            _log.Write($"[display] could not restore {o.Output} to {o.Mode} ({reason}): {error}");
            return error;
        }
        _original = null;
        ScreenGeometry.Changed(o.W, o.H);
        _log.Write($"[display] {o.Output} restored to {o.W}x{o.H} ({reason})");
        return null;
    }

    private static bool IsX11 =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private XrandrOutput? QueryOutput(out string? error)
    {
        var (code, stdout, stderr) = _run("xrandr", ["--query"], ToolTimeout);
        if (code is null or 127) { error = "xrandr is not installed (sudo apt install x11-xserver-utils)."; return null; }
        if (code != 0) { error = $"xrandr --query failed: {First(stderr)}"; return null; }
        var output = XrandrModes.PickOutput(XrandrModes.ParseQuery(stdout));
        if (output is null || !XrandrModes.IsSafeName(output.Name)) { error = "xrandr reports no connected output."; return null; }
        error = null;
        return output;
    }

    /// <summary>cvt → xrandr --newmode (an existing name is fine) → --addmode. Returns the mode name.</summary>
    private string? CreateMode(string output, int width, int height, out string? error)
    {
        var cvtArgs = XrandrModes.CvtArguments(width, height, out error);
        if (cvtArgs is null) return null;
        // cvt (xserver-xorg-core / libxcvt-utils); gtf (x11-xserver-utils, next to xrandr) prints the same format
        var tool = "cvt";
        var (code, stdout, stderr) = _run(tool, cvtArgs, ToolTimeout);
        if (code is null or 127)
        {
            tool = "gtf";
            (code, stdout, stderr) = _run(tool, cvtArgs, ToolTimeout);
        }
        if (code is null or 127) { error = "Neither cvt nor gtf is installed (sudo apt install x11-xserver-utils)."; return null; }
        if (code != 0) { error = $"{tool} failed: {First(stderr)}"; return null; }
        var modeline = XrandrModes.ParseCvt(stdout, width, height);
        if (modeline is null) { error = $"{tool} printed an unexpected modeline."; return null; }

        // A mode left over from an earlier session already exists globally: --newmode then fails, which is fine.
        var (newCode, _, newErr) = _run("xrandr", ["--newmode", .. modeline.NewModeArguments], ToolTimeout);
        if (newCode != 0 && !newErr.Contains("BadName", StringComparison.OrdinalIgnoreCase))
            _log.Write($"[display] xrandr --newmode {modeline.Name}: {First(newErr)} (trying --addmode anyway)");

        var (addCode, _, addErr) = _run("xrandr", ["--addmode", output, modeline.Name], ToolTimeout);
        if (addCode != 0 && !addErr.Contains("BadMatch", StringComparison.OrdinalIgnoreCase))
        {
            error = $"xrandr --addmode {output} {modeline.Name} failed: {First(addErr)}";
            return null;
        }
        _log.Write($"[display] created mode {modeline.Name} on {output} ({tool} {width}x{height} 60)");
        return modeline.Name;
    }

    private bool SetMode(string output, string mode, string? rate, out string? error)
    {
        error = null;
        if (!XrandrModes.IsSafeName(output) || !XrandrModes.IsSafeName(mode)) { error = "Unsafe output or mode name."; return false; }
        List<string> args = ["--output", output, "--mode", mode];
        if (XrandrModes.IsSafeRate(rate)) args.AddRange(["--rate", rate!]);
        var (code, _, stderr) = _run("xrandr", args, ToolTimeout);
        if (code == 0) return true;
        error = code is null or 127 ? "xrandr is not installed." : $"xrandr --output {output} --mode {mode} failed: {First(stderr)}";
        return false;
    }

    private bool CinnamonRunning() => _run("pgrep", ["-x", "cinnamon"], TimeSpan.FromSeconds(3)).ExitCode == 0;

    /// <summary>Gives the shell time to re-layout (and cinnamon-session time to respawn it after a crash).</summary>
    private bool WaitForShell()
    {
        Thread.Sleep(1500);
        for (var i = 0; i < 8; i++)
        {
            if (CinnamonRunning()) return true;
            Thread.Sleep(750);
        }
        return CinnamonRunning();
    }

    private static string First(string text)
    {
        var line = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return line.Length == 0 ? "no details" : line.Length > 200 ? line[..200] : line;
    }

    private static DisplayResolutionReply Reply(bool ok, int w, int h, string message) => new() { Ok = ok, Width = w, Height = h, Message = message };

    private static DisplayResolutionReply Fail(string message, int w = 0, int h = 0) => Reply(false, w, h, message);
}
