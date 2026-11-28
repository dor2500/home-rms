using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Shared.Updates;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// The agent's main window: current status, the active remote session (with a
/// one-click stop), agent updates, and the live activity log. Closing it hides to the tray; the
/// agent keeps running until "Exit agent" is chosen.
/// </summary>
internal sealed class MainForm : Form
{
    private readonly ActivityLog _log;
    private readonly Label _statusValue;
    private readonly Label _sessionTitle;
    private readonly Label _sessionDetail;
    private readonly RoundPanel _sessionCard;
    private readonly StatusOrb _sessionOrb;
    private readonly Panel _sessionText;
    private readonly Panel _stopWrap;
    private readonly Button _stopButton;
    private readonly TextBox _logBox;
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
    private readonly Label _updProgressText;
    private readonly CheckBox _updAutoCheck;
    private readonly Button[] _updInterval;
    private readonly Label _updIntervalLabel;
    private readonly ToolTip _tips = new();
    private bool _updBusy;

    public MainForm(ActivityLog log, int port, AgentUpdater updater, bool initialAutoApprove = false)
    {
        _log = log;
        _updater = updater;

        var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var verStr = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

        AutoScaleMode = AutoScaleMode.None;
        Text = L.T("Home RMS Agent {0} — Endpoint Monitor", verStr);
        Icon = Theme.LoadAppIcon();
        ClientSize = new Size(900, 820);
        MinimumSize = new Size(780, 720);
        StartPosition = FormStartPosition.CenterScreen;
        Theme.ApplyRtl(this);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.UiFont;
        Theme.ApplyWindowChrome(this);

        // ---------- header ----------
        var header = new Panel { Dock = DockStyle.Top, Height = 104, BackColor = Theme.Bg };
        header.Paint += (_, e) => Theme.PaintBackdrop(e.Graphics, header.ClientRectangle);
        header.Resize += (_, _) => header.Invalidate();
        var titleLeft = 32;
        if (Theme.LoadBrandBitmap() is { } logoBmp)
        {
            var logoBox = new PictureBox
            {
                Image = logoBmp,
                SizeMode = PictureBoxSizeMode.Zoom,
                Size = new Size(48, 48),
                Location = new Point(32, 28),
                BackColor = Color.Transparent,
            };
            header.Controls.Add(logoBox);
            titleLeft = 96;
        }
        var appTitle = new Label
        {
            Text = L.T("Home RMS Agent"),
            Font = Theme.TitleFont,
            ForeColor = Theme.Text,
            BackColor = Theme.Bg,
            AutoSize = true,
            Location = new Point(titleLeft - 3, 20),
        };
        var appSub = new Label
        {
            Text = L.T("Viewed or controlled only with your explicit permission. Every action is logged below."),
            ForeColor = Theme.Text2,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            AutoSize = true,
            Location = new Point(titleLeft, 62),
        };
        var verBadge = new Chip
        {
            Text = $"{verStr}  ·  github.com/dor2500/home-rms",
            Font = Theme.MonoFont,
            ForeColor = Theme.Text2,
            ChipFill = Theme.Surface,
            ChipBorder = Theme.Line,
            DotColor = Theme.Accent,
            Cursor = Cursors.Hand,
        };
        verBadge.FitToText();
        verBadge.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://github.com/dor2500/home-rms") { UseShellExecute = true }); } catch { }
        };
        _tips.SetToolTip(verBadge, L.T("Open the project on GitHub"));
        header.Controls.Add(appTitle);
        header.Controls.Add(appSub);
        header.Controls.Add(verBadge);
        void PlaceBadge() => verBadge.Location = new Point(header.ClientSize.Width - 32 - verBadge.Width, 30);
        header.Resize += (_, _) => PlaceBadge();
        PlaceBadge();
        Theme.MirrorChildren(header);

