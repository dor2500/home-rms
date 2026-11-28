using HomeRms.Controller.Util;
using HomeRms.Shared.Display;

/// <summary>RDP-style full screen: hook key classification, mode selection, resolution requests, Fill mapping (pure).</summary>
internal static class FullScreenChecks
{
    public static void Run(Action<bool, string> check)
    {
        // ---- keyboard hook classification ----
        HookKeyAction C(int vk, bool down = true, bool ctrl = false, bool alt = false, bool injected = false, bool capturing = true) =>
            FullScreenKeys.Classify(vk, down, ctrl, alt, injected, capturing);

        check(C(0x5B) == HookKeyAction.Forward && C(0x5C) == HookKeyAction.Forward, "hook: Win keys go to the remote");
        check(C(0x09, alt: true) == HookKeyAction.Forward, "hook: Alt+Tab goes to the remote");
        check(C(0x1B, alt: true) == HookKeyAction.Forward && C(0x1B, ctrl: true) == HookKeyAction.Forward, "hook: Alt+Esc / Ctrl+Esc go to the remote");
        check(C(0x2C) == HookKeyAction.Forward && C(0x73, alt: true) == HookKeyAction.Forward, "hook: PrintScreen and Alt+F4 go to the remote");
        check(C(0x1B) == HookKeyAction.Forward, "hook: plain Esc goes to the remote in full screen");
        check(C(0x41) == HookKeyAction.Forward && C(0xA2) == HookKeyAction.Forward, "hook: ordinary keys and modifiers are forwarded in order");
        check(C(0x03, ctrl: true, alt: true) == HookKeyAction.ToggleFullScreen && C(0x13, ctrl: true, alt: true) == HookKeyAction.ToggleFullScreen,
            "hook: Ctrl+Alt+Break (VK_CANCEL or VK_PAUSE) toggles full screen");
        check(C(0x03, down: false, ctrl: true, alt: true) == HookKeyAction.Swallow, "hook: the Break key-up of the toggle is swallowed");
        check(C(0x13) == HookKeyAction.Forward && C(0x13, ctrl: true) == HookKeyAction.Forward, "hook: Pause without Ctrl+Alt goes to the remote");
        check(C(0x7A) == HookKeyAction.ToggleFullScreen && C(0x7A, down: false) == HookKeyAction.Swallow, "hook: F11 toggles full screen");
        check(C(0x5B, capturing: false) == HookKeyAction.PassThrough, "hook: nothing is captured outside full screen / without input control");
        check(C(0x5B, injected: true) == HookKeyAction.PassThrough, "hook: injected keys pass through (no feedback loops)");
        check(C(0) == HookKeyAction.PassThrough && C(0xFF) == HookKeyAction.PassThrough, "hook: invalid key codes pass through");
        check(FullScreenKeys.IsShellShortcut(0x5B, false, false) && FullScreenKeys.IsShellShortcut(0x09, false, true) &&
              !FullScreenKeys.IsShellShortcut(0x09, false, false) && !FullScreenKeys.IsShellShortcut(0x41, true, true),
            "hook: shell-shortcut table (Win, Alt+Tab yes; Tab, Ctrl+Alt+A no)");

        bool ctrlDown = false, altDown = false, shiftDown = false;
        FullScreenKeys.TrackModifier(0xA2, true, ref ctrlDown, ref altDown, ref shiftDown);
        FullScreenKeys.TrackModifier(0xA5, true, ref ctrlDown, ref altDown, ref shiftDown);
        check(ctrlDown && altDown && !shiftDown, "hook: left Ctrl / right Alt tracked as held");
        FullScreenKeys.TrackModifier(0xA3, false, ref ctrlDown, ref altDown, ref shiftDown);
        FullScreenKeys.TrackModifier(0x12, false, ref ctrlDown, ref altDown, ref shiftDown);
        check(!ctrlDown && !altDown, "hook: modifier releases tracked (left / right / generic codes)");

        // ---- closest display mode ----
        DisplayMode[] modes =
        [
            new(1920, 1080, 60), new(1920, 1080, 144), new(2560, 1440, 60), new(1600, 900, 60),
            new(1280, 1024, 60), new(1280, 720, 60), new(1024, 768, 60), new(800, 600, 60),
        ];
        check(DisplayModes.SelectClosest(modes, 1920, 1080) == new DisplayMode(1920, 1080, 144), "modes: exact match picks the highest refresh");
        check(DisplayModes.SelectClosest(modes, 1920, 1080, preferredHz: 60) == new DisplayMode(1920, 1080, 60), "modes: exact match keeps the current refresh");
        check(DisplayModes.SelectClosest(modes, 1680, 945) == new DisplayMode(1600, 900, 60), "modes: same aspect ratio that fits wins (1680x945 -> 1600x900)");
        check(DisplayModes.SelectClosest(modes, 1366, 1100) is { Width: 1280, Height: 1024 }, "modes: no same-aspect fit -> largest fitting mode");
        check(DisplayModes.SelectClosest(modes, 3440, 1440) is { Width: 2560, Height: 1440 }, "modes: ultrawide -> largest fitting mode");
        check(DisplayModes.SelectClosest(modes, 700, 500) is { Width: 800, Height: 600 }, "modes: everything too big -> smallest mode");
        check(DisplayModes.SelectClosest([], 1920, 1080) is null, "modes: no modes -> null");
        check(DisplayModes.Validate(1920, 1080) is null && DisplayModes.Validate(639, 480) is not null && DisplayModes.Validate(640, 4321) is not null
              && DisplayModes.Validate(7681, 1080) is not null && DisplayModes.Validate(7680, 4320) is null, "modes: request bounds 640..7680 x 480..4320");

        // ---- resolution requests ----
        check(ResolutionMatch.RequestFor(1920, 1080) == (1920, 1080), "match: monitor size requested as-is");
        check(ResolutionMatch.RequestFor(1365.6, 767.4) == (1364, 766), "match: window size floored to even numbers");
        check(ResolutionMatch.RequestFor(500, 400) is null && ResolutionMatch.RequestFor(double.NaN, 1080) is null, "match: too small / NaN sizes are not requested");
        check(ResolutionMatch.Matches(1920, 1080, 1920, 1080) && !ResolutionMatch.Matches(1280, 720, 1920, 1080), "match: 1:1 detection");

        // ---- Fill (stretch) mapping ----
        check(RemoteScreenMath.TryMap(50, 2, 100, 100, 1920, 1080, out _, out var fy, stretch: true) && fy == (int)(0.02 * 65535),
            "fill: the whole view maps onto the picture (no letterbox bars)");
        check(RemoteScreenMath.TryMap(100, 100, 100, 100, 1920, 1080, out var ex, out var ey, stretch: true) && ex == 65535 && ey == 65535,
            "fill: bottom-right corner maps to 65535");
        check(RemoteScreenMath.Scale(200, 100, 100, 100, stretch: true) == (2, 1) && RemoteScreenMath.Scale(200, 100, 100, 100, stretch: false) == (1, 1),
            "fill vs fit scale factors");
    }
}
