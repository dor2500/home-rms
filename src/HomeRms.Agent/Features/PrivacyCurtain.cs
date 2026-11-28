using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Forms;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Features;

/// <summary>
/// Privacy mode: black topmost curtain on every screen plus BlockInput. The banner text is fixed
/// (only a short, sanitized controller suffix is shown), so a controller cannot use the curtain to
/// display arbitrary messages to the person at the PC. A local escape always exists:
/// Ctrl+Alt+Del (Windows lifts BlockInput) and then <see cref="EscapeHotkeyText"/>.
/// The caller ties the curtain to the session (grant expiry, Stop session, stream end).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class PrivacyCurtain
{
    public const string EscapeHotkeyText = "Ctrl+Alt+Shift+Q";

    [DllImport("user32.dll")]
    private static extern bool BlockInput(bool fBlockIt);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    private const int WM_HOTKEY = 0x0312;
    private const int HotkeyId = 0x4852; // "HR"

    private static readonly object Gate = new();
    private static readonly List<Form> Curtains = [];
    private static Thread? _uiThread;
    private static HotkeyWindow? _hotkey;
    private static long _generation;

    /// <summary>Increments on every Enable/Disable; a watchdog stops when the value it captured changes.</summary>
    public static long Generation => Interlocked.Read(ref _generation);

    public static bool IsActive
    {
        get { lock (Gate) return _uiThread is not null; }
    }

    /// <summary>Fixed banner text plus an optional short suffix (letters, digits, basic punctuation only).</summary>
    public static string BuildBannerText(string operatorName, string? suffix)
    {
        var clean = new string((suffix ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or ',' or '(' or ')').ToArray()).Trim();
        if (clean.Length > 40) clean = clean[..40].TrimEnd();
        var text = L.T("Home RMS privacy mode — remote session by {0} in progress", operatorName);
        if (clean.Length > 0) text += $"\n{clean}";
        return text + "\n\n" + L.T("To end it yourself: press Ctrl+Alt+Del, then Esc, then {0}.", EscapeHotkeyText);
    }

    /// <param name="onLocalEscape">Called (on the curtain thread) when the person at the PC used the escape hotkey.</param>
    public static long Enable(string bannerText, Action? onLocalEscape = null)
    {
        Disable();
        long generation;
        var ready = new ManualResetEventSlim(false);
        lock (Gate)
        {
            generation = Interlocked.Increment(ref _generation);
            var thread = new Thread(() =>
            {
                try { BlockInput(true); } catch { }
                var mine = new List<Form>();
                foreach (var screen in Screen.AllScreens)
                {
                    var form = new Form
                    {
                        FormBorderStyle = FormBorderStyle.None,
                        BackColor = Color.Black,
                        TopMost = true,
                        StartPosition = FormStartPosition.Manual,
                        Bounds = screen.Bounds,
                        ShowInTaskbar = false
                    };
                    form.Controls.Add(new Label
                    {
                        Text = bannerText,
                        ForeColor = Color.FromArgb(14, 165, 233),
                        Font = new Font("Segoe UI", 22, FontStyle.Bold),
                        Dock = DockStyle.Fill,
                        TextAlign = ContentAlignment.MiddleCenter,
                        RightToLeft = L.IsRightToLeft ? RightToLeft.Yes : RightToLeft.No,
                    });
                    form.Show();
                    mine.Add(form);
                }
                var hotkey = new HotkeyWindow(() =>
                {
                    Disable();
                    try { onLocalEscape?.Invoke(); } catch { }
                });
                bool stale;
                lock (Gate)
                {
                    // Disabled (or re-enabled) while we were still building: tear down, don't run
                    stale = Interlocked.Read(ref _generation) != generation;
                    if (!stale) { Curtains.AddRange(mine); _hotkey = hotkey; }
                }
                ready.Set();
                if (stale)
                {
                    foreach (var f in mine) { try { f.Close(); f.Dispose(); } catch { } }
                    hotkey.Release();
                    try { BlockInput(false); } catch { }
                    return;
                }
                Application.Run();
                hotkey.Release();
                try { BlockInput(false); } catch { }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            _uiThread = thread;
            thread.Start();
        }
        ready.Wait(2000); // outside the lock: the curtain thread registers its forms under it
        return generation;
    }

    public static void Disable()
    {
        Form[] forms;
        HotkeyWindow? hotkey;
        lock (Gate)
        {
            if (_uiThread is null) return;
            Interlocked.Increment(ref _generation);
            forms = Curtains.ToArray();
            Curtains.Clear();
            hotkey = _hotkey;
            _hotkey = null;
            _uiThread = null;
        }

        try { BlockInput(false); } catch { }
        // Close the forms and end the message loop ON the curtain thread (ExitThread on the caller's
        // thread would leave the curtain thread running forever).
        var marshal = (Control?)forms.FirstOrDefault(f => !f.IsDisposed && f.IsHandleCreated);
        void Shutdown()
        {
            try { BlockInput(false); } catch { }
            foreach (var f in forms) { try { f.Close(); f.Dispose(); } catch { } }
            Application.ExitThread();
        }
        try
        {
            if (marshal is not null && marshal.InvokeRequired) marshal.Invoke(Shutdown);
            else if (marshal is not null) Shutdown();
            else hotkey?.PostQuit();
        }
        catch { }
    }

    /// <summary>Message-only window on the curtain thread receiving the global escape hotkey.</summary>
    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action _onHotkey;
        private bool _registered;

        public HotkeyWindow(Action onHotkey)
        {
            _onHotkey = onHotkey;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            _registered = RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, (uint)Keys.Q);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && (int)m.WParam == HotkeyId)
            {
                _onHotkey();
                return;
            }
            base.WndProc(ref m);
        }

        public void PostQuit()
        {
            try { if (Handle != IntPtr.Zero) PostMessage(Handle, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        public void Release()
        {
            if (_registered) { UnregisterHotKey(Handle, HotkeyId); _registered = false; }
            try { DestroyHandle(); } catch { }
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
