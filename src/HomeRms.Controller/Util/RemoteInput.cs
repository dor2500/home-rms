using HomeRms.Shared.Protocol;

namespace HomeRms.Controller.Util;

/// <summary>
/// Remembers which remote keys and mouse buttons are currently held down (every KeyDown / MouseDown
/// actually written to the input stream) so they can all be released when the controller loses focus,
/// the input stream stops or full screen ends — otherwise the remote PC keeps a modifier "stuck".
/// Not thread-safe: used from the UI thread only.
/// </summary>
public sealed class HeldInputTracker
{
    private readonly List<int> _keys = new();     // in press order
    private readonly List<int> _buttons = new();  // in press order
    private int _lastX, _lastY;

    public IReadOnlyList<int> HeldKeys => _keys;
    public IReadOnlyList<int> HeldButtons => _buttons;
    public bool Any => _keys.Count > 0 || _buttons.Count > 0;

    /// <summary>Records the effect of an event that was sent to the agent.</summary>
    public void Track(InputEvent ev)
    {
        switch (ev.Kind)
        {
            case InputEvent.Types.Kind.KeyDown:
                if (!_keys.Contains(ev.KeyCode)) _keys.Add(ev.KeyCode); // auto-repeat sends KeyDown again
                break;
            case InputEvent.Types.Kind.KeyUp:
                _keys.Remove(ev.KeyCode);
                break;
            case InputEvent.Types.Kind.MouseMove:
                _lastX = ev.X; _lastY = ev.Y;
                break;
            case InputEvent.Types.Kind.MouseDown:
                _lastX = ev.X; _lastY = ev.Y;
                if (!_buttons.Contains(ev.Button)) _buttons.Add(ev.Button);
                break;
            case InputEvent.Types.Kind.MouseUp:
                _lastX = ev.X; _lastY = ev.Y;
                _buttons.Remove(ev.Button);
                break;
        }
    }

    /// <summary>Last absolute pointer position sent (0..65535), used for button releases outside the view.</summary>
    public (int X, int Y) LastPosition => (_lastX, _lastY);

    /// <summary>
    /// Builds the release events for everything held (mouse buttons at the last pointer position, then keys
    /// in reverse press order) and forgets them.
    /// </summary>
    public List<InputEvent> ReleaseAll()
    {
        var events = new List<InputEvent>(_keys.Count + _buttons.Count);
        for (var i = _buttons.Count - 1; i >= 0; i--)
            events.Add(new InputEvent { Kind = InputEvent.Types.Kind.MouseUp, X = _lastX, Y = _lastY, Button = _buttons[i] });
        for (var i = _keys.Count - 1; i >= 0; i--)
            events.Add(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = _keys[i] });
        _keys.Clear();
        _buttons.Clear();
        return events;
    }

    public void Clear()
    {
        _keys.Clear();
        _buttons.Clear();
    }
}

/// <summary>A key combination for the remote desktop "Keys" menu (Win32 virtual-key codes, pressed in order).</summary>
public sealed record RemoteKeyCombo(string Label, string Hint, params int[] Keys);

/// <summary>
/// Shortcuts that cannot be typed into the viewer because the local PC handles them first.
/// Ctrl+Alt+Del is deliberately absent: the secure attention sequence can only be raised by SendSAS
/// from a SYSTEM service, never by injected key events.
/// </summary>
public static class RemoteKeyCombos
{
    public const int VkTab = 0x09, VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkEscape = 0x1B,
        VkSnapshot = 0x2C, VkD = 0x44, VkL = 0x4C, VkR = 0x52, VkLWin = 0x5B, VkF4 = 0x73;

    public static readonly RemoteKeyCombo WinL = new("Win+L", "Lock the remote session", VkLWin, VkL);

    public static IReadOnlyList<RemoteKeyCombo> All { get; } =
    [
        new("Ctrl+Shift+Esc", "Task Manager", VkControl, VkShift, VkEscape),
        new("Win", "Start menu", VkLWin),
        new("Win+R", "Run dialog", VkLWin, VkR),
        new("Win+D", "Show desktop", VkLWin, VkD),
        new("Alt+Tab", "Switch to the previous window", VkAlt, VkTab),
        new("Alt+F4", "Close the active window", VkAlt, VkF4),
        WinL,
        new("PrintScreen", "Print Screen", VkSnapshot),
    ];

    /// <summary>Key downs in order, then key ups in reverse order.</summary>
    public static List<InputEvent> ToEvents(RemoteKeyCombo combo)
    {
        var events = new List<InputEvent>(combo.Keys.Length * 2);
        foreach (var k in combo.Keys)
            events.Add(new InputEvent { Kind = InputEvent.Types.Kind.KeyDown, KeyCode = k });
        for (var i = combo.Keys.Length - 1; i >= 0; i--)
            events.Add(new InputEvent { Kind = InputEvent.Types.Kind.KeyUp, KeyCode = combo.Keys[i] });
        return events;
    }
}

public static class RemoteScreenMath
{
    /// <summary>
    /// Maps a point in the viewer (Stretch=Uniform, letterboxed) to the agent's absolute 0..65535 range.
    /// Returns false outside the picture or while the frame / view size is unknown (0 would give NaN and
    /// a click at the top-left corner).
    /// </summary>
    public static bool TryMap(double px, double py, double viewW, double viewH, int frameW, int frameH, out int nx, out int ny,
        bool stretch = false)
    {
        nx = ny = 0;
        if (!(viewW > 0) || !(viewH > 0) || frameW <= 0 || frameH <= 0 || double.IsNaN(px) || double.IsNaN(py)) return false;

        // Stretch=Fill: the picture covers the whole view (independent X / Y scale); Uniform: letterboxed
        var (sx, sy) = Scale(viewW, viewH, frameW, frameH, stretch);
        var contentW = frameW * sx;
        var contentH = frameH * sy;
        if (!(contentW > 0) || !(contentH > 0)) return false;
        var fx = (px - (viewW - contentW) / 2) / contentW;
        var fy = (py - (viewH - contentH) / 2) / contentH;
        if (double.IsNaN(fx) || double.IsNaN(fy) || fx is < 0 or > 1 || fy is < 0 or > 1) return false;

        nx = (int)(fx * 65535);
        ny = (int)(fy * 65535);
        return true;
    }

    /// <summary>Horizontal / vertical picture scale for Stretch=Uniform (same factor) or Stretch=Fill.</summary>
    public static (double X, double Y) Scale(double viewW, double viewH, int frameW, int frameH, bool stretch)
    {
        if (frameW <= 0 || frameH <= 0) return (0, 0);
        if (stretch) return (viewW / frameW, viewH / frameH);
        var s = Math.Min(viewW / frameW, viewH / frameH);
        return (s, s);
    }
}