        // ---------- body ----------
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(32, 24, 32, 18), BackColor = Theme.Bg };

        // Bottom action bar
        var bottomBar = new Panel { Dock = DockStyle.Bottom, Height = 58, BackColor = Theme.Bg, Padding = new Padding(0, 16, 0, 0) };
        _autoApproveCheck = new LimeCheckBox
        {
            Text = L.T("Auto-approve connections (no prompt)"),
            Checked = initialAutoApprove,
            BackColor = Theme.Bg,
            Location = new Point(0, 24),
        };
        _autoApproveCheck.CheckedChanged += (_, _) => AutoApproveChanged?.Invoke(_autoApproveCheck.Checked);
        _tips.SetToolTip(_autoApproveCheck, L.T("When on, Controllers connect without asking you first. The red banner is still shown."));

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 440,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = Theme.Bg,
        };
        var exitBtn = Theme.Make(L.T("Exit Agent"), ButtonKind.DangerOutline, (_, _) => RequestExit(), 120);
        exitBtn.Margin = Padding.Empty;
        var hideBtn = Theme.Make(L.T("Hide to Tray"), ButtonKind.Secondary, (_, _) => Hide(), 128);
        var tfaBtn = Theme.Make(L.T("2FA Setup"), ButtonKind.Secondary, (_, _) => TrayApplicationContext.Show2FaDialog(), 112);
        actions.Controls.Add(exitBtn);
        actions.Controls.Add(hideBtn);
        actions.Controls.Add(tfaBtn);
        bottomBar.Controls.Add(_autoApproveCheck);
        bottomBar.Controls.Add(actions);
        Theme.MirrorChildren(bottomBar);

        // Activity log (fills remaining space)
        var logHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var logCard = new RoundPanel { Dock = DockStyle.Fill, BackColor = Theme.Field, Padding = new Padding(18, 14, 8, 14), Radius = Theme.CardRadius };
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
        var logCaptionRow = new Panel { Dock = DockStyle.Top, Height = 34, BackColor = Theme.Bg };
        var logCaption = Theme.SectionLabel(L.T("Live activity log"));
        logCaption.Location = new Point(2, 8);
        logCaption.BackColor = Theme.Bg;
        var liveChip = new Chip
        {
            Text = "LIVE",
            ForeColor = Theme.Accent,
            ChipFill = Theme.Mix(Theme.Bg, Theme.Accent, 20),
            ChipBorder = Theme.Mix(Theme.Bg, Theme.Accent, 70),
            DotColor = Theme.Accent,
        };
        liveChip.FitToText();
        liveChip.Height = 22;
        logCaptionRow.Controls.Add(logCaption);
        logCaptionRow.Controls.Add(liveChip);
        logCaptionRow.Layout += (_, _) => liveChip.Location = new Point(2 + logCaption.Width + 10, 4);
        Theme.MirrorChildren(logCaptionRow);
        _logBox.HandleCreated += (_, _) => Theme.UseDarkScrollbars(_logBox);
        logCard.Controls.Add(_logBox);
        logHost.Controls.Add(logCard);
        logHost.Controls.Add(logCaptionRow);

        // Session card
        var sessionHost = new Panel { Dock = DockStyle.Top, Height = 116, Padding = new Padding(0, 0, 0, 16), BackColor = Theme.Bg };
        _sessionCard = new RoundPanel { Dock = DockStyle.Fill, BackColor = Theme.Card, Padding = new Padding(18, 0, 20, 0), Radius = Theme.CardRadius };
        _sessionOrb = new StatusOrb { Dock = DockStyle.Left, Width = 56 };
        _sessionText = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
        _sessionTitle = new Label { Font = Theme.ValueFont, AutoSize = true, Location = new Point(12, 20), ForeColor = Theme.Text };
        _sessionDetail = new Label { Font = Theme.UiFont, ForeColor = Theme.Text2, AutoSize = true, Location = new Point(13, 52) };
        _sessionText.Controls.Add(_sessionTitle);
        _sessionText.Controls.Add(_sessionDetail);
        _stopButton = Theme.Make(L.T("Stop Session"), ButtonKind.Danger, (_, _) => RevokeRequested?.Invoke(), 148);
        _stopButton.Dock = DockStyle.Right;
        _stopButton.Enabled = false;
        _stopWrap = new Panel { Dock = DockStyle.Right, Width = 150, Padding = new Padding(0, 30, 0, 30), BackColor = Theme.Card };
        _stopWrap.Controls.Add(_stopButton);
        _sessionCard.Controls.Add(_sessionText);
        _sessionCard.Controls.Add(_sessionOrb);
        _sessionCard.Controls.Add(_stopWrap);
        Theme.MirrorChildren(_sessionCard);
        Theme.MirrorChildren(_sessionText);
        Theme.MirrorChildren(_stopWrap);
        sessionHost.Controls.Add(_sessionCard);

        // Updates card (collapsed: status row; expanded when a release is available)
        var updHost = new Panel { Dock = DockStyle.Top, Height = UpdatesCollapsedHeight + 18, Padding = new Padding(0, 0, 0, 18), BackColor = Theme.Bg };
        _updCard = new RoundPanel { Dock = DockStyle.Fill, BackColor = Theme.Card, Radius = Theme.CardRadius };
        var updCaption = Theme.SectionLabel(L.T("Agent updates"));
        updCaption.Location = new Point(24, 18);
        updCaption.BackColor = Theme.Card;
        _updStatus = new Label { Font = Theme.ValueFont, ForeColor = Theme.Text, AutoSize = true, Location = new Point(23, 38), BackColor = Theme.Card };
        _updMeta = new Label { Font = Theme.UiFont, ForeColor = Theme.Text2, AutoSize = true, Location = new Point(24, 68), BackColor = Theme.Card };
        _updDetail = new Label { Font = Theme.UiFont, ForeColor = Theme.Muted, AutoSize = false, AutoEllipsis = true, Location = new Point(24, 92), Height = 20, BackColor = Theme.Card };
        _updCheckBtn = Theme.Make(L.T("Check for updates"), ButtonKind.Secondary, (_, _) => StartUpdateCheck(), 170);
        _updAutoCheck = new LimeCheckBox
        {
            Text = L.T("Install updates automatically"),
            Checked = updater.AutoInstall,
            BackColor = Theme.Card,
        };
        _updAutoCheck.CheckedChanged += (_, _) => _updater.SetAutoInstall(_updAutoCheck.Checked);
        _tips.SetToolTip(_updAutoCheck, "On: new releases are downloaded, verified and installed silently in the background.\nOff: you get a notification and install them yourself.");

        // Segmented "24 h | 48 h" picker for the background check interval (themed buttons; a WinForms
        // ComboBox can't be dark-themed reliably)
        _updInterval = AgentUpdateSettings.AllowedIntervalHours
            .Select(h => (Button)Theme.Make($"{h} h", ButtonKind.Segment, (_, _) => _updater.SetCheckIntervalHours(h), 54))
            .ToArray();
        foreach (var b in _updInterval)
        {
            b.Height = 28;
            b.Font = Theme.SmallFont;
            if (b is PillButton p) p.Radius = 14;
            _tips.SetToolTip(b, L.T("How often the agent checks for a new release in the background (installs silently when auto-install is on)."));
        }
        _updIntervalLabel = new Label { Text = L.T("Check every"), Font = Theme.UiFont, ForeColor = Theme.Muted, AutoSize = true, BackColor = Theme.Card };
        PaintIntervalButtons(updater.CheckIntervalHours);

        _updLatest = new Label { Font = Theme.MonoFont, ForeColor = Theme.Accent, AutoSize = true, Location = new Point(24, 124), BackColor = Theme.Card };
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
        _updNotesCard = new RoundPanel { BackColor = Theme.Field, Padding = new Padding(14, 10, 4, 10), Radius = 12, Location = new Point(24, 148), Height = 124 };
        _updNotesCard.Controls.Add(_updNotes);
        _updNowBtn = Theme.Make(L.T("Update now"), ButtonKind.Primary, (_, _) => StartUpdate(), 190);
        _updProgress = new ThinProgressBar { Width = 190, Visible = false };
        _updProgressText = new Label { Font = Theme.SmallFont, ForeColor = Theme.Muted, AutoSize = false, Width = 190, Height = 54, BackColor = Theme.Card };

        _updCard.Controls.AddRange([updCaption, _updStatus, _updMeta, _updDetail, _updCheckBtn, _updAutoCheck, _updIntervalLabel, .. _updInterval,
            _updLatest, _updNotesCard, _updNowBtn, _updProgress, _updProgressText]);
        _updCard.Resize += (_, _) => LayoutUpdatesCard();
        Theme.MirrorChildren(_updCard);
        updHost.Controls.Add(_updCard);

        // Stat cards: four equal columns that stretch with the window
        var stats = new TableLayoutPanel { Dock = DockStyle.Top, Height = 112, BackColor = Theme.Bg, Padding = new Padding(0, 0, 0, 16), ColumnCount = 4, RowCount = 1 };
        for (var i = 0; i < 4; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _statusValue = AddStat(stats, L.T("Status"), L.T("Listening"), 0, mono: false);
        AddStat(stats, L.T("Endpoint port"), port.ToString(CultureInfo.InvariantCulture), 1, mono: true);
        AddStat(stats, L.T("Authentication"), L.T("Mutual TLS"), 2, mono: false);
        AddStat(stats, L.T("Computer"), Environment.MachineName, 3, mono: true);

        body.Controls.Add(logHost);
        body.Controls.Add(bottomBar);
        body.Controls.Add(updHost);
        body.Controls.Add(sessionHost);
        body.Controls.Add(stats);

        Controls.Add(body);
        Controls.Add(header);

        foreach (var line in _log.Snapshot()) _logBox.AppendText(line + Environment.NewLine);
        _log.LineAdded += OnLogLine;

        SetSession(null);

        _updater.StatusChanged += OnUpdaterStatus;
        RenderUpdateStatus(_updater.GetStatus());
        // Status events are dropped while the window has never been shown (no handle yet)
        VisibleChanged += (_, _) => { if (Visible) RenderUpdateStatus(_updater.GetStatus()); };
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
        const int right = 24, colW = 190;
        _updCheckBtn.Location = new Point(w - right - _updCheckBtn.Width, 20);
        _updAutoCheck.Location = new Point(w - right - _updAutoCheck.PreferredSize.Width, 70);
        // Row under "Install updates automatically": "Check every [24 h][48 h]", right-aligned
        var x = w - right;
        for (var i = _updInterval.Length - 1; i >= 0; i--)
        {
            x -= _updInterval[i].Width;
            _updInterval[i].Location = new Point(x, 100);
            x -= 6;
        }
        _updIntervalLabel.Location = new Point(x - 6 - _updIntervalLabel.PreferredWidth, 105);
        _updDetail.Width = Math.Max(120, Math.Min(_updAutoCheck.Left, _updIntervalLabel.Left) - 16 - 24); // 24 = LTR left of the detail label (its Left is mirrored in Hebrew)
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

    /// <summary>Updates the session card. Pass null when nobody is viewing.</summary>
    public void SetSession(string? operatorName)
    {
        var active = !string.IsNullOrEmpty(operatorName);
        if (active)
        {
            _sessionTitle.Text = L.T("ACTIVE SESSION: '{0}' is viewing this screen", operatorName);
            _sessionTitle.ForeColor = Theme.Danger;
            _sessionDetail.Text = L.T("A persistent red banner is displayed on your desktop. Click 'Stop Session' to revoke immediately.");
            _sessionDetail.ForeColor = Theme.Text;
        }
        else
        {
            _sessionTitle.Text = L.T("No active remote session");
            _sessionTitle.ForeColor = Theme.Text;
            _sessionDetail.Text = L.T("Your screen is private. Remote viewing requires your explicit consent.");
            _sessionDetail.ForeColor = Theme.Text2;
        }
        // Active: the whole card turns red-tinted with a red border so it can't be missed
        var cardBack = active ? Theme.Mix(Theme.Card, Theme.Danger, 26) : Theme.Card;
        _sessionCard.BackColor = cardBack;
        _sessionCard.BorderColor = active ? Theme.Danger : Theme.Line;
        _sessionText.BackColor = cardBack;
        _stopWrap.BackColor = cardBack;
        _sessionOrb.OrbColor = active ? Theme.Danger : Theme.Ok;
        _sessionCard.Invalidate(true);
        _stopButton.Enabled = active;
        _statusValue.Text = active ? L.T("In session") : L.T("Listening");
        _statusValue.ForeColor = active ? Theme.Danger : Theme.Ok;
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
            _updater.StatusChanged -= OnUpdaterStatus;
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Renders the agent window into a PNG file for documentation.</summary>
    public void SaveScreenshot(string filePath)
    {
        // DrawToBitmap does not mirror RightToLeftLayout windows; copy the screen in Hebrew.
        if (RightToLeftLayout && Visible)
        {
            var wasTop = TopMost;
            TopMost = true;
            Activate();
            Refresh();
            var until = DateTime.UtcNow.AddMilliseconds(400);
            while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
            Theme.CaptureForm(this, filePath);
            TopMost = wasTop;
            return;
        }
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static Label AddStat(TableLayoutPanel host, string caption, string value, int column, bool mono)
    {
        var card = new RoundPanel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(column == 0 ? 0 : 6, 0, column == 3 ? 0 : 6, 0),
            BackColor = Theme.Card,
            Radius = Theme.CardRadius,
        };
        var cap = Theme.SectionLabel(caption);
        cap.Location = new Point(18, 18);
        cap.BackColor = Theme.Card;
        var val = new Label
        {
            Text = value,
            Font = mono ? Theme.MonoValueFont : Theme.ValueFont,
            ForeColor = Theme.Text,
            BackColor = Theme.Card,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(17, 44),
            Height = 30,
        };
        card.Resize += (_, _) => val.Width = Math.Max(40, card.ClientSize.Width - 32);
        card.Controls.Add(cap);
        card.Controls.Add(val);
        Theme.MirrorChildren(card);
        host.Controls.Add(card, column, 0);
        return val;
    }
}
