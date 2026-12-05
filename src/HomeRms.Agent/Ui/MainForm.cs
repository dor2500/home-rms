using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Shared.Security;
using HomeRms.Shared.Updates;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// The agent's main window, laid out like a remote-support app's "This device" screen: a large card with
/// the device name, address and ID (each copyable), the big connection status with "Stop all sessions",
/// the paired Controller and the local permission switches. Activity log and agent updates live on their
/// own tabs. Closing it hides to the tray; the agent keeps running until "Exit agent" is chosen.
/// </summary>
internal sealed class MainForm : AuroraForm
{
    private readonly ActivityLog _log;
    private readonly bool _preview;
    private readonly Label _statusTitle;
    private readonly WrapLabel _statusDetail;
    private readonly RoundPanel _statusCard;
    private readonly StatusOrb _statusOrb;
    private readonly Button _stopButton;
    private readonly TextBox _logBox;
    private readonly Label _pairedTitle;
    private readonly TextBox _pairedFingerprint;
    private readonly WrapLabel _pairedDetail;
    private readonly GlassCheckBox _controlCheck;
    private readonly GlassCheckBox _twoFaCheck;
    private readonly GlassCheckBox _startupCheck;
    private readonly PillButton[] _tabs;
    private readonly Panel[] _pages;
    private string? _sessionOperator;
    private string? _waitingOperator;
    private bool _exiting;

    public event Action? RevokeRequested;
    public event Action? ExitRequested;
    public event Action<bool>? AutoApproveChanged;

    private readonly CheckBox _autoApproveCheck;

    // ---------- updates card ----------
    private const int UpdatesCollapsedHeight = 140;
    private const int UpdatesExpandedHeight = 294;
    private readonly AgentUpdater _updater;
    private readonly RoundPanel _updCard;
    private readonly Label _updStatus;
    private readonly Label _updMeta;
    private readonly Label _updDetail;
    private readonly Label _updLatest;
    private readonly TextBox _updNotes;
    private readonly RoundPanel _updNotesCard;
    private readonly Button _updCheckBtn;
    private readonly Button _updNowBtn;
    private readonly ThinProgressBar _updProgress;
    private readonly WrapLabel _updProgressText;
    private readonly CheckBox _updAutoCheck;
    private readonly Button[] _updInterval;
    private readonly Label _updIntervalLabel;
    private readonly ToolTip _tips = new();
    private bool _updBusy;

