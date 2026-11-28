using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// Modal consent dialog shown in the user's session when an operator asks to view/control or pair.
/// Safe by default: Deny is the default (Enter / Esc) button, Allow only becomes clickable after a
/// short delay (a stray Enter or click while the topmost dialog grabs focus cannot accept), the
/// prompt auto-denies after <see cref="DefaultTimeout"/> with a visible countdown, and it closes as
/// denied when the requesting call is cancelled.
/// </summary>
internal static class ConsentPrompt
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>UI preview only (--ui-preview --screenshot-consent): save the next prompt as a PNG and deny it.</summary>
    internal static string? PreviewScreenshotPath;
    private static readonly TimeSpan AllowDelay = TimeSpan.FromMilliseconds(1500);

    public static bool Show(string operatorName, string action, CancellationToken ct = default, TimeSpan? timeout = null) =>
        ShowCore(operatorName, L.T("wants to {0} on this computer", L.T(action)), fingerprint: null, remote: null,
            L.T("Allow only if you expected this connection. A visible red banner will remain on your screen for the entire session, you can stop it at any time from the tray, and access expires automatically after one hour."),
            ct, timeout ?? DefaultTimeout);

    public static bool ShowPairing(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct = default, TimeSpan? timeout = null) =>
        ShowCore(operatorName, L.T("wants to PAIR with this computer"), fingerprint, remoteAddress,
            L.T("Pairing permanently trusts this Controller: it can then manage this PC (shell, files, installs, settings) without further prompts. Viewing or controlling the screen still asks you each time. Allow only if the fingerprint matches the one shown in YOUR Controller (Server & PKI)."),
            ct, timeout ?? DefaultTimeout);

    private static bool ShowCore(string operatorName, string actionLine, string? fingerprint, string? remote, string detailText,
        CancellationToken ct, TimeSpan timeout)
    {
        if (ct.IsCancellationRequested) return false;
        var pairing = fingerprint is not null;
        const int width = 600;

        using var form = new Form
        {
            AutoScaleMode = AutoScaleMode.None,
            Text = pairing ? L.T("Home RMS — Pairing Request") : L.T("Home RMS — Access Request"),
            Icon = Theme.LoadAppIcon(),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = true,
            TopMost = true,
            BackColor = Theme.Bg,
            ForeColor = Theme.Text,
            Font = Theme.UiFont,
            ClientSize = new Size(width, pairing ? 500 : 410),
        };
        Theme.ApplyRtl(form);
        // Lime window border so the request stands out from every other window on screen
        Theme.ApplyWindowChrome(form, Theme.Accent);
        form.Paint += (_, e) =>
        {
            using var bg = new SolidBrush(Theme.Bg);
            e.Graphics.FillRectangle(bg, form.ClientRectangle);
            using var bar = new SolidBrush(Theme.Accent);
            e.Graphics.FillRectangle(bar, 0, 0, form.ClientSize.Width, 4);
        };

        var badge = new Chip
        {
            Text = Theme.Spaced(pairing ? L.T("Pairing request") : L.T("Access request")),
            ForeColor = Theme.Accent,
            ChipFill = Theme.Mix(Theme.Bg, Theme.Accent, 22),
            ChipBorder = Theme.Mix(Theme.Bg, Theme.Accent, 90),
            DotColor = Theme.Accent,
            Location = new Point(32, 30),
        };
        badge.FitToText();

        var title = new Label
        {
            Text = pairing ? L.T("A new Controller wants to pair") : L.T("Someone wants to connect"),
            Font = Theme.HeadingFont,
            ForeColor = Theme.Text,
            BackColor = Theme.Bg,
            AutoSize = true,
            Location = new Point(30, 68),
        };

        // "Who is asking" card: initials avatar + operator name + requested action
        var whoCard = new RoundPanel
        {
            BackColor = Theme.Elevated,
            BorderColor = Theme.LineStrong,
            Radius = Theme.CardRadius,
            Location = new Point(32, 116),
            Size = new Size(536, 92),
        };
        var initials = Initials(operatorName);
        var avatar = new Panel { Location = new Point(20, 22), Size = new Size(48, 48), BackColor = Theme.Elevated };
        avatar.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Theme.Elevated)) g.FillRectangle(bg, avatar.ClientRectangle);
            using (var fill = new SolidBrush(Theme.Accent)) g.FillEllipse(fill, 0, 0, 47, 47);
            TextRenderer.DrawText(g, initials, Theme.ValueFont, new Rectangle(0, 0, 48, 48), Theme.OnAccent, Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        };
        var whoName = new Label
        {
            Text = operatorName,
            Font = Theme.HeadingFont,
            ForeColor = Theme.Text,
            BackColor = Theme.Elevated,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(84, 16),
            Size = new Size(432, 32),
            UseMnemonic = false,
        };
        var whoAction = new Label
        {
            Text = actionLine,
            Font = Theme.UiFont,
            ForeColor = pairing ? Theme.Warning : Theme.Text2,
            BackColor = Theme.Elevated,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(85, 50),
            Size = new Size(432, 24),
            UseMnemonic = false,
        };
        whoCard.Controls.AddRange(new Control[] { avatar, whoName, whoAction });

        var controls = new List<Control> { badge, title, whoCard };
        var y = 226;
        if (pairing)
        {
            var fpLabel = new Label
            {
                Text = L.T("From {0}  ·  certificate SHA-256 fingerprint", remote),
                ForeColor = Theme.Muted,
                BackColor = Theme.Bg,
                Location = new Point(32, y),
                Size = new Size(536, 20),
                UseMnemonic = false,
            };
            // Full fingerprint, read-only and selectable, split over two lines so nothing is cut off
            var fp = fingerprint!;
            var half = fp.Length / 2;
            var cut = fp.LastIndexOf(':', half) is var c and > 0 ? c + 1 : half;
            var fpBox = new TextBox
            {
                Text = fp[..cut] + Environment.NewLine + fp[cut..],
                Multiline = true,
                ReadOnly = true,
                TabStop = false,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Field,
                ForeColor = Theme.Text,
                Font = Theme.MonoFont,
                RightToLeft = RightToLeft.No, // hex fingerprint always reads left to right
                Location = new Point(44, y + 30),
                Size = new Size(512, 40),
            };
            var fpCard = new RoundPanel
            {
                BackColor = Theme.Field,
                BorderColor = Theme.Line,
                Radius = 10,
                Location = new Point(32, y + 22),
                Size = new Size(536, 56),
            };
            controls.Add(fpLabel);
            controls.Add(fpBox);   // added before the card so it paints on top
            controls.Add(fpCard);
            y += 92;
        }

        var detail = new Label
        {
            Text = detailText,
            ForeColor = Theme.Text2,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            Location = new Point(32, y),
            Size = new Size(536, 66),
        };
        controls.Add(detail);

        var countdown = new Label
        {
            ForeColor = Theme.Muted,
            BackColor = Theme.Bg,
            Font = Theme.MonoFont,
            Location = new Point(32, form.ClientSize.Height - 62),
            Size = new Size(230, 24),
        };
        controls.Add(countdown);

        var deny = Theme.Make(L.T("Deny"), ButtonKind.Secondary, (_, _) => form.DialogResult = DialogResult.Cancel, 140);
        var allow = Theme.Make(L.T("Allow"), ButtonKind.Primary, (_, _) => form.DialogResult = DialogResult.OK, 140);
        deny.Height = allow.Height = 44;
        deny.Location = new Point(270, form.ClientSize.Height - 76);
        allow.Location = new Point(428, form.ClientSize.Height - 76);
        allow.Enabled = false; // armed after AllowDelay
        controls.Add(deny);
        controls.Add(allow);

        form.Controls.AddRange(controls.ToArray());
        // Deny is the default for both Enter and Esc; Allow needs a deliberate click (or Tab + Space)
        form.AcceptButton = deny;
        form.CancelButton = deny;
        form.ActiveControl = deny;

        var deadline = DateTime.UtcNow + timeout;
        var shownAt = DateTime.UtcNow;
        void UpdateCountdown()
        {
            var left = Math.Max(0, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds));
            countdown.Text = L.T("Auto-deny in {0}s", left);
            if (!allow.Enabled && DateTime.UtcNow - shownAt >= AllowDelay) allow.Enabled = true;
            if (left == 0 && form.DialogResult == DialogResult.None) form.DialogResult = DialogResult.Cancel;
        }

        using var tick = new System.Windows.Forms.Timer { Interval = 250 };
        tick.Tick += (_, _) => UpdateCountdown();

        CancellationTokenRegistration reg = default;
        form.Shown += (_, _) =>
        {
            if (PreviewScreenshotPath is { } shotPath)
            {
                // --ui-preview only: capture the dialog as rendered, then close it as denied.
                PreviewScreenshotPath = null;
                var t = new System.Windows.Forms.Timer { Interval = 1700 };
                t.Tick += (_, _) => { t.Stop(); t.Dispose(); UpdateCountdown(); form.Refresh(); Theme.CaptureForm(form, shotPath); form.DialogResult = DialogResult.Cancel; };
                t.Start();
            }
            shownAt = DateTime.UtcNow;
            deadline = shownAt + timeout;
            UpdateCountdown();
            tick.Start();
            // The requesting RPC went away (controller cancelled / disconnected): close as denied
            reg = ct.Register(() =>
            {
                try { if (form.IsHandleCreated && !form.IsDisposed) form.BeginInvoke(() => form.DialogResult = DialogResult.Cancel); }
                catch (InvalidOperationException) { }
            });
        };
        UpdateCountdown();

        try
        {
            return form.ShowDialog() == DialogResult.OK && !ct.IsCancellationRequested;
        }
        finally
        {
            tick.Stop();
            reg.Dispose();
        }
    }

    private static string Initials(string name)
    {
        var parts = name.Split(new[] { ' ', '.', '_', '-', '@', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var letters = parts.Where(p => char.IsLetterOrDigit(p[0])).Take(2).Select(p => char.ToUpperInvariant(p[0])).ToArray();
        return letters.Length == 0 ? "?" : new string(letters);
    }
}
