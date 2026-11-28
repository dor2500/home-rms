using HomeRms.Shared.Display;

namespace HomeRms.Controller.Util;

/// <summary>What the full-screen low-level keyboard hook does with one key event.</summary>
public enum HookKeyAction
{
    /// <summary>Let Windows / the controller handle it normally (not captured).</summary>
    PassThrough,
    /// <summary>Swallow it locally and send it to the remote PC (Win, Alt+Tab, Alt+Esc, Ctrl+Esc, PrintScreen...).</summary>
    Forward,
    /// <summary>Swallow it and toggle full screen (Ctrl+Alt+Break like mstsc, or F11).</summary>
    ToggleFullScreen,
    /// <summary>Swallow it and do nothing (the key-up of a toggle shortcut).</summary>
    Swallow,
}

/// <summary>
/// Pure key classification for the full-screen keyboard capture (WH_KEYBOARD_LL), like mstsc's
/// "apply Windows key combinations on the remote computer": while the full-screen viewer has focus every
/// key goes to the remote PC, so shell shortcuts never reach the local desktop. Ctrl+Alt+Del is the one
/// exception: Windows handles the secure attention sequence below any hook, so it is never seen here.
/// </summary>
public static class FullScreenKeys
{
    public const int VkCancel = 0x03, VkPause = 0x13, VkF11 = 0x7A;
    public const int VkLShift = 0xA0, VkRShift = 0xA1, VkLControl = 0xA2, VkRControl = 0xA3, VkLMenu = 0xA4, VkRMenu = 0xA5;
    public const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;

    /// <param name="vk">KBDLLHOOKSTRUCT.vkCode.</param>
    /// <param name="isDown">WM_KEYDOWN / WM_SYSKEYDOWN.</param>
    /// <param name="ctrl">A Ctrl key is held (tracked by the hook, the key itself excluded).</param>
    /// <param name="alt">An Alt key is held.</param>
    /// <param name="injected">LLKHF_INJECTED: synthesized by software (never captured, avoids feedback loops).</param>
    /// <param name="capturing">Full screen, focused, input control on.</param>
    public static HookKeyAction Classify(int vk, bool isDown, bool ctrl, bool alt, bool injected, bool capturing)
    {
        if (!capturing || injected || vk is <= 0 or > 0xFE) return HookKeyAction.PassThrough;

        // Ctrl+Alt+Break: Windows reports Break as VK_CANCEL while Ctrl is down (VK_PAUSE on some keyboards)
        if (vk is VkCancel or VkPause && ctrl && alt)
            return isDown ? HookKeyAction.ToggleFullScreen : HookKeyAction.Swallow;
        if (vk == VkF11 && !ctrl && !alt)
            return isDown ? HookKeyAction.ToggleFullScreen : HookKeyAction.Swallow;

        return HookKeyAction.Forward;
    }

    /// <summary>True for keys whose shortcuts the local shell would steal (shown in the bar's tooltip and tests).</summary>
    public static bool IsShellShortcut(int vk, bool ctrl, bool alt) => vk switch
    {
        0x5B or 0x5C => true,            // Win keys (Start, Win+R, Win+D, Win+L...)
        0x2C => true,                    // PrintScreen (Snipping Tool)
        0x09 => alt,                     // Alt+Tab
        0x1B => alt || ctrl,             // Alt+Esc, Ctrl+Esc (Start), Ctrl+Shift+Esc (Task Manager)
        0x73 => alt,                     // Alt+F4 would close the controller
        0x20 => alt,                     // Alt+Space: window menu
        _ => false
    };

    /// <summary>Tracks Ctrl / Alt / Shift from the hook's own events (left / right / generic codes).</summary>
    public static void TrackModifier(int vk, bool isDown, ref bool ctrl, ref bool alt, ref bool shift)
    {
        switch (vk)
        {
            case VkLControl or VkRControl or VkControl: ctrl = isDown; break;
            case VkLMenu or VkRMenu or VkMenu: alt = isDown; break;
            case VkLShift or VkRShift or VkShift: shift = isDown; break;
        }
    }
}

/// <summary>How the remote picture is scaled when its size differs from the view.</summary>
public enum RemoteScaleMode
{
    /// <summary>Keep the aspect ratio (letterbox / pillarbox). Default.</summary>
    Fit,
    /// <summary>Stretch to fill the view exactly (no bars, aspect may change).</summary>
    Fill,
}

/// <summary>Pure helpers for "match remote resolution" requests.</summary>
public static class ResolutionMatch
{
    /// <summary>
    /// The size to ask the agent for, from a local pixel size (monitor in full screen, canvas in a window):
    /// rounded down to even numbers (encoders and cvt prefer them); null when outside the allowed range.
    /// </summary>
    public static (int Width, int Height)? RequestFor(double pixelWidth, double pixelHeight)
    {
        if (!double.IsFinite(pixelWidth) || !double.IsFinite(pixelHeight)) return null;
        var w = (int)Math.Floor(pixelWidth) / 2 * 2;
        var h = (int)Math.Floor(pixelHeight) / 2 * 2;
        return DisplayModes.Validate(w, h) is null ? (w, h) : null;
    }

    /// <summary>True when a remote frame exactly matches the local area (picture shown 1:1, no bars, no scaling).</summary>
    public static bool Matches(int frameW, int frameH, int localW, int localH) =>
        frameW > 0 && frameH > 0 && Math.Abs(frameW - localW) <= 2 && Math.Abs(frameH - localH) <= 2;
}
