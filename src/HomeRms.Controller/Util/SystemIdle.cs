using System.Runtime.InteropServices;

namespace HomeRms.Controller.Util;

/// <summary>
/// Time since the last keyboard / mouse / touch input anywhere in this Windows session (GetLastInputInfo).
/// Used by the console auto-lock so working in another app or on the remote screen counts as activity.
/// </summary>
public static class SystemIdle
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>Idle time of the interactive session, or null when Windows cannot report it.</summary>
    public static TimeSpan? GetIdleTime()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return null;
        // Both values are in the same 32-bit millisecond clock; unchecked subtraction handles its 49.7-day wrap.
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }
}
