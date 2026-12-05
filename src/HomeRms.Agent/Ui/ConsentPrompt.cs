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
    /// <summary>UI preview only: capture after this delay instead of after the Allow button has armed.</summary>
    internal static TimeSpan? PreviewCaptureDelay;
    private static readonly TimeSpan AllowDelay = TimeSpan.FromMilliseconds(1500);

    public static bool Show(string operatorName, string action, CancellationToken ct = default, TimeSpan? timeout = null) =>
        Show(new Core.ConsentRequest(operatorName, action), ct, timeout);

    /// <summary>The incoming-connection dialog: who, from where, and what an Allow lets them do.</summary>
    public static bool Show(Core.ConsentRequest request, CancellationToken ct = default, TimeSpan? timeout = null) =>
        ShowCore(request.OperatorName, L.T("wants to {0} on this computer", L.T(request.Action)), fingerprint: null, remote: request.RemoteAddress,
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
        const int width = 600, pad = 32, inner = width - 2 * pad;

        using var form = new AuroraForm
        {
            Text = pairing ? L.T("Home RMS — Pairing Request") : L.T("Home RMS — Access Request"),
            Icon = Theme.LoadAppIcon(),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = true,
            TopMost = true,
            ClientSize = new Size(width, pairing ? 560 : remote is null ? 584 : 600),
        };
        Theme.ApplyRtl(form);
        // Teal window frame so the request stands out from every other window on screen
        Theme.ApplyWindowChrome(form, Theme.Accent);

        // ---- gradient top bar + footer divider ----
        var footerTop = form.ClientSize.Height - 100;
        form.Paint += (_, e) =>
        {
            var g = e.Graphics;
            using (var bar = Theme.AccentBrush(new RectangleF(0, 0, form.ClientSize.Width, 6))) g.FillRectangle(bar, 0, 0, form.ClientSize.Width, 6);
            // soft glow under the bar
            using (var glow = new LinearGradientBrush(new Rectangle(0, 6, form.ClientSize.Width, 40), Color.FromArgb(40, Theme.Accent), Color.FromArgb(0, Theme.Accent), 90f))
                g.FillRectangle(glow, 0, 6, form.ClientSize.Width, 40);
            using var line = new Pen(Theme.Line);
            g.DrawLine(line, pad, footerTop, form.ClientSize.Width - pad, footerTop);
        };

        var badge = new Chip
        {
            Text = Theme.Spaced(pairing ? L.T("Pairing request") : L.T("Access request")),
            ForeColor = pairing ? Theme.Warning : Theme.Accent,
            ChipFill = Color.FromArgb(40, pairing ? Theme.Warning : Theme.Accent),
            ChipBorder = Color.FromArgb(120, pairing ? Theme.Warning : Theme.Accent),
            DotColor = pairing ? Theme.Warning : null,
            GradientAccent = !pairing,
            Location = new Point(pad, 32),
        };
        badge.FitToText();

        var title = Theme.MakeLabel(pairing ? L.T("A new Controller wants to pair") : L.T("Someone wants to connect"), Theme.HeadingFont, Theme.Text);
        title.Location = new Point(pad - 2, 70);

        // "Who is asking" glass card: gradient-ring avatar + operator name + requested action
        var whoCard = new RoundPanel
        {
            Fill = Theme.GlassRaised,
            BorderColor = Theme.LineStrong,
            Radius = Theme.CardRadius,
            Location = new Point(pad, 120),
            Size = new Size(inner, pairing || remote is null ? 104 : 120),
        };
        var avatar = new AvatarRing { Text = Theme.Initials(operatorName), Location = new Point(20, 20), Size = new Size(64, 64) };
        var whoName = Theme.MakeLabel(operatorName, Theme.SubheadFont, Theme.Text, autoSize: false);
        whoName.AutoEllipsis = true;
        whoName.Location = new Point(100, 24);
        whoName.Size = new Size(inner - 124, 30);
        var whoAction = Theme.MakeLabel(actionLine, Theme.UiFont, pairing ? Theme.Warning : Theme.Text2, autoSize: false);
        whoAction.AutoEllipsis = true;
        whoAction.Location = new Point(101, 58);
        whoAction.Size = new Size(inner - 124, 24);
        whoCard.Controls.AddRange(new Control[] { avatar, whoName, whoAction });
        if (!pairing && remote is not null)
        {
            var from = Theme.MakeLabel(L.T("From {0}", remote), Theme.MonoFont, Theme.Muted, autoSize: false);
            from.AutoEllipsis = true;
            from.Location = new Point(101, 84);
            from.Size = new Size(inner - 124, 20);
            whoCard.Controls.Add(from);
            avatar.Top = 28;
        }
        Theme.MirrorChildren(whoCard);

        var controls = new List<Control> { badge, title, whoCard };
        var y = whoCard.Bottom + 16;
        if (!pairing)
        {
            // What an Allow grants, spelled out (the grant covers all of it for up to one hour)
            var capsCaption = Theme.SectionLabel(L.T("They will be able to"));
            capsCaption.Location = new Point(pad, y);
            controls.Add(capsCaption);
            var control = Core.AgentPreferences.RemoteControlAllowed;
            (string Text, bool On)[] caps =
            [
                (L.T("See your screen"), true),
                (control ? L.T("Use your mouse and keyboard") : L.T("Not use your mouse and keyboard (remote control is off)"), control),
                (L.T("Copy and paste text (clipboard)"), true),
            ];
            var cy = y + 24;
            foreach (var (text, on) in caps)
            {
                var mark = new GlyphBadge { Tint = on ? Theme.Accent : Theme.Warning, Glyph = on ? "✓" : "–", Size = new Size(22, 22), Location = new Point(pad, cy), Font = Theme.SmallFont };
                var label = Theme.MakeLabel(text, Theme.UiFont, on ? Theme.Text : Theme.Text2);
                label.Location = new Point(pad + 32, cy + 2);
                controls.Add(mark);
                controls.Add(label);
                cy += 30;
            }
            y = cy + 10;
        }
        if (pairing)
        {
            var fpLabel = Theme.MakeLabel(L.T("From {0}  ·  certificate SHA-256 fingerprint", remote), Theme.SmallFont, Theme.Muted, autoSize: false);
            fpLabel.Location = new Point(pad, y);
            fpLabel.Size = new Size(inner, 20);
            // Full fingerprint, read-only and selectable, split over two lines so nothing is cut off
            var fp = fingerprint!;
            var half = fp.Length / 2;
            var cut = fp.LastIndexOf(':', half) is var c and > 0 ? c + 1 : half;
            var fpCard = new RoundPanel
            {
                Fill = Theme.Field,
                BorderColor = Theme.Line,
                Radius = Theme.PanelRadius,
                TopHighlight = false,
                Padding = new Padding(16, 10, 12, 8),
                Location = new Point(pad, y + 24),
                Size = new Size(inner, 60),
            };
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
                Dock = DockStyle.Fill,
            };
            fpCard.Controls.Add(fpBox);
            controls.Add(fpLabel);
            controls.Add(fpCard);
            y += 100;
        }

        // Risk callout: tinted glass with an icon, so what "Allow" means is impossible to miss
        var risk = pairing ? Theme.Warning : Theme.Info;
        var callout = new RoundPanel
        {
            Fill = Color.FromArgb(30, risk),
            BorderColor = Color.FromArgb(90, risk),
            Radius = Theme.PanelRadius,
            TopHighlight = false,
            Location = new Point(pad, y),
            Size = new Size(inner, pairing ? 112 : 92),
        };
        var glyph = new GlyphBadge { Tint = risk, Glyph = pairing ? "!" : "i", Location = new Point(16, 16) };
        var detail = new WrapLabel { Text = detailText, Font = Theme.UiFont, ForeColor = Theme.Text };
        detail.Location = new Point(60, 14);
        detail.Size = new Size(inner - 76, callout.Height - 24);
        callout.Controls.Add(glyph);
        callout.Controls.Add(detail);
        Theme.MirrorChildren(callout);
        controls.Add(callout);

        // ---- footer: draining countdown + Deny / Allow ----
        var countdown = Theme.MakeLabel("", Theme.MonoFont, Theme.Text2, autoSize: false);
        countdown.Location = new Point(pad, footerTop + 26);
        countdown.Size = new Size(240, 20);
        var drain = new ThinProgressBar { Location = new Point(pad, footerTop + 54), Size = new Size(180, 6), Value = 100 };
        controls.Add(countdown);
        controls.Add(drain);

        var deny = Theme.Make(L.T("Deny"), ButtonKind.Secondary, (_, _) => form.DialogResult = DialogResult.Cancel, 136);
        var allow = Theme.Make(L.T("Allow"), ButtonKind.Primary, (_, _) => form.DialogResult = DialogResult.OK, 136);
        deny.Height = allow.Height = 48;
        allow.Location = new Point(width - pad - allow.Width, footerTop + 26);
        deny.Location = new Point(allow.Left - 12 - deny.Width, footerTop + 26);
        allow.Enabled = false; // armed after AllowDelay
        controls.Add(deny);
        controls.Add(allow);

        // One full-size transparent layer holds everything: in Hebrew the form is mirrored, and a layer at
        // (0, 0) keeps the see-through glass aligned with the aurora behind it.
        var content = new ClearPanel { Dock = DockStyle.Fill };
        content.Controls.AddRange(controls.ToArray());
        form.Controls.Add(content);
        Theme.MirrorChildren(content);
        // Deny is the default for both Enter and Esc; Allow needs a deliberate click (or Tab + Space)
        form.AcceptButton = deny;
        form.CancelButton = deny;
        form.ActiveControl = deny;

        var deadline = DateTime.UtcNow + timeout;
        var shownAt = DateTime.UtcNow;
        void UpdateCountdown()
        {
            var remaining = deadline - DateTime.UtcNow;
            var left = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
            countdown.Text = L.T("Auto-deny in {0}s", left);
            drain.Value = (int)Math.Round(100 * Math.Clamp(remaining.TotalMilliseconds / timeout.TotalMilliseconds, 0, 1));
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
                var delay = PreviewCaptureDelay ?? TimeSpan.FromMilliseconds(1700);
                PreviewCaptureDelay = null;
                var t = new System.Windows.Forms.Timer { Interval = (int)Math.Max(1, delay.TotalMilliseconds) };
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
}
