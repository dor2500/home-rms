using System.Diagnostics;
using HomeRms.Shared.Protocol;

namespace HomeRms.Agent.Linux.Features;

/// <summary>Injects mouse and keyboard events on Linux using xdotool (X11) when available.</summary>
public static class LinuxInputInjector
{
    private static readonly bool HasXdotool = CheckXdotool();

    /// <summary>False when xdotool is missing: remote mouse/keyboard input cannot be applied.</summary>
    public static bool IsAvailable => HasXdotool;

    public static void Apply(InputEvent e, int screenWidth, int screenHeight)
    {
        if (!HasXdotool) return;
        var px = (int)Math.Round(e.X / 65535.0 * Math.Max(1, screenWidth));
        var py = (int)Math.Round(e.Y / 65535.0 * Math.Max(1, screenHeight));
        var btn = e.Button switch { 1 => 3, 2 => 2, _ => 1 };

        switch (e.Kind)
        {
            case InputEvent.Types.Kind.MouseMove:
                Run($"mousemove {px} {py}");
                break;
            case InputEvent.Types.Kind.MouseDown:
                Run($"mousemove {px} {py} mousedown {btn}");
                break;
            case InputEvent.Types.Kind.MouseUp:
                Run($"mousemove {px} {py} mouseup {btn}");
                break;
            case InputEvent.Types.Kind.MouseWheel:
                var dir = e.Wheel > 0 ? 4 : 5;
                Run($"click {dir}");
                break;
            case InputEvent.Types.Kind.KeyDown:
                if (MapKey(e.KeyCode) is { } kd) Run($"keydown {kd}");
                break;
            case InputEvent.Types.Kind.KeyUp:
                if (MapKey(e.KeyCode) is { } ku) Run($"keyup {ku}");
                break;
        }
    }

    /// <summary>
    /// Windows virtual-key code -> X keysym name for xdotool. Includes the left/right modifier codes the WPF
    /// controller sends (VK_LCONTROL...), the Windows keys (Super, so the full-screen viewer's captured Win key
    /// opens the Cinnamon menu), PrintScreen, numpad and punctuation keys. Null = not mapped (ignored).
    /// </summary>
    public static string? MapKey(int vk) => vk switch
    {
        0x08 => "BackSpace",
        0x09 => "Tab",
        0x0C => "Clear",
        0x0D => "Return",
        0x10 or 0xA0 => "Shift_L",
        0xA1 => "Shift_R",
        0x11 or 0xA2 => "Control_L",
        0xA3 => "Control_R",
        0x12 or 0xA4 => "Alt_L",
        0xA5 => "ISO_Level3_Shift", // AltGr
        0x13 => "Pause",
        0x14 => "Caps_Lock",
        0x1B => "Escape",
        0x2C => "Print",
        0x5B => "Super_L",
        0x5C => "Super_R",
        0x5D => "Menu",
        0x90 => "Num_Lock",
        0x91 => "Scroll_Lock",
        >= 0x60 and <= 0x69 => $"KP_{vk - 0x60}",
        0x6A => "KP_Multiply",
        0x6B => "KP_Add",
        0x6D => "KP_Subtract",
        0x6E => "KP_Decimal",
        0x6F => "KP_Divide",
        0xBA => "semicolon",
        0xBB => "equal",
        0xBC => "comma",
        0xBD => "minus",
        0xBE => "period",
        0xBF => "slash",
        0xC0 => "grave",
        0xDB => "bracketleft",
        0xDC => "backslash",
        0xDD => "bracketright",
        0xDE => "apostrophe",
        0xE2 => "less",
        0x20 => "space",
        0x21 => "Prior",
        0x22 => "Next",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2D => "Insert",
        0x2E => "Delete",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)(vk + 32)).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        _ => null
    };

    private static bool CheckXdotool()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "which",
                Arguments = "xdotool",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(1000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    private static void Run(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "xdotool",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(200);
        }
        catch { }
    }
}