    public MainForm(ActivityLog log, int port, AgentUpdater updater, bool initialAutoApprove = false, bool preview = false)
    {
        _log = log;
        _updater = updater;
        _preview = preview;

        var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var verStr = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

        Text = L.T("Home RMS Agent {0} — Endpoint Monitor", verStr);
        Icon = Theme.LoadAppIcon();
        ClientSize = new Size(800, 800);
        MinimumSize = new Size(760, 760);
        StartPosition = FormStartPosition.CenterScreen;
        Theme.ApplyRtl(this);
        Theme.ApplyWindowChrome(this);

        // ---------- header: brand tile + title, page tabs on the far side; gradient hairline ----------
        var header = new ClearPanel { Dock = DockStyle.Top, Height = 96 };
        header.Paint += (_, e) => Theme.PaintGlowLine(e.Graphics, 0, header.ClientSize.Width, header.ClientSize.Height - 1, 150);
        header.Resize += (_, _) => header.Invalidate();
        var logo = new LogoTile(Theme.LoadBrandBitmap()) { Location = new Point(32, 22), Size = new Size(52, 52) };
        var appTitle = Theme.MakeLabel(L.T("Home RMS Agent"), Theme.HeadingFont, Theme.Text);
        appTitle.Location = new Point(98, 22);
        var appSub = Theme.MakeLabel(L.T("Viewed or controlled only with your explicit permission."), Theme.SmallFont, Theme.Text2);
        appSub.Location = new Point(100, 56);
        header.Controls.AddRange([logo, appTitle, appSub]);

        _tabs = new[] { L.T("This device"), L.T("Activity"), L.T("Updates") }
            .Select((t, i) => Theme.Make(t, ButtonKind.Segment, (_, _) => ShowPage(i)))
            .ToArray();
        foreach (var t in _tabs) { t.Height = 34; t.Radius = 17; t.Font = Theme.ButtonFont; }
        header.Controls.AddRange(_tabs);
        void PlaceTabs()
        {
            var x = header.ClientSize.Width - 32;
            for (var i = _tabs.Length - 1; i >= 0; i--)
            {
                x -= _tabs[i].Width;
                _tabs[i].Location = new Point(x, 31);
                x -= 6;
            }
        }
        header.Resize += (_, _) => PlaceTabs();
        PlaceTabs();
        Theme.MirrorChildren(header);

        // ---------- bottom bar (all pages): version chip, Hide / Exit ----------
        var bottomBar = new ClearPanel { Dock = DockStyle.Bottom, Height = 72, Padding = new Padding(32, 16, 32, 16) };
        var verBadge = new Chip
        {
            Text = $"{verStr}  ·  github.com/dor2500/home-rms",
            Font = Theme.MonoFont,
            ForeColor = Theme.Text2,
            GradientAccent = true,
            Cursor = Cursors.Hand,
            Location = new Point(32, 22),
        };
        verBadge.FitToText();
        verBadge.Height = 30;
        verBadge.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://github.com/dor2500/home-rms") { UseShellExecute = true }); } catch { }
        };
        _tips.SetToolTip(verBadge, L.T("Open the project on GitHub"));
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 280,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = Color.Transparent,
        };
        var exitBtn = Theme.Make(L.T("Exit Agent"), ButtonKind.DangerOutline, (_, _) => RequestExit(), 124);
        exitBtn.Margin = Padding.Empty;
        var hideBtn = Theme.Make(L.T("Hide to Tray"), ButtonKind.Secondary, (_, _) => Hide(), 132);
        actions.Controls.Add(exitBtn);
        actions.Controls.Add(hideBtn);
        bottomBar.Controls.Add(verBadge);
        bottomBar.Controls.Add(actions);
        Theme.MirrorChildren(bottomBar);

        // ================= page 1: This device =================
        var devicePage = new ClearPanel { Dock = DockStyle.Fill, Padding = new Padding(32, 24, 32, 0) };

        // Identity card: what the person on the phone needs to read out to whoever helps them
        var idHost = new ClearPanel { Dock = DockStyle.Top, Height = 200, Padding = new Padding(0, 0, 0, 16) };
        var idCard = new RoundPanel { Dock = DockStyle.Fill, Radius = Theme.CardRadius, GlowBorder = true };
        var idCaption = Theme.SectionLabel(L.T("This device"));
        idCaption.Location = new Point(24, 20);
        var nameValue = Theme.MakeLabel(Environment.MachineName, Theme.TitleFont, Theme.Text);
        nameValue.Location = new Point(21, 38);
        var address = DeviceInfo.LanAddress(port);
        var deviceId = DeviceInfo.DeviceId();
        idCard.Controls.AddRange([idCaption, nameValue]);
        var copyName = CopyButton(() => Environment.MachineName);
        idCard.Controls.Add(copyName);
        var rows = new (string Caption, string Value)[] { (L.T("Address"), address), (L.T("Device ID"), deviceId) };
        var rowControls = new List<(Label Cap, Label Val, PillButton Copy)>();
        for (var i = 0; i < rows.Length; i++)
        {
            var (caption, value) = rows[i];
            var y = 100 + i * 40;
            var cap = Theme.MakeLabel(caption, Theme.UiFont, Theme.Muted);
            cap.Location = new Point(24, y + 6);
            var val = Theme.MakeLabel(value, Theme.MonoValueFont, Theme.Text);
            val.RightToLeft = RightToLeft.No; // addresses and IDs always read left to right
            val.Location = new Point(144, y + 3);
            var copy = CopyButton(() => value);
            idCard.Controls.AddRange([cap, val, copy]);
            rowControls.Add((cap, val, copy));
        }
        void PlaceCopies()
        {
            var w = idCard.ClientSize.Width;
            copyName.Location = new Point(w - 24 - copyName.Width, 44);
            for (var i = 0; i < rowControls.Count; i++) rowControls[i].Copy.Location = new Point(w - 24 - rowControls[i].Copy.Width, 100 + i * 40 + 1);
        }
        idCard.Resize += (_, _) => PlaceCopies();
        PlaceCopies();
        Theme.MirrorChildren(idCard);
        idHost.Controls.Add(idCard);

        // Status card: Ready / Waiting / In session, with "Stop all sessions"
        var statusHost = new ClearPanel { Dock = DockStyle.Top, Height = 152, Padding = new Padding(0, 0, 0, 16) };
        _statusCard = new RoundPanel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 24, 0), Radius = Theme.CardRadius };
        _statusOrb = new StatusOrb { Dock = DockStyle.Left, Width = 88 };
        var statusText = new ClearPanel { Dock = DockStyle.Fill };
        _statusTitle = Theme.MakeLabel("", Theme.HeadingFont, Theme.Text, autoSize: false);
        _statusTitle.AutoEllipsis = true;
        _statusTitle.Location = new Point(8, 20);
        _statusTitle.Height = 34;
        _statusDetail = new WrapLabel { Font = Theme.UiFont, ForeColor = Theme.Text2, Location = new Point(9, 58), Height = 60 };
        statusText.Controls.AddRange([_statusTitle, _statusDetail]);
        statusText.Resize += (_, _) =>
        {
            _statusTitle.Width = Math.Max(80, statusText.ClientSize.Width - 24);
            _statusDetail.Width = Math.Max(80, statusText.ClientSize.Width - 24);
        };
        _stopButton = Theme.Make(L.T("Stop all sessions"), ButtonKind.Danger, (_, _) => RevokeRequested?.Invoke(), 168);
        _stopButton.Dock = DockStyle.Right;
        _stopButton.Height = 44;
        var stopWrap = new ClearPanel { Dock = DockStyle.Right, Width = 168, Padding = new Padding(0, 46, 0, 46) };
        stopWrap.Controls.Add(_stopButton);
        _statusCard.Controls.AddRange([statusText, _statusOrb, stopWrap]);
        Theme.MirrorChildren(_statusCard);
        Theme.MirrorChildren(statusText);
        Theme.MirrorChildren(stopWrap);
        statusHost.Controls.Add(_statusCard);

        // Two columns: paired Controller | permissions & privacy
        var lower = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 0, 0, 8) };
        lower.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
        lower.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));
        lower.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var pairCard = new RoundPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0), Radius = Theme.CardRadius };
        var pairCaption = Theme.SectionLabel(L.T("Paired controller"));
        pairCaption.Location = new Point(24, 20);
        _pairedTitle = Theme.MakeLabel("", Theme.ValueFont, Theme.Text, autoSize: false);
        _pairedTitle.AutoEllipsis = true;
        _pairedTitle.Location = new Point(23, 42);
        _pairedTitle.Height = 28;
        var fpCard = new RoundPanel { Fill = Theme.Field, TopHighlight = false, Radius = Theme.PanelRadius, Location = new Point(24, 78), Height = 64, Padding = new Padding(12, 9, 8, 6) };
        _pairedFingerprint = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            TabStop = false,
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Field,
            ForeColor = Theme.Text2,
            Font = Theme.MonoFont,
            RightToLeft = RightToLeft.No,
            Dock = DockStyle.Fill,
        };
        fpCard.Controls.Add(_pairedFingerprint);
        _pairedDetail = new WrapLabel { Font = Theme.SmallFont, ForeColor = Theme.Muted, Location = new Point(24, 152), Height = 54 };
        pairCard.Controls.AddRange([pairCaption, _pairedTitle, fpCard, _pairedDetail]);
        pairCard.Resize += (_, _) =>
        {
            var w = Math.Max(120, pairCard.ClientSize.Width - 48);
            _pairedTitle.Width = w;
            fpCard.Width = w;
            _pairedDetail.Width = w;
        };
        Theme.MirrorChildren(pairCard);

        var permCard = new RoundPanel { Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0), Radius = Theme.CardRadius };
        var permCaption = Theme.SectionLabel(L.T("Permissions & privacy"));
        permCaption.Location = new Point(24, 20);
        _controlCheck = new GlassCheckBox { Text = L.T("Allow remote control (mouse & keyboard)"), Checked = AgentPreferences.RemoteControlAllowed, Location = new Point(22, 46) };
        _controlCheck.CheckedChanged += (_, _) => { if (AgentPreferences.RemoteControlAllowed != _controlCheck.Checked) AgentPreferences.RemoteControlAllowed = _controlCheck.Checked; };
        _tips.SetToolTip(_controlCheck, L.T("Off: an approved Controller can only watch the screen; mouse and keyboard input is refused."));
        _autoApproveCheck = new GlassCheckBox { Text = L.T("Auto-approve connections (no prompt)"), Checked = initialAutoApprove, Location = new Point(22, 80) };
        _autoApproveCheck.CheckedChanged += (_, _) => AutoApproveChanged?.Invoke(_autoApproveCheck.Checked);
        _tips.SetToolTip(_autoApproveCheck, L.T("When on, Controllers connect without asking you first. The red banner is still shown."));
        _twoFaCheck = new GlassCheckBox { Text = L.T("Require 2FA code for initial Controller pairing"), Location = new Point(22, 114) };
        _twoFaCheck.Checked = !preview && TwoFactorStore.LoadAgent().RequireOnStartupOrPair;
        _twoFaCheck.CheckedChanged += (_, _) =>
        {
            if (_preview) return;
            var cfg = TwoFactorStore.LoadAgent();
            if (cfg.RequireOnStartupOrPair != _twoFaCheck.Checked) TwoFactorStore.SaveAgent(cfg with { RequireOnStartupOrPair = _twoFaCheck.Checked });
        };
        _startupCheck = new GlassCheckBox { Text = L.T("Start with Windows"), Checked = TrayApplicationContext.IsStartupEnabled(), Location = new Point(22, 148) };
        _startupCheck.CheckedChanged += (_, _) => { if (!_preview) TrayApplicationContext.SetStartupEnabled(_startupCheck.Checked); };
        var tfaBtn = Theme.Make(L.T("2FA Setup"), ButtonKind.Secondary, (_, _) => TrayApplicationContext.Show2FaDialog(), 112);
        tfaBtn.Height = 30;
        tfaBtn.Font = Theme.SmallFont;
        permCard.Controls.AddRange([permCaption, _controlCheck, _autoApproveCheck, _twoFaCheck, _startupCheck, tfaBtn]);
        void PlaceTfa() => tfaBtn.Location = new Point(permCard.ClientSize.Width - 20 - tfaBtn.Width, 14);
        permCard.Resize += (_, _) => PlaceTfa();
        PlaceTfa();
        Theme.MirrorChildren(permCard);
        AgentPreferences.Changed += OnPreferencesChanged;

        lower.Controls.Add(pairCard, 0, 0);
        lower.Controls.Add(permCard, 1, 0);
        devicePage.Controls.Add(lower);
        devicePage.Controls.Add(statusHost);
        devicePage.Controls.Add(idHost);

        // ================= page 2: Activity =================
        var activityPage = new ClearPanel { Dock = DockStyle.Fill, Padding = new Padding(32, 20, 32, 0), Visible = false };
        var logCard = new RoundPanel { Dock = DockStyle.Fill, Fill = Theme.Field, TopHighlight = false, Padding = new Padding(20, 14, 8, 14), Radius = Theme.PanelRadius };
        _logBox = new TextBox
        {
            RightToLeft = RightToLeft.No, // log lines are technical (English, timestamps, IPs)
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = Theme.Field,
            ForeColor = Theme.Text2,
            BorderStyle = BorderStyle.None,
            Font = Theme.MonoFont,
        };
        var logCaptionRow = new ClearPanel { Dock = DockStyle.Top, Height = 36 };
        var logCaption = Theme.SectionLabel(L.T("Live activity log"));
        logCaption.Location = new Point(2, 9);
        var liveChip = new Chip
        {
            Text = "LIVE",
            ForeColor = Theme.Accent,
            ChipFill = Color.FromArgb(34, Theme.Accent),
            ChipBorder = Color.FromArgb(110, Theme.Accent),
            DotColor = Theme.Accent,
        };
        liveChip.FitToText();
        liveChip.Height = 22;
        logCaptionRow.Controls.Add(logCaption);
        logCaptionRow.Controls.Add(liveChip);
        logCaptionRow.Layout += (_, _) => liveChip.Location = new Point(2 + logCaption.Width + 12, 5);
        Theme.MirrorChildren(logCaptionRow);
        _logBox.HandleCreated += (_, _) => Theme.UseDarkScrollbars(_logBox);
        logCard.Controls.Add(_logBox);
        activityPage.Controls.Add(logCard);
        activityPage.Controls.Add(logCaptionRow);

        // ================= page 3: Updates =================
        var updatesPage = new ClearPanel { Dock = DockStyle.Fill, Padding = new Padding(32, 24, 32, 0), Visible = false };
        var updHost = new ClearPanel { Dock = DockStyle.Top, Height = UpdatesCollapsedHeight + 16, Padding = new Padding(0, 0, 0, 16) };
        _updCard = new RoundPanel { Dock = DockStyle.Fill, Radius = Theme.CardRadius };
        var updCaption = Theme.SectionLabel(L.T("Agent updates"));
        updCaption.Location = new Point(24, 20);
        _updStatus = Theme.MakeLabel("", Theme.ValueFont, Theme.Text);
        _updStatus.Location = new Point(23, 40);
        _updMeta = Theme.MakeLabel("", Theme.UiFont, Theme.Text2);
        _updMeta.Location = new Point(24, 70);
        _updDetail = Theme.MakeLabel("", Theme.UiFont, Theme.Muted, autoSize: false);
        _updDetail.AutoEllipsis = true;
        _updDetail.Location = new Point(24, 94);
        _updDetail.Height = 20;
        _updCheckBtn = Theme.Make(L.T("Check for updates"), ButtonKind.Secondary, (_, _) => StartUpdateCheck(), 176);
        _updAutoCheck = new GlassCheckBox
        {
            Text = L.T("Install updates automatically"),
            Checked = updater.AutoInstall,
        };
        _updAutoCheck.CheckedChanged += (_, _) => _updater.SetAutoInstall(_updAutoCheck.Checked);
        _tips.SetToolTip(_updAutoCheck, "On: new releases are downloaded, verified and installed silently in the background.\nOff: you get a notification and install them yourself.");

        // Segmented "24 h | 48 h" picker for the background check interval (themed buttons; a WinForms
        // ComboBox can't be dark-themed reliably)
        _updInterval = AgentUpdateSettings.AllowedIntervalHours
            .Select(h => (Button)Theme.Make($"{h} h", ButtonKind.Segment, (_, _) => _updater.SetCheckIntervalHours(h), 56))
            .ToArray();
        foreach (var b in _updInterval)
        {
            b.Height = 28;
            b.Font = Theme.SmallFont;
            if (b is PillButton p) p.Radius = 14;
            _tips.SetToolTip(b, L.T("How often the agent checks for a new release in the background (installs silently when auto-install is on)."));
        }
        _updIntervalLabel = Theme.MakeLabel(L.T("Check every"), Theme.UiFont, Theme.Muted);
        PaintIntervalButtons(updater.CheckIntervalHours);

        _updLatest = Theme.MakeLabel("", Theme.MonoFont, Theme.Accent);
        _updLatest.Location = new Point(24, 126);
        _updNotes = new TextBox
        {
            RightToLeft = RightToLeft.No, // release notes are published in English
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Theme.Field,
            ForeColor = Theme.Text2,
            BorderStyle = BorderStyle.None,
            Font = Theme.UiFont,
            Dock = DockStyle.Fill,
        };
        _updNotes.HandleCreated += (_, _) => Theme.UseDarkScrollbars(_updNotes);
        _updNotesCard = new RoundPanel { Fill = Theme.Field, TopHighlight = false, Padding = new Padding(16, 10, 4, 10), Radius = Theme.PanelRadius, Location = new Point(24, 152), Height = 120 };
        _updNotesCard.Controls.Add(_updNotes);
        _updNowBtn = Theme.Make(L.T("Update now"), ButtonKind.Primary, (_, _) => StartUpdate(), 192);
        _updProgress = new ThinProgressBar { Width = 192, Visible = false };
        _updProgressText = new WrapLabel { Font = Theme.SmallFont, ForeColor = Theme.Muted };
        _updProgressText.Width = 192;
        _updProgressText.Height = 54;

        _updCard.Controls.AddRange([updCaption, _updStatus, _updMeta, _updDetail, _updCheckBtn, _updAutoCheck, _updIntervalLabel, .. _updInterval,
            _updLatest, _updNotesCard, _updNowBtn, _updProgress, _updProgressText]);
        _updCard.Resize += (_, _) => LayoutUpdatesCard();
        Theme.MirrorChildren(_updCard);
        updHost.Controls.Add(_updCard);
        updatesPage.Controls.Add(updHost);

        _pages = [devicePage, activityPage, updatesPage];
        Controls.Add(devicePage);
        Controls.Add(activityPage);
        Controls.Add(updatesPage);
        Controls.Add(bottomBar);
        Controls.Add(header);

        foreach (var line in _log.Snapshot()) _logBox.AppendText(line + Environment.NewLine);
        _log.LineAdded += OnLogLine;

        ShowPage(0);
        RefreshPairing();
        SetSession(null);

        _updater.StatusChanged += OnUpdaterStatus;
        RenderUpdateStatus(_updater.GetStatus());
        // Status events are dropped while the window has never been shown (no handle yet)
        VisibleChanged += (_, _) => { if (Visible) { RenderUpdateStatus(_updater.GetStatus()); RefreshPairing(); } };
    }

    /// <summary>Switches between "This device", "Activity" and "Updates".</summary>
    public void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i].Visible = i == index;
            _tabs[i].Selected = i == index;
            _tabs[i].Invalidate();
        }
    }

    private PillButton CopyButton(Func<string> value)
    {
        PillButton? b = null;
        b = Theme.Make(L.T("Copy"), ButtonKind.Secondary, (_, _) =>
        {
            try { Clipboard.SetText(value()); } catch { return; }
            b!.Text = L.T("Copied");
            var t = new System.Windows.Forms.Timer { Interval = 1400 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); if (!b.IsDisposed) b.Text = L.T("Copy"); };
            t.Start();
        }, 84);
        b.Height = 30;
        b.Font = Theme.SmallFont;
        return b;
    }

    /// <summary>Re-reads the pinned Controller store into the "Paired controller" card.</summary>
    public void RefreshPairing()
    {
        List<TrustedControllerStore.PinnedEntry> pins;
        try { pins = TrustedControllerStore.Load(); }
        catch { pins = []; }
        if (pins.Any(p => p.Sha256 == TrustedControllerStore.UnreadableStoreMarker))
        {
            _pairedTitle.Text = L.T("Pairing store damaged");
            _pairedTitle.ForeColor = Theme.Danger;
            _pairedFingerprint.Text = "—";
            _pairedDetail.Text = L.T("Every Controller is refused until it is reset (tray menu → Security).");
            return;
        }
        if (pins.Count == 0)
        {
            _pairedTitle.Text = L.T("Not paired yet");
            _pairedTitle.ForeColor = Theme.Text2;
            _pairedFingerprint.Text = "—";
            _pairedDetail.Text = L.T("Any valid Home RMS Controller can ask to pair. You approve each pairing here.");
            return;
        }
        var first = pins.OrderByDescending(p => p.PinnedAt).First();
        _pairedTitle.Text = string.IsNullOrWhiteSpace(first.Label) ? L.T("Paired controller") : first.Label;
        _pairedTitle.ForeColor = Theme.Text;
        _pairedFingerprint.Text = DeviceInfo.FormatFingerprint(first.Sha256);
        var since = L.T("Paired {0}", first.PinnedAt.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture));
        _pairedDetail.Text = pins.Count > 1 ? since + "  ·  " + L.T("+{0} more", pins.Count - 1) : since;
    }

    private void OnPreferencesChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(OnPreferencesChanged); return; }
        if (_controlCheck.Checked != AgentPreferences.RemoteControlAllowed) _controlCheck.Checked = AgentPreferences.RemoteControlAllowed;
        RenderStatus();
    }

    /// <summary>Keeps the "Start with Windows" switch in step with the tray menu.</summary>
    public void SetStartupChecked(bool enabled)
    {
        if (_startupCheck.Checked != enabled) _startupCheck.Checked = enabled;
    }

    // ------------------------------------------------------------------ updates
    /// <summary>Starts a GitHub check off the UI thread; the card refreshes from StatusChanged.</summary>
    public void StartUpdateCheck()
    {
        if (_updBusy) return;
        _updBusy = true;
        _updCheckBtn.Enabled = false;
        _ = Task.Run(async () =>
        {
            try { await _updater.CheckAsync(); }
            catch (Exception ex) { _log.Write($"[updater] check failed: {ex.Message}"); }
            finally { OnUi(() => { _updBusy = false; RenderUpdateStatus(_updater.GetStatus()); }); }
        });
    }

    /// <summary>Downloads and installs the available release (asks first; UAC when the swap needs admin).</summary>
    public void StartUpdate()
    {
        var s = _updater.GetStatus();
        if (_updBusy || s.LastResult is not { UpdateAvailable: true } r) return;
        if (s.SelfUpdateBlockedReason is { } blocked)
        {
            MessageBox.Show(this, blocked, L.T("Home RMS Agent — Update"), MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, Theme.MessageOptions);
            return;
        }

        var needsAdmin = _updater.NeedsElevationForSwap(out var adminReason);
        var prompt = L.T("Install Home RMS Agent {0} now?\n\nThe agent restarts after the update; an active remote session will be disconnected.", r.LatestTag) +
                     (needsAdmin ? $"\n\n{adminReason}\n" + L.T("Windows will ask for administrator approval for the install step.") : "");
        if (MessageBox.Show(this, prompt, L.T("Home RMS Agent — Update"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, Theme.MessageOptions) != DialogResult.Yes)
            return;

        _updBusy = true;
        RenderUpdateStatus(_updater.GetStatus());
        _ = Task.Run(async () =>
        {
            // Percent is rendered from StatusChanged, so no IProgress sink is needed here.
            try { await _updater.DownloadAndApplyAsync(null, allowElevationPrompt: needsAdmin); }
            catch (Exception ex) { _log.Write($"[updater] update not installed: {ex.Message}"); }
            finally { OnUi(() => { _updBusy = false; RenderUpdateStatus(_updater.GetStatus()); }); }
        });
    }

    private void OnUpdaterStatus(AgentUpdateStatus status) => OnUi(() => RenderUpdateStatus(status));

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return; // the constructor renders the initial state itself
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }

    private void RenderUpdateStatus(AgentUpdateStatus s)
    {
        if (IsDisposed) return;
        var r = s.LastResult;
        var latest = r?.LatestTag ?? "";
        (_updStatus.Text, _updStatus.ForeColor) = s.State switch
        {
            AgentUpdateState.Checking => (L.T("Checking for updates…"), Theme.Text),
            AgentUpdateState.UpToDate => (L.T("You're up to date"), Theme.Ok),
            AgentUpdateState.Available => (L.T("Update available: {0}", latest), Theme.Accent),
            AgentUpdateState.Downloading => (L.T("Downloading {0}… {1}%", latest, s.ProgressPercent), Theme.Accent),
            AgentUpdateState.Applying => (L.T("Installing {0} and restarting…", latest), Theme.Accent),
            AgentUpdateState.Error => (r is { UpdateAvailable: true } ? L.T("Update failed") : L.T("Update check failed"), Theme.Danger),
            _ => (L.T("Not checked yet"), Theme.Text),
        };

        var lastChecked = s.LastChecked is { } lc
            ? (lc.Date == DateTimeOffset.Now.Date ? L.T("today {0}", lc.ToString("HH:mm", CultureInfo.InvariantCulture))
                                                : lc.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture))
            : L.T("never");
        _updMeta.Text = L.T("Installed {0}   ·   Last checked {1}", ReleaseVersion.Display(s.Current), lastChecked);
        _tips.SetToolTip(_updMeta, s.AutoInstall
            ? L.T("Checks every {0} hours and installs new releases silently.", s.CheckIntervalHours)
            : L.T("Checks every {0} hours and only notifies.", s.CheckIntervalHours));
        PaintIntervalButtons(s.CheckIntervalHours);

        string detail;
        var detailColor = Theme.Muted;
        if (s.State == AgentUpdateState.Error) { detail = s.Message; detailColor = Theme.Danger; }
        else if (r is { UpdateAvailable: true } && s.SelfUpdateBlockedReason is { } why) detail = why;
        else if (r is { UpdateAvailable: true } && s.AutoInstall) detail = L.T("It will be installed automatically shortly, or click Update now.");
        else detail = "";
        _updDetail.Text = detail;
        _updDetail.ForeColor = detailColor;
        _tips.SetToolTip(_updDetail, detail);

        var working = s.State is AgentUpdateState.Downloading or AgentUpdateState.Applying;
        var expanded = r is { UpdateAvailable: true } || working;
        if (expanded && r is not null)
        {
            var parts = new List<string> { $"LATEST RELEASE  {latest}" };
            if (r.PublishedAt is { } pub) parts.Add("PUBLISHED " + pub.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture).ToUpperInvariant());
            if (r.AssetSize > 0) parts.Add((r.AssetSize / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB");
            _updLatest.Text = string.Join("  ·  ", parts);
            var notes = string.IsNullOrWhiteSpace(r.ReleaseNotes) ? L.T("(This release has no release notes.)") : r.ReleaseNotes;
            if (_updNotes.Text != notes) _updNotes.Text = notes;
        }

        _updProgress.Value = s.State == AgentUpdateState.Applying ? 100 : s.ProgressPercent;
        _updProgress.Visible = working;
        _updProgressText.Text = working ? s.Message
            : s.SelfUpdateBlockedReason is not null ? L.T("Install is unavailable for this build (see above).")
            : "Downloads, verifies the SHA-256 checksum and restarts the agent.";
        _updNowBtn.Enabled = !working && !_updBusy && s.CanSelfUpdate && r is { UpdateAvailable: true };
        _updCheckBtn.Enabled = !working && !_updBusy && s.State != AgentUpdateState.Checking;
        if (_updAutoCheck.Checked != s.AutoInstall) _updAutoCheck.Checked = s.AutoInstall;

        foreach (var c in new Control[] { _updLatest, _updNotesCard, _updNowBtn, _updProgressText })
            c.Visible = expanded;

        var height = (expanded ? UpdatesExpandedHeight : UpdatesCollapsedHeight) + 16;
        if (_updCard.Parent is { } host && host.Height != height) host.Height = height;
        LayoutUpdatesCard();
    }

    private void LayoutUpdatesCard()
    {
        var w = _updCard.ClientSize.Width;
        const int right = 24, colW = 192;
        _updCheckBtn.Location = new Point(w - right - _updCheckBtn.Width, 20);
        // LTR positions are computed into locals first: setting Location re-runs the Hebrew mirror at once
        var autoLeft = w - right - _updAutoCheck.PreferredSize.Width;
        _updAutoCheck.Location = new Point(autoLeft, 70);
        // Row under "Install updates automatically": "Check every [24 h][48 h]", right-aligned
        var x = w - right;
        for (var i = _updInterval.Length - 1; i >= 0; i--)
        {
            x -= _updInterval[i].Width;
            _updInterval[i].Location = new Point(x, 100);
            x -= 6;
        }
        var labelLeft = x - 6 - _updIntervalLabel.PreferredWidth;
        _updIntervalLabel.Location = new Point(labelLeft, 105);
        _updDetail.Width = Math.Max(120, Math.Min(autoLeft, labelLeft) - 16 - 24); // 24 = LTR left of the detail label
        var colX = w - right - colW;
        _updNowBtn.Location = new Point(colX, 148);
        _updProgress.Location = new Point(colX, 200);
        _updProgressText.Location = new Point(colX, 216);
        _updNotesCard.Width = Math.Max(160, colX - 20 - 24);
    }

    private void PaintIntervalButtons(int selectedHours)
    {
        for (var i = 0; i < _updInterval.Length; i++)
        {
            var on = AgentUpdateSettings.AllowedIntervalHours[i] == selectedHours;
            if (_updInterval[i] is not PillButton pill) continue;
            pill.Selected = on;
            pill.Invalidate();
        }
    }

    /// <summary>Closes the window for real (used by the UI preview / screenshot mode).</summary>
    public void ForceClose()
    {
        _exiting = true;
        Close();
    }

    public void SetAutoApproveChecked(bool enabled)
    {
        if (_autoApproveCheck.Checked != enabled)
            _autoApproveCheck.Checked = enabled;
    }

    /// <summary>Updates the status card. Pass null when nobody is viewing.</summary>
    public void SetSession(string? operatorName)
    {
        _sessionOperator = string.IsNullOrEmpty(operatorName) ? null : operatorName;
        RenderStatus();
    }

    /// <summary>Shows "Waiting for your approval" while an accept dialog is open (null when it closed).</summary>
    public void SetWaiting(string? operatorName)
    {
        _waitingOperator = string.IsNullOrEmpty(operatorName) ? null : operatorName;
        RenderStatus();
    }

    private void RenderStatus()
    {
        var active = _sessionOperator is not null;
        var waiting = !active && _waitingOperator is not null;
        if (active)
        {
            _statusTitle.Text = L.T("In session with {0}", _sessionOperator);
            _statusTitle.ForeColor = Theme.Danger;
            _statusDetail.Text = AgentPreferences.RemoteControlAllowed
                ? L.T("They can see this screen and use the mouse and keyboard. A red banner stays on screen until the session ends.")
                : L.T("They can see this screen (view only: remote control is off). A red banner stays on screen until the session ends.");
            _statusDetail.ForeColor = Theme.Text;
        }
        else if (waiting)
        {
            _statusTitle.Text = L.T("Waiting for your approval");
            _statusTitle.ForeColor = Theme.Warning;
            _statusDetail.Text = L.T("\"{0}\" is asking to connect. Answer the request on screen.", _waitingOperator);
            _statusDetail.ForeColor = Theme.Text2;
        }
        else
        {
            _statusTitle.Text = L.T("Ready");
            _statusTitle.ForeColor = Theme.Text;
            _statusDetail.Text = L.T("Nobody can see this screen until you accept a request.");
            _statusDetail.ForeColor = Theme.Text2;
        }
        // In session: the whole card turns rose with a halo so it can't be missed; waiting: amber;
        // ready: calm glass with the gradient frame of a healthy, listening agent
        var tint = active ? Theme.Danger : waiting ? Theme.Warning : (Color?)null;
        _statusCard.Fill = tint is { } t ? Color.FromArgb(235, Theme.Mix(Theme.Surface, t, 36)) : Theme.GlassFill;
        _statusCard.BorderColor = tint ?? Theme.Line;
        _statusCard.GlowBorder = tint is null;
        _statusCard.Halo = tint;
        _statusOrb.OrbColor = tint ?? Theme.Ok;
        _statusOrb.GradientRing = tint is null;
        _statusCard.Invalidate(true);
        _stopButton.Enabled = true; // stopping is always allowed (also revokes a grant without a stream)
    }

    private void OnLogLine(string line)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired) BeginInvoke(new Action<string>(AppendLine), line);
        else AppendLine(line);
    }

    private void AppendLine(string line)
    {
        if (_logBox.IsDisposed) return;
        _logBox.AppendText(line + Environment.NewLine);
    }

    private void RequestExit()
    {
        _exiting = true;
        ExitRequested?.Invoke();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _log.LineAdded -= OnLogLine;
            AgentPreferences.Changed -= OnPreferencesChanged;
            _updater.StatusChanged -= OnUpdaterStatus;
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Renders the agent window into a PNG file for documentation.</summary>
    public void SaveScreenshot(string filePath)
    {
        // A screen copy is exact (RTL mirroring, translucent glass, DWM title bar); DrawToBitmap is not.
        var wasTop = TopMost;
        TopMost = true;
        Activate();
        Refresh();
        var until = DateTime.UtcNow.AddMilliseconds(400);
        while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
        Theme.CaptureForm(this, filePath);
        TopMost = wasTop;
    }
}
