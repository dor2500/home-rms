using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Shared.Security;
using Microsoft.Win32;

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
    private readonly MainForm _form;
    private readonly ViewingBanner _banner;
    private readonly SynchronizationContext _ui;
    private readonly Icon _idleIcon;
    private readonly Icon _activeIcon;
    private volatile bool _autoConsent;
    private readonly string? _screenshotPath;
    private readonly AgentUpdater _updater;
    private readonly ToolStripMenuItem _updateNowItem;

    public TrayApplicationContext(
        ConsentCoordinator consent,
        ActivityLog log,
        int port,
        AgentUpdater updater,
        bool autoConsent = false,
        string? screenshotPath = null,
        bool showWindowOnStartup = false)
    {
        _consent = consent;
        _autoConsent = autoConsent || IsAutoApproveEnabled();
        _screenshotPath = screenshotPath;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _idleIcon = Theme.CreateDot(Theme.Accent);
        _activeIcon = Theme.CreateDot(Theme.Danger);

        _updater = updater;
        _form = new MainForm(log, port, updater, _autoConsent);
        _form.RevokeRequested += () => _consent.RevokeAll();
        _form.ExitRequested += () => ExitThread();

        _banner = new ViewingBanner(onStop: () => _consent.RevokeAll());

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Home RMS", null, (_, _) => ShowMain());
        menu.Items.Add("Stop any active session", null, (_, _) => _consent.RevokeAll());
        menu.Items.Add(new ToolStripSeparator());
        var autoApproveItem = new ToolStripMenuItem("Auto-approve connections (no prompt)")
        {
            Checked = _autoConsent,
            CheckOnClick = true
        };
        autoApproveItem.CheckedChanged += (_, _) =>
        {
            _autoConsent = autoApproveItem.Checked;
            SetAutoApproveEnabled(_autoConsent);
            _form.SetAutoApproveChecked(_autoConsent);
        };
        _form.AutoApproveChanged += enabled =>
        {
            _autoConsent = enabled;
            SetAutoApproveEnabled(enabled);
            if (autoApproveItem.Checked != enabled) autoApproveItem.Checked = enabled;
        };
        menu.Items.Add(autoApproveItem);
        var startupItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = IsStartupEnabled(),
            CheckOnClick = true
        };
        startupItem.CheckedChanged += (_, _) => SetStartupEnabled(startupItem.Checked);
        menu.Items.Add(startupItem);
        menu.Items.Add("2FA Security Setup", null, (_, _) => Show2FaDialog());
        menu.Items.Add("Security: Reset Pinned Controllers", null, (_, _) => ResetPinning());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Check for updates…", null, (_, _) => { ShowMain(); _form.StartUpdateCheck(); });
        _updateNowItem = new ToolStripMenuItem("Update") { Visible = false, Font = new Font(menu.Font, FontStyle.Bold) };
        _updateNowItem.Click += (_, _) => { ShowMain(); _form.StartUpdate(); };
        menu.Items.Add(_updateNowItem);
        menu.Items.Add("About Home RMS Agent", null, (_, _) => ShowAbout());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit agent", null, (_, _) => ExitThread());
        Theme.StyleMenu(menu);

        _tray = new NotifyIcon
        {
            Icon = _idleIcon,
            Visible = true,
            Text = "Home RMS — idle",
            ContextMenuStrip = menu,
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

    // Raised on worker threads: marshal to the UI thread.
    private void OnUpdaterStatus(AgentUpdateStatus s) => _ui.Post(_ =>
    {
        var r = s.LastResult;
        var show = r is { UpdateAvailable: true } && s.State is not (AgentUpdateState.Downloading or AgentUpdateState.Applying);
        _updateNowItem.Text = $"Update to {r?.LatestTag}";
        _updateNowItem.Visible = show;
        _updateNowItem.Enabled = s.CanSelfUpdate;
    }, null);

    private void OnUpdateAvailable(UpdateCheckResult r) => _ui.Post(_ =>
        _tray.ShowBalloonTip(10_000, $"Home RMS Agent {r.LatestTag} available",
            $"You have {Shared.Updates.ReleaseVersion.Display(r.Current)}. Open Home RMS (or right-click the tray icon) to install the update.",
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

    public bool AskControlConsent(string operatorName, string action, CancellationToken ct)
    {
        // "Auto-approve" covers viewing/control of an already paired Controller only — never pairing.
        if (_autoConsent) return true;
        return ShowSerializedPrompt(() => ConsentPrompt.Show(operatorName, action, ct), ct);
    }

    public bool AskPairingConsent(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct) =>
        ShowSerializedPrompt(() => ConsentPrompt.ShowPairing(operatorName, fingerprint, remoteAddress, ct), ct);

    // One prompt at a time: concurrent requests queue (bounded) instead of stacking topmost dialogs.
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private static readonly TimeSpan PromptQueueTimeout = TimeSpan.FromSeconds(90);

    private bool ShowSerializedPrompt(Func<bool> show, CancellationToken ct)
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
            _ui.Send(_ => result = show(), null);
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
            _tray.Text = active ? $"Home RMS — {operatorName} is viewing" : "Home RMS — idle";
            _form.SetSession(active ? operatorName : null);
            if (active) _banner.ShowFor(operatorName ?? "operator");
            else _banner.Hide();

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

    internal static void Show2FaDialog()
    {
        var cfg = TwoFactorStore.LoadAgent();
        using var dlg = new Form
        {
            Text = "Home RMS Agent — 2FA Security",
            AutoScaleMode = AutoScaleMode.None,
            ClientSize = new Size(600, 360),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            BackColor = Theme.Bg,
            ForeColor = Theme.Text,
            Font = Theme.UiFont,
            Icon = Theme.LoadAppIcon()
        };
        Theme.ApplyWindowChrome(dlg);

        static Image LoadQr(string secret)
        {
            var uri = TotpHelper.BuildOtpAuthUri("HomeRMS-Agent", Environment.MachineName, secret);
            var png = TotpHelper.GenerateQrPng(uri, 5);
            using var ms = new MemoryStream(png);
            return Image.FromStream(ms);
        }

        var qrBox = new PictureBox
        {
            Image = LoadQr(cfg.TotpSecret),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            Padding = new Padding(6),
            Size = new Size(168, 168),
            Location = new Point(400, 72)
        };

        var heading = Theme.SectionLabel("Two-factor pairing");
        heading.Location = new Point(32, 28);
        var reqCheck = new LimeCheckBox
        {
            Text = "Require 2FA code for initial Controller pairing",
            Checked = cfg.RequireOnStartupOrPair,
            BackColor = Theme.Bg,
            Location = new Point(30, 50),
        };
        reqCheck.CheckedChanged += (_, _) =>
        {
            cfg = cfg with { RequireOnStartupOrPair = reqCheck.Checked };
            TwoFactorStore.SaveAgent(cfg);
        };

        var codeLabel = new Label
        {
            Text = TotpHelper.ComputeCode(cfg.TotpSecret),
            Font = new Font(Theme.MonoFont.FontFamily, 40f, FontStyle.Bold, GraphicsUnit.Pixel),
            ForeColor = Theme.Accent,
            Location = new Point(26, 90),
            AutoSize = true
        };
        var timerLabel = new Label
        {
            Text = $"Refreshes in {TotpHelper.SecondsRemaining()}s",
            ForeColor = Theme.Muted,
            Location = new Point(32, 146),
            AutoSize = true
        };

        var secLabel = new Label
        {
            Text = Theme.Spaced("Authenticator secret (Base32)"),
            Font = Theme.CaptionFont,
            ForeColor = Theme.Muted,
            Location = new Point(32, 186),
            AutoSize = true
        };
        var secBox = new TextBox
        {
            Text = cfg.TotpSecret,
            ReadOnly = true,
            BackColor = Theme.Field,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Location = new Point(32, 208),
            Width = 344,
            Font = Theme.MonoFont
        };

        var copyUriBtn = Theme.Make("Copy Authenticator URI", ButtonKind.Secondary, (_, _) =>
        {
            Clipboard.SetText(TotpHelper.BuildOtpAuthUri("HomeRMS-Agent", Environment.MachineName, cfg.TotpSecret));
        }, 196);
        copyUriBtn.Location = new Point(32, 250);

        var regenBtn = Theme.Make("Regenerate Secret", ButtonKind.DangerOutline, (_, _) =>
        {
            cfg = cfg with { TotpSecret = TotpHelper.GenerateSecretBase32() };
            TwoFactorStore.SaveAgent(cfg);
            secBox.Text = cfg.TotpSecret;
            codeLabel.Text = TotpHelper.ComputeCode(cfg.TotpSecret);
            qrBox.Image?.Dispose();
            qrBox.Image = LoadQr(cfg.TotpSecret);
        }, 160);
        regenBtn.Location = new Point(238, 250);

        var closeBtn = Theme.Make("Close", ButtonKind.Primary, (_, _) => dlg.Close(), 110);
        closeBtn.Location = new Point(458, 300);

        using var tick = new System.Windows.Forms.Timer { Interval = 1000 };
        tick.Tick += (_, _) =>
        {
            codeLabel.Text = TotpHelper.ComputeCode(cfg.TotpSecret);
            timerLabel.Text = $"Refreshes in {TotpHelper.SecondsRemaining()}s";
        };
        tick.Start();

        dlg.Controls.AddRange([heading, reqCheck, codeLabel, timerLabel, secLabel, secBox, qrBox, copyUriBtn, regenBtn, closeBtn]);
        dlg.ShowDialog();
    }

    private void ResetPinning()
    {
        // Any grant / open session belongs to a controller that may be about to lose its pin
        _consent.RevokeAll();
        var pins = TrustedControllerStore.Load();
        var count = pins.Count;
        if (pins.Any(p => p.Sha256 == TrustedControllerStore.UnreadableStoreMarker))
        {
            if (MessageBox.Show($"The pinned-Controller store is damaged ({TrustedControllerStore.LastLoadError}).\n" +
                                "Every Controller is refused until it is reset. Reset it now? You will need to re-pair your Controller.",
                    "Home RMS Security", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                TrustedControllerStore.ClearAll();
            return;
        }
        if (count == 0)
        {
            MessageBox.Show("No Controller is currently pinned (any valid Home RMS Controller can pair).",
                "Home RMS Security", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show($"Remove {count} pinned Controller fingerprint(s)?\nYou will need to re-pair your Controller.",
                "Home RMS Security", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
        {
            TrustedControllerStore.ClearAll();
        }
    }

    private static void ShowAbout()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var verStr = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

        using var dlg = new Form
        {
            Text = "About Home RMS Agent",
            AutoScaleMode = AutoScaleMode.None,
            ClientSize = new Size(460, 250),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            BackColor = Theme.Bg,
            ForeColor = Theme.Text,
            Font = Theme.UiFont,
            Icon = Theme.LoadAppIcon()
        };
        Theme.ApplyWindowChrome(dlg);

        var title = new Label
        {
            Text = "Home RMS Endpoint Agent",
            Font = Theme.HeadingFont,
            ForeColor = Theme.Text,
            Location = new Point(30, 28),
            AutoSize = true
        };
        var version = new Label
        {
            Text = $"Version: {verStr} (.NET 11.0 Self-Contained)",
            Font = Theme.MonoFont,
            ForeColor = Theme.Text2,
            Location = new Point(32, 68),
            AutoSize = true
        };
        var repoLabel = new Label
        {
            Text = Theme.Spaced("Project repository"),
            Font = Theme.CaptionFont,
            ForeColor = Theme.Muted,
            Location = new Point(32, 108),
            AutoSize = true
        };
        var link = new LinkLabel
        {
            Text = "https://github.com/dor2500/home-rms",
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.AccentHover,
            VisitedLinkColor = Theme.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
            Location = new Point(32, 130),
            AutoSize = true
        };
        link.LinkClicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(link.Text) { UseShellExecute = true }); } catch { }
        };

        var closeBtn = Theme.Make("Close", ButtonKind.Primary, (_, _) => { }, 104);
        closeBtn.DialogResult = DialogResult.OK;
        closeBtn.Location = new Point(326, 180);

        dlg.Controls.AddRange([title, version, repoLabel, link, closeBtn]);
        dlg.AcceptButton = closeBtn;
        dlg.ShowDialog();
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            return key?.GetValue("HomeRmsAgent") is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    private static void SetStartupEnabled(bool enable)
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
            _form.Dispose();
        }
        base.Dispose(disposing);
    }
}
