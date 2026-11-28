using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HomeRms.Agent.Core;
using HomeRms.Shared.Display;
using HomeRms.Shared.Protocol;

namespace HomeRms.Agent.Features;

/// <summary>
/// Reads and changes display modes. The real implementation talks to Windows (ChangeDisplaySettingsEx);
/// tests inject a fake so the loopback run never touches the test PC's real display.
/// </summary>
public interface IDisplaySetter
{
    /// <summary>Every mode the display supports (same orientation / colour depth as now).</summary>
    IReadOnlyList<DisplayMode> GetModes(int monitorIndex);

    /// <summary>The active mode, or null when the monitor does not exist.</summary>
    DisplayMode? GetCurrent(int monitorIndex);

    /// <summary>Switches to <paramref name="mode"/> without saving it to the registry. Null = success, else the error.</summary>
    string? Apply(int monitorIndex, DisplayMode mode);
}

/// <summary>
/// "Match my display" for the Windows agent: switches a monitor to the supported mode closest to the
/// controller's screen, remembers the original mode, and puts it back on request, when the last viewing
/// session ends, when the user stops the session and when the agent exits. Every change is audited.
/// </summary>
public sealed class DisplayResolutionController : IDisposable
{
    /// <summary>A stream restart (preset / monitor switch, reconnect) must not bounce the resolution.</summary>
    public static readonly TimeSpan RestoreDelayAfterLastViewer = TimeSpan.FromSeconds(5);

    private readonly IDisplaySetter _setter;
    private readonly ActivityLog _log;
    private readonly object _gate = new();
    private readonly Dictionary<int, DisplayMode> _original = new();
    private CancellationTokenSource? _pendingRestore;

    public DisplayResolutionController(IDisplaySetter setter, ActivityLog log)
    {
        _setter = setter;
        _log = log;
    }

    /// <summary>Monitors whose mode was changed and not restored yet (for tests / diagnostics).</summary>
    public IReadOnlyCollection<int> ChangedMonitors
    {
        get { lock (_gate) return _original.Keys.ToArray(); }
    }

    public DisplayResolutionReply Change(int monitorIndex, int width, int height, string operatorName)
    {
        if (DisplayModes.Validate(width, height) is { } invalid)
            return new DisplayResolutionReply { Ok = false, Message = invalid };

        lock (_gate)
        {
            CancelPendingRestoreLocked();
            var current = _setter.GetCurrent(monitorIndex);
            if (current is null)
                return new DisplayResolutionReply { Ok = false, Message = $"Display {monitorIndex + 1} does not exist." };

            var target = DisplayModes.SelectClosest(_setter.GetModes(monitorIndex), width, height, current.Value.RefreshHz);
            if (target is null)
                return Reply(false, current.Value, "The display reported no usable modes.");

            if (target.Value.Width == current.Value.Width && target.Value.Height == current.Value.Height)
                return Reply(true, current.Value, target.Value.Width == width && target.Value.Height == height
                    ? "Already at the requested resolution."
                    : $"{current.Value.Width}x{current.Value.Height} is already the closest supported mode.");

            var error = _setter.Apply(monitorIndex, target.Value);
            if (error is not null)
            {
                _log.Write($"[display] '{operatorName}' could not switch display {monitorIndex + 1} to {target}: {error}");
                return Reply(false, current.Value, error);
            }

            _original.TryAdd(monitorIndex, current.Value); // keep the very first original across several changes
            _log.Write($"[display] '{operatorName}' switched display {monitorIndex + 1} from {current} to {target} (asked {width}x{height}); restored when viewing ends");
            var exact = target.Value.Width == width && target.Value.Height == height;
            return Reply(true, target.Value, exact ? $"Switched to {target.Value.Width}x{target.Value.Height}."
                : $"{width}x{height} is not supported here; switched to the closest mode {target.Value.Width}x{target.Value.Height}.");
        }
    }

    public DisplayResolutionReply Restore(int monitorIndex, string operatorName)
    {
        lock (_gate)
        {
            CancelPendingRestoreLocked();
            var current = _setter.GetCurrent(monitorIndex) ?? default;
            if (!_original.TryGetValue(monitorIndex, out var original))
                return Reply(true, current, "Nothing to restore: the resolution was not changed.");
            var error = RestoreLocked(monitorIndex, original, $"requested by '{operatorName}'");
            return error is null ? Reply(true, original, $"Restored {original.Width}x{original.Height}.") : Reply(false, current, error);
        }
    }

    /// <summary>Puts every changed monitor back (user stopped the session, agent exits).</summary>
    public void RestoreAll(string reason)
    {
        lock (_gate)
        {
            CancelPendingRestoreLocked();
            foreach (var (monitor, original) in _original.ToArray())
                RestoreLocked(monitor, original, reason);
        }
    }

