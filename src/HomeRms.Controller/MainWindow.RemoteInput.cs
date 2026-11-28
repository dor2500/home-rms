using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HomeRms.Controller.Util;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller;

/// <summary>
/// Remote-desktop input plumbing: an ordered queue (an event never overtakes a Down that is still waiting
/// for a clipboard sync), release of every held key / button when input can no longer reach the viewer,
/// and the toolbar "Keys" menu for shortcuts the local PC would otherwise handle itself.
/// </summary>
public partial class MainWindow
{
    private readonly HeldInputTracker _heldInput = new();

    /// <summary>Completes when every event queued so far has been written; pending while a clipboard sync runs.</summary>
    private Task _inputGate = Task.CompletedTask;

    private void InitializeRemoteInput()
    {
        // Key-ups and button-ups that happen while another app (or a text field) has focus never reach the
        // viewer: release everything held as soon as that can happen.
        Deactivated += (_, _) => ReleaseHeldRemoteInput();
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnAnyLostKeyboardFocus), handledEventsToo: true);
        BuildRemoteKeysMenu();
        InitializeFullScreen(); // MainWindow.FullScreen.cs: connection bar, keyboard capture, resolution matching
    }

    private void OnAnyLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_heldInput.Any) return;
        // Same rule as OnWindowPreviewKeyDown/Up: keys typed into text fields are not forwarded.
        if (e.NewFocus is null or TextBox or PasswordBox || !IsKeyboardFocusWithin)
            ReleaseHeldRemoteInput();
    }

    /// <summary>Queues one input event behind anything still pending (UI thread only).</summary>
    private void QueueInput(InputEvent ev)
    {
        var channel = _inputChannel;
        if (channel is null) return;
        if (_inputGate.IsCompleted) WriteInput(channel, ev);
        else EnqueueInputStep(() => { WriteInput(channel, ev); return Task.CompletedTask; });
    }

    /// <summary>
    /// Syncs the local clipboard to the agent, then sends <paramref name="ev"/>. Events queued meanwhile
    /// (the matching Up, other keys) wait for it, so the remote side always sees Down before Up.
    /// </summary>
    private void QueueInputAfterClipboardSync(InputEvent ev)
    {
        var channel = _inputChannel;
        if (channel is null) return;
        EnqueueInputStep(async () =>
        {
            try { await SyncLocalClipboardIfChangedAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { /* best effort: the key / click still goes through */ }
            WriteInput(channel, ev);
        });
    }

    private void EnqueueInputStep(Func<Task> step) => _inputGate = RunInputStepAsync(_inputGate, step);

    private static async Task RunInputStepAsync(Task previous, Func<Task> step)
    {
        try { await previous; } catch { /* each step swallows its own errors */ }
        try { await step(); } catch { /* the input stream may have ended */ }
    }

    private void WriteInput(Channel<InputEvent> channel, InputEvent ev)
    {
        // A step queued for an input stream that has since been stopped (or replaced) is dropped.
        if (!ReferenceEquals(channel, _inputChannel)) return;
        if (channel.Writer.TryWrite(ev)) _heldInput.Track(ev);
    }

    /// <summary>
    /// Sends KeyUp / MouseUp for everything currently held on the remote PC. Ordered behind pending events
    /// (a Down still waiting for a clipboard sync is released too) unless <paramref name="immediate"/>.
    /// </summary>
    private void ReleaseHeldRemoteInput(bool immediate = false)
    {
        var channel = _inputChannel;
        if (channel is null) { _heldInput.Clear(); return; }

        void Release()
        {
            if (!ReferenceEquals(channel, _inputChannel)) return;
            foreach (var up in _heldInput.ReleaseAll()) channel.Writer.TryWrite(up);
        }

        if (immediate || _inputGate.IsCompleted) Release();
        else EnqueueInputStep(() => { Release(); return Task.CompletedTask; });
        if (ScreenImage.IsMouseCaptured) ScreenImage.ReleaseMouseCapture();
    }

    // ---------------- "Keys" menu ----------------
    private void BuildRemoteKeysMenu()
    {
        // Built in code so the toolbar XAML stays untouched: inserted into the toolbar's right-hand panel,
        // just before the stream status pill (or before Full screen when the layout changed).
        if (FullScreenBtn?.Parent is not Panel host) return;

        var menu = CreateRemoteKeysMenu();
        var button = new Button
        {
            Content = L.T("Keys ▾"),
            ToolTip = L.T("Send a key combination to the remote PC (needs Input control)"),
            Margin = new Thickness(0, 0, 8, 0),
            ContextMenu = menu,
        };
        if (TryFindResource("SmallPillButton") is Style style) button.Style = style;
        button.Click += (_, _) =>
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };

        var statusPill = StreamStatus?.Parent as UIElement;
        var index = statusPill is not null && host.Children.Contains(statusPill)
            ? host.Children.IndexOf(statusPill)
            : host.Children.IndexOf(FullScreenBtn);
        host.Children.Insert(Math.Max(0, index), button);
    }

    /// <summary>The "Keys" menu (toolbar button and full-screen connection bar share it).</summary>
    private ContextMenu CreateRemoteKeysMenu()
    {
        var menu = new ContextMenu();
        foreach (var combo in RemoteKeyCombos.All)
        {
            var item = new MenuItem { Header = combo.Label, InputGestureText = L.T(combo.Hint), Tag = combo };
            item.Click += OnRemoteKeyComboClick;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var sas = new MenuItem
        {
            Header = L.T("Ctrl+Alt+Del (not available)"),
            IsEnabled = false,
            ToolTip = L.T("Windows only accepts Ctrl+Alt+Del from SendSAS called by a SYSTEM service; injected keys are ignored. It cannot be captured in full screen either: Windows handles it before any application."),
        };
        ToolTipService.SetShowOnDisabled(sas, true);
        menu.Items.Add(sas);
        return menu;
    }

    private async void OnRemoteKeyComboClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: RemoteKeyCombo combo }) return;
        if (_inputCall is null)
        {
            StatusText.Text = L.T("Turn on Input control while viewing the screen to send key combinations.");
            return;
        }

        // Windows ignores an injected Win+L (the lock hotkey only reacts to physical keys): lock via the agent.
        if (combo == RemoteKeyCombos.WinL && _conn is { } conn && _connectedProfile is not { IsLinuxAgent: true })
        {
            try
            {
                var res = await conn.Client.SystemOpAsync(
                    new SystemOpRequest { Area = "power", Action = "lock", Target = "", Extra = "" },
                    deadline: DateTime.UtcNow.AddSeconds(15));
                AddActivity("INPUT", $"Locked {_agentInfo?.MachineName}: {res.Message}");
            }
            catch (Exception ex)
            {
                StatusText.Text = L.T("Lock failed: {0}", Short(ex));
            }
            return;
        }

        foreach (var ev in RemoteKeyCombos.ToEvents(combo)) QueueInput(ev);
        ScreenImage.Focus();
        StatusText.Text = L.T("Sent {0} to {1}.", combo.Label, _agentInfo?.MachineName);
    }
}
