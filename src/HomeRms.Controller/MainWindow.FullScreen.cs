using HomeRms.Shared.Localization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Grpc.Core;
using HomeRms.Controller.Services;
using HomeRms.Controller.Util;
using HomeRms.Controller.Views;
using HomeRms.Shared.Protocol;

namespace HomeRms.Controller;

/// <summary>
/// RDP-style full screen for the remote desktop page:
/// <list type="bullet">
/// <item>borderless, covering the whole monitor the window is on (taskbar hidden), restored to the previous
/// window bounds / state on exit; Ctrl+Alt+Break toggles like mstsc (F11 too);</item>
/// <item>an auto-hiding connection bar at the top centre (pin, endpoint + latency, Keys, scaling, minimize,
/// restore, disconnect) that slides in when the pointer touches the top edge;</item>
/// <item>keyboard capture with a WH_KEYBOARD_LL hook while full screen and focused: Win, Alt+Tab, Alt+Esc,
/// Ctrl+Esc, PrintScreen, Alt+F4... go to the remote PC instead of the local shell (Ctrl+Alt+Del cannot be
/// captured: Windows handles it below every hook);</item>
/// <item>"match my display": the agent is asked to switch to this monitor's resolution (SetDisplayResolution),
/// so the picture fills the screen 1:1 with no letterbox; restored on exit. Agents without the RPC answer
/// UNIMPLEMENTED and the picture is simply scaled (Fit / Fill).</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    private ConnectionBar? _fsBar;
    private WindowState _fsPrevState = WindowState.Normal;
    private Rect _fsPrevBounds = Rect.Empty;
    private (int Width, int Height) _fsMonitorPixels;

    // Low-level keyboard hook (full screen only)
    private IntPtr _kbHook;
    private LowLevelKeyboardProc? _kbProc;  // kept alive for as long as the hook is installed
    private bool _hookCtrl, _hookAlt, _hookShift;

    // Remote resolution matching
    private int _resolutionMatchedGeneration = -1;
    private RmsConnection? _resolutionUnsupportedConn; // agent answered UNIMPLEMENTED: scale instead
    private RmsConnection? _resizedConn;
    private int _resizedMonitor = -1;
    private (int Monitor, int Width, int Height)? _lastResolutionRequest;
    private readonly SemaphoreSlim _resolutionGate = new(1, 1);
    private DispatcherTimer? _windowMatchTimer;

    private void InitializeFullScreen()
    {
        _fsBar = new ConnectionBar { Visibility = Visibility.Collapsed };
        Panel.SetZIndex(_fsBar, 1000);
        if (ScreenCanvasBorder?.Child is Panel canvasHost) canvasHost.Children.Add(_fsBar);

        _fsBar.PinChanged += pinned => { _ui.ConnectionBarPinned = pinned; _ui.Save(); };
        _fsBar.KeysRequested += target => OpenBarMenu(CreateRemoteKeysMenu(), target);
        _fsBar.DisplayRequested += target => OpenBarMenu(CreateDisplayMenu(), target);
        _fsBar.MinimizeRequested += () => WindowState = WindowState.Minimized;
        _fsBar.RestoreRequested += () => SetFullScreen(false);
        _fsBar.DisconnectRequested += () =>
        {
            SetFullScreen(false);
            Disconnect();
        };

        // The bar slides in when the pointer touches the top edge of the screen
        PreviewMouseMove += (_, e) =>
        {
            if (_isFullScreen && _fsBar is not null && e.GetPosition(this).Y <= 2) _fsBar.Reveal();
        };
        Activated += (_, _) => UpdateKeyboardHook();
        Deactivated += (_, _) => UpdateKeyboardHook();
        Closed += (_, _) => RemoveKeyboardHook();

        _windowMatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _windowMatchTimer.Tick += (_, _) =>
        {
            _windowMatchTimer.Stop();
            if (!_isFullScreen && _ui.MatchResolutionToWindow) _ = MatchRemoteToWindowAsync();
        };
        if (ScreenCanvasBorder is not null)
            ScreenCanvasBorder.SizeChanged += (_, _) =>
            {
                if (_isFullScreen || !_ui.MatchResolutionToWindow || _streamCts is null) return;
                _windowMatchTimer.Stop();
                _windowMatchTimer.Start();
            };

        BuildDisplayMenuButton();
        // UI settings are loaded during start-up: apply the saved scaling once everything exists
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ApplyScaleMode(ParseScaleMode(_ui.RemoteScaleMode), persist: false));
    }

    // ---------------- Window placement ----------------
    private void EnterNativeFullScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // Remember the monitor first: leaving Maximized may move the window to its normal bounds elsewhere
        var monitor = MonitorRect(hwnd);
        _fsPrevState = WindowState;
        _fsPrevBounds = RestoreBounds.IsEmpty ? new Rect(Left, Top, Width, Height) : RestoreBounds;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        if (monitor is { } rc)
        {
            _fsMonitorPixels = (rc.Right - rc.Left, rc.Bottom - rc.Top);
            PlaceWindow(hwnd, rc);
            // WPF re-measures after the style change: place it once more when that has settled
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (_isFullScreen) PlaceWindow(hwnd, rc); });
        }
        else
        {
            WindowState = WindowState.Maximized; // no monitor info: best effort
        }

        if (_fsBar is not null)
        {
            _fsBar.SetTitle(_connectedProfile?.DisplayTitle ?? _agentInfo?.MachineName ?? L.T("Remote desktop"));
            _fsBar.SetPinned(_ui.ConnectionBarPinned);
            _fsBar.SetScaleLabel(ScaleLabel(CurrentScaleMode));
            _fsBar.Visibility = Visibility.Visible;
            _fsBar.Reveal();
        }
        UpdateKeyboardHook();
        if (_ui.MatchResolutionInFullScreen && _resolutionMatchedGeneration == _streamGeneration)
            _ = MatchRemoteToMonitorAsync();
        AddActivity("SCREEN", "Full screen: Ctrl+Alt+Break (or F11) leaves; Win, Alt+Tab and other shortcuts go to the remote PC.");
    }

    private void ExitNativeFullScreen()
    {
        RemoveKeyboardHook();
        if (_fsBar is not null)
        {
            _fsBar.Hide();
            _fsBar.Visibility = Visibility.Collapsed;
        }

        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        if (!_fsPrevBounds.IsEmpty)
        {
            Left = _fsPrevBounds.Left;
            Top = _fsPrevBounds.Top;
            Width = _fsPrevBounds.Width;
            Height = _fsPrevBounds.Height;
        }
        WindowState = _fsPrevState == WindowState.Minimized ? WindowState.Normal : _fsPrevState;

        // Back to a window: the window's own size if that option is on, else the remote's original mode
        if (_ui.MatchResolutionToWindow)
        {
            _windowMatchTimer?.Stop();
            _windowMatchTimer?.Start();
        }
        else
        {
            _ = RestoreRemoteResolutionAsync();
        }
    }

    private static void PlaceWindow(IntPtr hwnd, RECT rc) =>
        SetWindowPos(hwnd, IntPtr.Zero, rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top, SWP_FRAMECHANGED | SWP_NOOWNERZORDER);

    private static RECT? MonitorRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        // PerMonitorV2 (app.manifest): rcMonitor is in physical pixels, which is what the agent needs
        return mon != IntPtr.Zero && GetMonitorInfo(mon, ref info) ? info.rcMonitor : null;
    }

    // ---------------- Connection bar ----------------
    private void OpenBarMenu(ContextMenu menu, FrameworkElement target)
    {
        if (_fsBar is null) return;
        _fsBar.MenuOpen = true;
        menu.Closed += (_, _) =>
        {
            if (_fsBar is null) return;
            _fsBar.MenuOpen = false;
            _fsBar.ScheduleHide();
            ScreenImage.Focus();
        };
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Called by UpdateStreamStatus once a second: endpoint, size, fps, latency and a quality dot.</summary>
    private void UpdateConnectionBarStatus(double fps, int width, int height)
    {
        if (_fsBar is null || !_isFullScreen) return;
        var latency = _lastLatencyMs is >= 0 and < 5000 ? _lastLatencyMs : -1;
        var oneToOne = ResolutionMatch.Matches(width, height, _fsMonitorPixels.Width, _fsMonitorPixels.Height);
        var text = $"{width}×{height}{(oneToOne ? " 1:1" : "")}  •  {(fps < 0.5 ? "idle" : $"{fps:0} fps")}" +
                   (latency >= 0 ? $"  •  {latency} ms" : "") +
                   (_inputCall is null ? "  •  view only" : "");
        var quality = latency < 0 ? 0 : latency < 80 ? 1 : latency < 200 ? 2 : 3;
        _fsBar.SetStatus(text, quality);
    }

    // ---------------- Scaling ----------------
    private RemoteScaleMode CurrentScaleMode => ScreenImage?.Stretch == Stretch.Fill ? RemoteScaleMode.Fill : RemoteScaleMode.Fit;

    private static RemoteScaleMode ParseScaleMode(string? value) =>
        string.Equals(value, nameof(RemoteScaleMode.Fill), StringComparison.OrdinalIgnoreCase) ? RemoteScaleMode.Fill : RemoteScaleMode.Fit;

    private static string ScaleLabel(RemoteScaleMode mode) => mode == RemoteScaleMode.Fill ? L.T("Fill") : L.T("Fit");

    private void ApplyScaleMode(RemoteScaleMode mode, bool persist = true)
    {
        if (ScreenImage is null) return;
        ScreenImage.Stretch = mode == RemoteScaleMode.Fill ? Stretch.Fill : Stretch.Uniform;
        _fsBar?.SetScaleLabel(ScaleLabel(mode));
        UpdateRemoteCursor();
        ApplyUpscaling();
        if (!persist) return;
        _ui.RemoteScaleMode = mode.ToString();
        _ui.Save();
    }

    /// <summary>1:1: the picture at its own size (not remembered; Fit / Fill are).</summary>
    private void ApplyActualSize()
    {
        if (ScreenImage is null) return;
        ScreenImage.Stretch = Stretch.None;
        _fsBar?.SetScaleLabel("1:1");
        UpdateRemoteCursor();
        ApplyUpscaling();
    }

    /// <summary>Scaling + resolution options (toolbar "Display" button and the full-screen bar).</summary>
    private ContextMenu CreateDisplayMenu()
    {
        var menu = new ContextMenu();
        var fit = new MenuItem { Header = L.T("Fit (keep aspect ratio)"), IsCheckable = true, IsChecked = ScreenImage.Stretch == Stretch.Uniform };
        var fill = new MenuItem { Header = L.T("Fill (stretch to the window)"), IsCheckable = true, IsChecked = CurrentScaleMode == RemoteScaleMode.Fill };
        fit.Click += (_, _) => ApplyScaleMode(RemoteScaleMode.Fit);
        fill.Click += (_, _) => ApplyScaleMode(RemoteScaleMode.Fill);
        var actual = new MenuItem { Header = L.T("Actual size (1:1)"), IsCheckable = true, IsChecked = ScreenImage.Stretch == Stretch.None,
            ToolTip = L.T("One remote pixel per screen unit, centred; larger screens are cropped") };
        actual.Click += (_, _) => ApplyActualSize();
        menu.Items.Add(fit);
        menu.Items.Add(fill);
        menu.Items.Add(actual);
        menu.Items.Add(new Separator());

        var matchFull = new MenuItem
        {
            Header = L.T("Match remote resolution in full screen"), IsCheckable = true, IsChecked = _ui.MatchResolutionInFullScreen,
            ToolTip = L.T("Full screen switches the remote display to this monitor's resolution (restored when you leave)"),
        };
        matchFull.Click += (_, _) =>
        {
            _ui.MatchResolutionInFullScreen = matchFull.IsChecked;
            _ui.Save();
            if (!_isFullScreen) return;
            if (matchFull.IsChecked) _ = MatchRemoteToMonitorAsync();
            else _ = RestoreRemoteResolutionAsync();
        };
        var matchWindow = new MenuItem
        {
            Header = L.T("Match remote resolution to window"), IsCheckable = true, IsChecked = _ui.MatchResolutionToWindow,
            ToolTip = L.T("Outside full screen, resize the remote display whenever this window is resized"),
        };
        matchWindow.Click += (_, _) =>
        {
            _ui.MatchResolutionToWindow = matchWindow.IsChecked;
            _ui.Save();
            if (_isFullScreen) return;
            if (matchWindow.IsChecked) _ = MatchRemoteToWindowAsync();
            else _ = RestoreRemoteResolutionAsync();
        };
        menu.Items.Add(matchFull);
        menu.Items.Add(matchWindow);

        var restore = new MenuItem
        {
            Header = L.T("Restore remote resolution now"),
            IsEnabled = _resizedMonitor >= 0 && ReferenceEquals(_resizedConn, _conn),
        };
        restore.Click += (_, _) => _ = RestoreRemoteResolutionAsync();
        menu.Items.Add(new Separator());
        menu.Items.Add(restore);
        if (_conn is not null && ReferenceEquals(_resolutionUnsupportedConn, _conn))
            menu.Items.Add(new MenuItem { Header = L.T("This agent cannot change its resolution (update it)"), IsEnabled = false });
        return menu;
    }

    private void BuildDisplayMenuButton()
    {
        if (FullScreenBtn?.Parent is not Panel host) return;
        var button = new Button
        {
            Content = L.T("Display ▾"),
            ToolTip = L.T("Picture scaling (Fit / Fill) and remote resolution matching"),
            Margin = new Thickness(0, 0, 8, 0),
        };
        if (TryFindResource("SmallPillButton") is Style style) button.Style = style;
        button.Click += (_, _) =>
        {
            var menu = CreateDisplayMenu();
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        host.Children.Insert(Math.Max(0, host.Children.IndexOf(FullScreenBtn)), button);
    }

    // ---------------- Remote resolution ----------------
    /// <summary>First frame of a (re)started stream: the agent now counts us as a viewer and accepts the request.</summary>
    private void OnFirstFrameOfStream(int generation)
    {
        _resolutionMatchedGeneration = generation;
        if (_isFullScreen && _ui.MatchResolutionInFullScreen) _ = MatchRemoteToMonitorAsync();
        else if (!_isFullScreen && _ui.MatchResolutionToWindow) _ = MatchRemoteToWindowAsync();
    }

    private int CurrentRemoteMonitor => _selectedMonitorIndex == -1 ? -1 : Math.Max(0, MonitorCombo?.SelectedIndex ?? 0);

    private Task MatchRemoteToMonitorAsync()
    {
        var size = ResolutionMatch.RequestFor(_fsMonitorPixels.Width, _fsMonitorPixels.Height);
        return size is { } s ? RequestRemoteResolutionAsync(s.Width, s.Height) : Task.CompletedTask;
    }

    private Task MatchRemoteToWindowAsync()
    {
        if (ScreenCanvasBorder?.Child is not FrameworkElement area || area.ActualWidth <= 0) return Task.CompletedTask;
        var dpi = VisualTreeHelper.GetDpi(area);
        var size = ResolutionMatch.RequestFor(area.ActualWidth * dpi.DpiScaleX, area.ActualHeight * dpi.DpiScaleY);
        return size is { } s ? RequestRemoteResolutionAsync(s.Width, s.Height) : Task.CompletedTask;
    }

    private async Task RequestRemoteResolutionAsync(int width, int height)
    {
        var conn = _conn;
        var monitor = CurrentRemoteMonitor;
        if (conn is null || _streamCts is null || monitor < 0 || ReferenceEquals(_resolutionUnsupportedConn, conn)) return;
        if (_lastResolutionRequest == (monitor, width, height) && ReferenceEquals(_resizedConn, conn)) return;

        await _resolutionGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(conn, _conn)) return;
            // Switched to another remote display: put the previous one back first
            if (_resizedMonitor >= 0 && _resizedMonitor != monitor && ReferenceEquals(_resizedConn, conn))
                await SendRestoreAsync(conn, _resizedMonitor);

            var reply = await conn.Client.SetDisplayResolutionAsync(
                new DisplayResolutionRequest { Width = width, Height = height, MonitorIndex = monitor },
                deadline: DateTime.UtcNow.AddSeconds(25));
            _lastResolutionRequest = (monitor, width, height);
            if (reply.Ok)
            {
                _resizedConn = conn;
                _resizedMonitor = monitor;
                AddActivity("SCREEN", $"Remote resolution for {_agentInfo?.MachineName}: {reply.Message}");
            }
            else
            {
                StatusText.Text = L.T("Remote resolution unchanged ({0}); the picture is scaled instead.", reply.Message);
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            _resolutionUnsupportedConn = conn; // older agent: never ask this connection again, just scale
            AddActivity("SCREEN", $"{_agentInfo?.MachineName} cannot change its resolution (older agent); scaling the picture instead.");
        }
        catch (RpcException ex)
        {
            StatusText.Text = L.T("Remote resolution unchanged: {0}", ex.Status.Detail);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.T("Remote resolution unchanged: {0}", Short(ex));
        }
        finally
        {
            _resolutionGate.Release();
        }
    }

    private async Task RestoreRemoteResolutionAsync()
    {
        var conn = _conn;
        _lastResolutionRequest = null;
        if (conn is null || _resizedMonitor < 0 || !ReferenceEquals(_resizedConn, conn))
        {
            // Disconnected meanwhile: the agent restores by itself when the viewing session ends
            _resizedMonitor = -1;
            _resizedConn = null;
            return;
        }
        await _resolutionGate.WaitAsync();
        try
        {
            await SendRestoreAsync(conn, _resizedMonitor);
        }
        finally
        {
            _resolutionGate.Release();
        }
    }

    private async Task SendRestoreAsync(RmsConnection conn, int monitor)
    {
        try
        {
            var reply = await conn.Client.SetDisplayResolutionAsync(
                new DisplayResolutionRequest { MonitorIndex = monitor, Restore = true }, deadline: DateTime.UtcNow.AddSeconds(25));
            if (reply.Ok) AddActivity("SCREEN", $"Remote resolution for {_agentInfo?.MachineName}: {reply.Message}");
        }
        catch (Exception ex) when (ex is RpcException or ObjectDisposedException or InvalidOperationException)
        {
            // The agent restores on its own when the viewing session ends
        }
        _resizedMonitor = -1;
        _resizedConn = null;
    }

    // ---------------- Keyboard capture (WH_KEYBOARD_LL) ----------------
    private void UpdateKeyboardHook()
    {
        if (_isFullScreen && IsActive) InstallKeyboardHook();
        else RemoveKeyboardHook();
    }

    private void InstallKeyboardHook()
    {
        if (_kbHook != IntPtr.Zero) return;
        _kbProc ??= KeyboardHookProc;
        // Modifiers already held when the hook starts (e.g. entering with Ctrl+Alt+Break)
        _hookCtrl = (GetAsyncKeyState(FullScreenKeys.VkControl) & 0x8000) != 0;
        _hookAlt = (GetAsyncKeyState(FullScreenKeys.VkMenu) & 0x8000) != 0;
        _hookShift = (GetAsyncKeyState(FullScreenKeys.VkShift) & 0x8000) != 0;
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(null), 0);
        if (_kbHook == IntPtr.Zero)
            AddActivity("SCREEN", $"Keyboard capture unavailable (error {Marshal.GetLastWin32Error()}): Windows shortcuts stay local.");
    }

    private void RemoveKeyboardHook()
    {
        if (_kbHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_kbHook);
        _kbHook = IntPtr.Zero;
        _hookCtrl = _hookAlt = _hookShift = false;
        ReleaseHeldRemoteInput(); // keys whose key-up will now go to another window
    }

    /// <summary>Runs on the UI thread (the thread that installed it); must return quickly.</summary>
    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (down || msg is WM_KEYUP or WM_SYSKEYUP)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var vk = (int)info.vkCode;
                var injected = (info.flags & LLKHF_INJECTED) != 0;
                var capturing = _isFullScreen && _inputCall is not null && !IsConsoleLocked &&
                                GetForegroundWindow() == new WindowInteropHelper(this).Handle;
                var action = FullScreenKeys.Classify(vk, down, _hookCtrl, _hookAlt, injected, capturing);
                if (!injected) FullScreenKeys.TrackModifier(vk, down, ref _hookCtrl, ref _hookAlt, ref _hookShift);

                switch (action)
                {
                    case HookKeyAction.Forward:
                        var ctrl = _hookCtrl;
                        // Queued in order (same priority), so the remote PC sees keys exactly as typed
                        Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                        {
                            _lastActivityUtc = DateTime.UtcNow;
                            if (down) ForwardKeyDown(vk, ctrl);
                            else ForwardKeyUp(vk);
                        });
                        return 1;
                    case HookKeyAction.ToggleFullScreen:
                        Dispatcher.BeginInvoke(() => SetFullScreen(!_isFullScreen));
                        return 1;
                    case HookKeyAction.Swallow:
                        return 1;
                }
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    /// <summary>Ctrl+Alt+Break / Ctrl+Alt+Pause in WPF (windowed mode, before the hook exists).</summary>
    private static bool IsCtrlAltBreak(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        return key is Key.Cancel or Key.Pause &&
               (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt);
    }

    // ---------------- Win32 ----------------
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_FRAMECHANGED = 0x0020, SWP_NOOWNERZORDER = 0x0200;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