    /// <summary>The last viewer left: restore after a short grace period unless a new change / viewer comes first.</summary>
    public void ScheduleRestoreAll(string reason)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_original.Count == 0) return;
            CancelPendingRestoreLocked();
            _pendingRestore = cts = new CancellationTokenSource();
        }
        _ = Task.Delay(RestoreDelayAfterLastViewer, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (_gate) { if (!ReferenceEquals(_pendingRestore, cts)) return; }
            RestoreAll(reason);
        }, TaskScheduler.Default);
    }

    /// <summary>A viewer (re)connected: keep the changed resolution.</summary>
    public void CancelScheduledRestore()
    {
        lock (_gate) CancelPendingRestoreLocked();
    }

    private void CancelPendingRestoreLocked()
    {
        _pendingRestore?.Cancel();
        _pendingRestore = null;
    }

    private string? RestoreLocked(int monitor, DisplayMode original, string reason)
    {
        var error = _setter.Apply(monitor, original);
        if (error is null)
        {
            _original.Remove(monitor);
            _log.Write($"[display] display {monitor + 1} restored to {original} ({reason})");
        }
        else
        {
            _log.Write($"[display] could not restore display {monitor + 1} to {original} ({reason}): {error}");
        }
        return error;
    }

    private static DisplayResolutionReply Reply(bool ok, DisplayMode mode, string message) =>
        new() { Ok = ok, Width = mode.Width, Height = mode.Height, Message = message };

    public void Dispose() => RestoreAll("agent exiting");
}

/// <summary>ChangeDisplaySettingsEx on the monitor's GDI device (\\.\DISPLAYn). Dynamic only: never written to the registry.</summary>
[SupportedOSPlatform("windows")]
public sealed class Win32DisplaySetter : IDisplaySetter
{
    public IReadOnlyList<DisplayMode> GetModes(int monitorIndex)
    {
        var device = DeviceOf(monitorIndex);
        if (device is null || !TryRead(device, ENUM_CURRENT_SETTINGS, out var cur)) return [];
        var modes = new HashSet<DisplayMode>();
        var dm = NewDevMode();
        for (var i = 0; EnumDisplaySettingsEx(device, i, ref dm, 0); i++)
        {
            // Same orientation and colour depth as now: a "closest mode" must never rotate the screen or drop to 16-bit
            if (dm.dmDisplayOrientation == cur.dmDisplayOrientation && dm.dmBitsPerPel == cur.dmBitsPerPel)
                modes.Add(new DisplayMode(dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency));
            dm = NewDevMode();
        }
        return modes.ToList();
    }

    public DisplayMode? GetCurrent(int monitorIndex)
    {
        var device = DeviceOf(monitorIndex);
        return device is not null && TryRead(device, ENUM_CURRENT_SETTINGS, out var dm)
            ? new DisplayMode(dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency)
            : null;
    }

    public string? Apply(int monitorIndex, DisplayMode mode)
    {
        var device = DeviceOf(monitorIndex);
        if (device is null || !TryRead(device, ENUM_CURRENT_SETTINGS, out var dm)) return $"Display {monitorIndex + 1} does not exist.";
        dm.dmPelsWidth = mode.Width;
        dm.dmPelsHeight = mode.Height;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;
        if (mode.RefreshHz > 0)
        {
            dm.dmDisplayFrequency = mode.RefreshHz;
            dm.dmFields |= DM_DISPLAYFREQUENCY;
        }

        var test = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (test != DISP_CHANGE_SUCCESSFUL) return $"The driver rejected {mode} ({Describe(test)}).";
        var result = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, 0, IntPtr.Zero); // 0 = dynamic, not saved
        return result == DISP_CHANGE_SUCCESSFUL ? null : $"Switching to {mode} failed ({Describe(result)}).";
    }

    private static string? DeviceOf(int monitorIndex)
    {
        // Same numbering as StreamScreen / InputInjector: 0 = primary, n = Screen.AllScreens[n]
        if (monitorIndex == 0) return System.Windows.Forms.Screen.PrimaryScreen?.DeviceName;
        var screens = System.Windows.Forms.Screen.AllScreens;
        return monitorIndex > 0 && monitorIndex < screens.Length ? screens[monitorIndex].DeviceName : null;
    }

    private static bool TryRead(string device, int mode, out DEVMODE dm)
    {
        dm = NewDevMode();
        return EnumDisplaySettingsEx(device, mode, ref dm, 0);
    }

    private static DEVMODE NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>(), dmDeviceName = "", dmFormName = "" };

    private static string Describe(int code) => code switch
    {
        DISP_CHANGE_RESTART => "a restart is required",
        -1 => "failed",
        -2 => "mode not supported",
        -3 => "registry error",
        -4 => "bad flags",
        -5 => "bad parameters",
        -6 => "bad dual-view",
        _ => $"code {code}"
    };

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int CDS_TEST = 0x00000002;
    private const int DISP_CHANGE_SUCCESSFUL = 0, DISP_CHANGE_RESTART = 1;
    private const int DM_PELSWIDTH = 0x00080000, DM_PELSHEIGHT = 0x00100000, DM_DISPLAYFREQUENCY = 0x00400000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode, int dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, int dwflags, IntPtr lParam);
}
