using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Shared.Security;
using Microsoft.Win32;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// Owns the agent's UI lifetime: the main status window, the tray icon, the
/// consent prompt, and the "being viewed" banner. Implements <see cref="IConsentUi"/>
/// so the gRPC layer can prompt and signal the user on the UI thread.
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext, IConsentUi
{
    private readonly ConsentCoordinator _consent;
    private readonly NotifyIcon _tray;
    private MainForm _form;
    private readonly ViewingBanner _banner;
    private readonly SessionPanel _sessionPanel;
    private readonly SynchronizationContext _ui;
    private readonly Icon _idleIcon;
    private readonly Icon _activeIcon;
    private volatile bool _autoConsent;
    private readonly string? _screenshotPath;
    private readonly AgentUpdater _updater;
    private readonly ActivityLog _log;
    private readonly int _port;
    private ToolStripMenuItem _updateNowItem = null!;
    private ToolStripMenuItem _autoApproveItem = null!;
    private string? _sessionOperator;
    private readonly bool _preview;

    /// <summary>Name of the per-user language preference file (%AppData%\HomeRMS\agent.language).</summary>
    internal const string LanguageApp = "agent";

    public TrayApplicationContext(
        ConsentCoordinator consent,
        ActivityLog log,
        int port,
        AgentUpdater updater,
        bool autoConsent = false,
        string? screenshotPath = null,
        bool showWindowOnStartup = false,
        bool preview = false)
    {
        _preview = preview;
        _consent = consent;
        _autoConsent = autoConsent || IsAutoApproveEnabled();
        _screenshotPath = screenshotPath;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _log = log;
        _port = port;

        _idleIcon = Theme.CreateDot(Theme.Accent);
        _activeIcon = Theme.CreateDot(Theme.Danger);

        _updater = updater;
        _form = CreateMainForm();

        _banner = new ViewingBanner(onStop: () => _consent.RevokeAll());
        _sessionPanel = new SessionPanel(onDisconnect: () => _consent.RevokeAll());

        _tray = new NotifyIcon
        {
            Icon = _idleIcon,
            Visible = true,
            Text = L.T("Home RMS — idle"),
            ContextMenuStrip = BuildMenu(),
        };
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) => ShowMain();

        _updater.StatusChanged += OnUpdaterStatus;
        _updater.UpdateAvailableNotification += OnUpdateAvailable;
        OnUpdaterStatus(_updater.GetStatus());

        _consent.AttachUi(this);

        if (showWindowOnStartup || !string.IsNullOrWhiteSpace(_screenshotPath))
        {
            _form.Show();
        }
    }

    private MainForm CreateMainForm()
    {
        var form = new MainForm(_log, _port, _updater, _autoConsent, _preview);
        form.RevokeRequested += () => _consent.RevokeAll();
        form.ExitRequested += () => ExitThread();
        form.AutoApproveChanged += enabled =>
        {
            _autoConsent = enabled;
            SetAutoApproveEnabled(enabled);
            if (_autoApproveItem is not null && _autoApproveItem.Checked != enabled) _autoApproveItem.Checked = enabled;
        };
        return form;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(L.T("Open Home RMS"), null, (_, _) => ShowMain());
        menu.Items.Add(L.T("Stop any active session"), null, (_, _) => _consent.RevokeAll());
        menu.Items.Add(new ToolStripSeparator());
        _autoApproveItem = new ToolStripMenuItem(L.T("Auto-approve connections (no prompt)"))
        {
            Checked = _autoConsent,
            CheckOnClick = true
        };
        _autoApproveItem.CheckedChanged += (_, _) =>
        {
            _autoConsent = _autoApproveItem.Checked;
            SetAutoApproveEnabled(_autoConsent);
            _form.SetAutoApproveChecked(_autoConsent);
        };
        menu.Items.Add(_autoApproveItem);
        var startupItem = new ToolStripMenuItem(L.T("Start with Windows"))
        {
            Checked = IsStartupEnabled(),
            CheckOnClick = true
        };
        startupItem.CheckedChanged += (_, _) =>
        {
            if (startupItem.Checked != IsStartupEnabled()) SetStartupEnabled(startupItem.Checked);
            _form.SetStartupChecked(startupItem.Checked);
        };
        menu.Items.Add(startupItem);
        // the window can change this switch too: re-read it whenever the menu opens
        menu.Opening += (_, _) => { if (startupItem.Checked != IsStartupEnabled()) startupItem.Checked = IsStartupEnabled(); };
        menu.Items.Add(L.T("2FA Security Setup"), null, (_, _) => Show2FaDialog());
        menu.Items.Add(L.T("Security: Reset Pinned Controllers"), null, (_, _) => ResetPinning());

        // Language / שפה: always bilingual so it can be found whatever the current language is.
        var langItem = new ToolStripMenuItem("Language / שפה");
        var pref = LanguagePreference.Load(LanguageApp);
        foreach (var (value, label) in new[] { (L.Auto, L.T("Automatic (Windows language)")), (L.English, "English"), (L.Hebrew, "עברית") })
        {
            var item = new ToolStripMenuItem(label) { Checked = pref == value };
            item.Click += (_, _) => SetLanguage(value);
            langItem.DropDownItems.Add(item);
        }
        menu.Items.Add(langItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("Check for updates…"), null, (_, _) => { ShowMain(); _form.StartUpdateCheck(); });
        _updateNowItem = new ToolStripMenuItem(L.T("Update")) { Visible = false, Font = new Font(menu.Font, FontStyle.Bold) };
        _updateNowItem.Click += (_, _) => { ShowMain(); _form.StartUpdate(); };
        menu.Items.Add(_updateNowItem);
        menu.Items.Add(L.T("About Home RMS Agent"), null, (_, _) => ShowAbout());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("Exit agent"), null, (_, _) => ExitThread());
        Theme.StyleMenu(menu);
        Theme.ApplyRtl(menu);
        return menu;
    }

    /// <summary>
    /// Switches the agent UI language and rebuilds the long-lived windows (tray menu, main window);
    /// consent prompts, the viewing banner and dialogs are built on demand and follow immediately.
    /// </summary>
    private void SetLanguage(string preference)
    {
        LanguagePreference.Save(LanguageApp, preference);
        L.SetLanguage(preference);

        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = BuildMenu();
        old?.Dispose();
        OnUpdaterStatus(_updater.GetStatus());
        _tray.Text = Trim63(_sessionOperator is null ? L.T("Home RMS — idle") : L.T("Home RMS — {0} is viewing", _sessionOperator));

        var wasVisible = _form.Visible;
        var oldForm = _form;
        _form = CreateMainForm();
        _form.SetSession(_sessionOperator);
        oldForm.ForceClose();
        oldForm.Dispose();
        if (wasVisible) ShowMain();
        _banner.Relocalize();
        if (_sessionPanel.Visible && _sessionOperator is not null) _sessionPanel.ShowFor(_sessionOperator);
    }

    /// <summary>NotifyIcon.Text is limited to 63 characters.</summary>
    private static string Trim63(string s) => s.Length <= 63 ? s : s[..62] + "…";

    // Raised on worker threads: marshal to the UI thread.
    private void OnUpdaterStatus(AgentUpdateStatus s) => _ui.Post(_ =>
    {
        var r = s.LastResult;
        var show = r is { UpdateAvailable: true } && s.State is not (AgentUpdateState.Downloading or AgentUpdateState.Applying);
        _updateNowItem.Text = L.T("Update to {0}", r?.LatestTag);
        _updateNowItem.Visible = show;
        _updateNowItem.Enabled = s.CanSelfUpdate;
    }, null);

    private void OnUpdateAvailable(UpdateCheckResult r) => _ui.Post(_ =>
        _tray.ShowBalloonTip(10_000, L.T("Home RMS Agent {0} available", r.LatestTag),
            L.T("You have {0}. Open Home RMS (or right-click the tray icon) to install the update.", Shared.Updates.ReleaseVersion.Display(r.Current)),
            ToolTipIcon.Info), null);

    private void ShowMain()
    {
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    // --- IConsentUi (marshalled to the UI thread) ---
    public bool AskControlConsent(string operatorName, string action) =>
        AskControlConsent(operatorName, action, CancellationToken.None);

    public bool AskControlConsent(string operatorName, string action, CancellationToken ct) =>
        AskControlConsent(new ConsentRequest(operatorName, action), ct);

    public bool AskControlConsent(ConsentRequest request, CancellationToken ct)
    {
        // "Auto-approve" covers viewing/control of an already paired Controller only — never pairing.
        if (_autoConsent) return true;
        return ShowSerializedPrompt(request.OperatorName, () => ConsentPrompt.Show(request, ct), ct);
    }

    public bool AskPairingConsent(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct) =>
        ShowSerializedPrompt(operatorName, () => ConsentPrompt.ShowPairing(operatorName, fingerprint, remoteAddress, ct), ct);

    // One prompt at a time: concurrent requests queue (bounded) instead of stacking topmost dialogs.
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private static readonly TimeSpan PromptQueueTimeout = TimeSpan.FromSeconds(90);

    private bool ShowSerializedPrompt(string operatorName, Func<bool> show, CancellationToken ct)
    {
        try
        {
            if (!_promptGate.Wait(PromptQueueTimeout, ct)) return false;
        }
        catch (OperationCanceledException) { return false; }

        try
        {
            if (ct.IsCancellationRequested) return false;
            var result = false;
            _ui.Send(_ =>
            {
                // The window shows "Waiting for your approval" only while the dialog is actually open
                _form.SetWaiting(operatorName);
                try { result = show(); }
                finally
                {
                    _form.SetWaiting(null);
                    _form.RefreshPairing();
                }
            }, null);
            return result && !ct.IsCancellationRequested;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    public void SetViewingActive(bool active, string? operatorName)
    {
        _ui.Post(_ =>
        {
            _tray.Icon = active ? _activeIcon : _idleIcon;
            _sessionOperator = active ? operatorName : null;
            _tray.Text = Trim63(active ? L.T("Home RMS — {0} is viewing", operatorName) : L.T("Home RMS — idle"));
            _form.SetSession(active ? operatorName : null);
            if (active)
            {
                _banner.ShowFor(operatorName ?? L.T("operator"));
                _sessionPanel.ShowFor(operatorName ?? L.T("operator"));
            }
            else
            {
                _banner.Hide();
                _sessionPanel.Hide();
            }

            if (active && !string.IsNullOrWhiteSpace(_screenshotPath))
            {
                try { _form.SaveScreenshot(_screenshotPath); } catch { }
            }
        }, null);
    }

    private static string AutoApproveFlagPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HomeRMS", "agent-auto-approve.flag");

    private static bool IsAutoApproveEnabled() => File.Exists(AutoApproveFlagPath);

    private static void SetAutoApproveEnabled(bool enable)
    {
        try
        {
            if (enable)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoApproveFlagPath)!);
                File.WriteAllText(AutoApproveFlagPath, "1");
            }
            else if (File.Exists(AutoApproveFlagPath))
            {
                File.Delete(AutoApproveFlagPath);
            }
        }
        catch { }
    }

    /// <summary>
    /// 2FA setup: live code, authenticator secret and QR. <paramref name="previewConfig"/> (UI preview only)
    /// shows sample data without touching the stored configuration; <paramref name="screenshotPath"/> captures
    /// the dialog and closes it.
    /// </summary>
    internal static void Show2FaDialog(TwoFactorConfig? previewConfig = null, string? screenshotPath = null)
    {
        var preview = previewConfig is not null;
        var cfg = previewConfig ?? TwoFactorStore.LoadAgent();
        void Save(TwoFactorConfig c) { if (!preview) TwoFactorStore.SaveAgent(c); }
        using var dlg = new AuroraForm
        {
            Text = L.T("Home RMS Agent — 2FA Security"),
            ClientSize = new Size(640, 432),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            Icon = Theme.LoadAppIcon()
        };
        Theme.ApplyRtl(dlg);
        Theme.ApplyWindowChrome(dlg);
        dlg.Paint += (_, e) => Theme.PaintGlowLine(e.Graphics, 32, dlg.ClientSize.Width - 32, dlg.ClientSize.Height - 80, 110);

        static Image LoadQr(string secret)
        {
            var uri = TotpHelper.BuildOtpAuthUri("HomeRMS-Agent", Environment.MachineName, secret);
            var png = TotpHelper.GenerateQrPng(uri, 5);
            using var ms = new MemoryStream(png);
            return Image.FromStream(ms);
        }

        var heading = Theme.SectionLabel(L.T("Two-factor pairing"));
        heading.Location = new Point(32, 32);
        var reqCheck = new GlassCheckBox
        {
            Text = L.T("Require 2FA code for initial Controller pairing"),
            Checked = cfg.RequireOnStartupOrPair,
            Location = new Point(30, 54),
        };
        reqCheck.CheckedChanged += (_, _) =>
        {
            cfg = cfg with { RequireOnStartupOrPair = reqCheck.Checked };
            Save(cfg);
        };

        // Live code on a glass card with a draining 30-second bar
        var codeCard = new RoundPanel { Location = new Point(32, 96), Size = new Size(360, 120), Radius = Theme.CardRadius, GlowBorder = true };
        var codeLabel = Theme.MakeLabel(TotpHelper.ComputeCode(cfg.TotpSecret), Theme.CodeFont, Theme.Accent);
        codeLabel.Location = new Point(20, 14);
        var timerLabel = Theme.MakeLabel(L.T("Refreshes in {0}s", TotpHelper.SecondsRemaining()), Theme.SmallFont, Theme.Text2);
        timerLabel.Location = new Point(24, 74);
        var period = new ThinProgressBar { Location = new Point(24, 98), Size = new Size(312, 6), Value = TotpHelper.SecondsRemaining() * 100 / 30 };
        codeCard.Controls.AddRange([codeLabel, timerLabel, period]);
        Theme.MirrorChildren(codeCard);

        var secLabel = Theme.SectionLabel(L.T("Authenticator secret (Base32)"));
        secLabel.Location = new Point(32, 236);
        var secCard = new RoundPanel { Fill = Theme.Field, TopHighlight = false, Radius = Theme.PanelRadius, Location = new Point(32, 258), Size = new Size(360, 40), Padding = new Padding(14, 11, 10, 6) };
        var secBox = new TextBox
        {
            RightToLeft = RightToLeft.No,
            Text = cfg.TotpSecret,
            ReadOnly = true,
            BackColor = Theme.Field,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            Font = Theme.MonoFont
        };
        secCard.Controls.Add(secBox);

        // QR on a white tile framed by the accent gradient
        var qrCard = new RoundPanel { Location = new Point(416, 32), Size = new Size(192, 266), Radius = Theme.CardRadius, Padding = new Padding(16) };
        var qrBox = new PictureBox
        {
            Image = LoadQr(cfg.TotpSecret),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            Padding = new Padding(6),
            Size = new Size(160, 160),
            Location = new Point(16, 16)
        };
        var qrHint = new WrapLabel { Text = L.T("Scan with your authenticator app"), Font = Theme.SmallFont, ForeColor = Theme.Text2, Align = HorizontalAlignment.Center };
        qrHint.Location = new Point(12, 188);
        qrHint.Size = new Size(168, 64);
        qrCard.Controls.AddRange([qrBox, qrHint]);

        var copyUriBtn = Theme.Make(L.T("Copy authenticator URI"), ButtonKind.Secondary, (_, _) =>
        {
            Clipboard.SetText(TotpHelper.BuildOtpAuthUri("HomeRMS-Agent", Environment.MachineName, cfg.TotpSecret));
        }, 204);
        copyUriBtn.Location = new Point(32, dlg.ClientSize.Height - 60);

        var regenBtn = Theme.Make(L.T("Regenerate secret"), ButtonKind.DangerOutline, (_, _) =>
        {
            cfg = cfg with { TotpSecret = TotpHelper.GenerateSecretBase32() };
            Save(cfg);
            secBox.Text = cfg.TotpSecret;
            codeLabel.Text = TotpHelper.ComputeCode(cfg.TotpSecret);
            qrBox.Image?.Dispose();
            qrBox.Image = LoadQr(cfg.TotpSecret);
        }, 176);
        regenBtn.Location = new Point(244, dlg.ClientSize.Height - 60);

        var closeBtn = Theme.Make(L.T("Close"), ButtonKind.Primary, (_, _) => dlg.Close(), 112);
        closeBtn.Location = new Point(dlg.ClientSize.Width - 32 - 112, dlg.ClientSize.Height - 60);

        using var tick = new System.Windows.Forms.Timer { Interval = 1000 };
        tick.Tick += (_, _) =>
        {
            codeLabel.Text = TotpHelper.ComputeCode(cfg.TotpSecret);
            timerLabel.Text = L.T("Refreshes in {0}s", TotpHelper.SecondsRemaining());
            period.Value = TotpHelper.SecondsRemaining() * 100 / 30;
        };
        tick.Start();

        Theme.AddLayer(dlg, [heading, reqCheck, codeCard, secLabel, secCard, qrCard, copyUriBtn, regenBtn, closeBtn]);
        dlg.AcceptButton = closeBtn;
        CaptureWhenShown(dlg, screenshotPath);
        dlg.ShowDialog();
    }

    /// <summary>UI preview only: once the dialog has painted, save it as a PNG and close it.</summary>
    private static void CaptureWhenShown(Form dlg, string? screenshotPath)
    {
        if (screenshotPath is null) return;
        dlg.Shown += (_, _) =>
        {
            var t = new System.Windows.Forms.Timer { Interval = 700 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); dlg.Refresh(); Theme.CaptureForm(dlg, screenshotPath); dlg.Close(); };
            t.Start();
        };
    }

    private void ResetPinning()
    {
        // Any grant / open session belongs to a controller that may be about to lose its pin
        _consent.RevokeAll();
        var pins = TrustedControllerStore.Load();
        var count = pins.Count;
        if (pins.Any(p => p.Sha256 == TrustedControllerStore.UnreadableStoreMarker))
        {
            if (MessageBox.Show(L.T("The pinned-Controller store is damaged ({0}).", TrustedControllerStore.LastLoadError) + "\n" +
                                L.T("Every Controller is refused until it is reset. Reset it now? You will need to re-pair your Controller."),
                    L.T("Home RMS Security"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, Theme.MessageOptions) == DialogResult.Yes)
                TrustedControllerStore.ClearAll();
            return;
        }
        if (count == 0)
        {
            MessageBox.Show(L.T("No Controller is currently pinned (any valid Home RMS Controller can pair)."),
                L.T("Home RMS Security"), MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, Theme.MessageOptions);
            return;
        }
        if (MessageBox.Show(L.T("Remove {0} pinned Controller fingerprint(s)?\nYou will need to re-pair your Controller.", count),
                L.T("Home RMS Security"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, Theme.MessageOptions) == DialogResult.Yes)
        {
            TrustedControllerStore.ClearAll();
        }
    }

    internal static void ShowAbout(string? screenshotPath = null)
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var verStr = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

        using var dlg = new AuroraForm
        {
            Text = L.T("About Home RMS Agent"),
            ClientSize = new Size(560, 288),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            Icon = Theme.LoadAppIcon()
        };
        Theme.ApplyRtl(dlg);
        Theme.ApplyWindowChrome(dlg);
        dlg.Paint += (_, e) => Theme.PaintGlowLine(e.Graphics, 32, dlg.ClientSize.Width - 32, 120, 130);

        var logo = new LogoTile(Theme.LoadBrandBitmap()) { Location = new Point(32, 32) };
        var title = Theme.MakeLabel(L.T("Home RMS Endpoint Agent"), Theme.HeadingFont, Theme.Text);
        title.Location = new Point(102, 32);
        var version = new Chip
        {
            Text = L.T("Version: {0} (.NET 11.0 Self-Contained)", verStr),
            Font = Theme.MonoFont,
            ForeColor = Theme.Text2,
            GradientAccent = true,
            Location = new Point(104, 70),
        };
        version.FitToText();
        var repoLabel = Theme.SectionLabel(L.T("Project repository"));
        repoLabel.Location = new Point(32, 144);
        var link = new LinkLabel
        {
            Text = "https://github.com/dor2500/home-rms",
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.AccentHover,
            VisitedLinkColor = Theme.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
            BackColor = Color.Transparent,
            Font = Theme.MonoFont,
            Location = new Point(32, 166),
            AutoSize = true
        };
        link.LinkClicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(link.Text) { UseShellExecute = true }); } catch { }
        };

        var closeBtn = Theme.Make(L.T("Close"), ButtonKind.Primary, (_, _) => { }, 112);
        closeBtn.DialogResult = DialogResult.OK;
        closeBtn.Location = new Point(dlg.ClientSize.Width - 32 - 112, dlg.ClientSize.Height - 64);

        Theme.AddLayer(dlg, [logo, title, version, repoLabel, link, closeBtn]);
        dlg.AcceptButton = closeBtn;
        CaptureWhenShown(dlg, screenshotPath);
        dlg.ShowDialog();
    }

    /// <summary>UI preview only: opens the tray menu next to the screen centre, saves it as a PNG and closes it.</summary>
    internal void CaptureTrayMenu(string screenshotPath)
    {
        if (_tray.ContextMenuStrip is not { } menu) return;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        menu.Show(new Point(area.Left + area.Width / 2, area.Top + area.Height / 4));
        // highlight the first row so the hover style is visible in the capture
        if (menu.Items.Count > 0) menu.Items[0].Select();
        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
        menu.Refresh();
        Theme.CaptureBounds(menu, menu.Bounds, screenshotPath);
        menu.Close();
    }

    internal static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            return key?.GetValue("HomeRmsAgent") is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    internal static void SetStartupEnabled(bool enable)
    {
        try
        {
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return;
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                key.SetValue("HomeRmsAgent", $"\"{exe}\"");
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                key?.DeleteValue("HomeRmsAgent", throwOnMissingValue: false);
            }
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _updater.StatusChanged -= OnUpdaterStatus;
            _updater.UpdateAvailableNotification -= OnUpdateAvailable;
            _tray.Visible = false;
            _tray.Dispose();
            _banner.Dispose();
            _sessionPanel.Dispose();
            _form.Dispose();
        }
        base.Dispose(disposing);
    }
}
