using System.Drawing;
using System.Windows.Forms;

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
    private static readonly TimeSpan AllowDelay = TimeSpan.FromMilliseconds(1500);

    public static bool Show(string operatorName, string action, CancellationToken ct = default, TimeSpan? timeout = null) =>
        ShowCore(operatorName, $"\"{operatorName}\" wants to {action} on this computer.", fingerprint: null, remote: null,
            "Allow only if you expected this connection. A visible red banner will remain on your screen " +
            "for the entire session, you can stop it at any time from the tray, and access expires " +
            "automatically after one hour.",
            ct, timeout ?? DefaultTimeout);

    public static bool ShowPairing(string operatorName, string fingerprint, string remoteAddress, CancellationToken ct = default, TimeSpan? timeout = null) =>
        ShowCore(operatorName, $"\"{operatorName}\" wants to PAIR with this computer.", fingerprint, remoteAddress,
            "Pairing permanently trusts this Controller: it can then manage this PC (shell, files, installs, " +
            "settings) without further prompts. Viewing or controlling the screen still asks you each time. " +
            "Allow only if the fingerprint matches the one shown in YOUR Controller (Server & PKI).",
            ct, timeout ?? DefaultTimeout);

    private static bool ShowCore(string operatorName, string headline, string? fingerprint, string? remote, string detailText,
        CancellationToken ct, TimeSpan timeout)
    {
        if (ct.IsCancellationRequested) return false;
        var pairing = fingerprint is not null;

        using var form = new Form
        {
            AutoScaleMode = AutoScaleMode.None,
            Text = pairing ? "Home RMS — Pairing Request" : "Home RMS — Access Request",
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
            ClientSize = new Size(560, pairing ? 410 : 320),
        };
        Theme.ApplyWindowChrome(form);
        form.Paint += (_, e) => Theme.PaintBackdrop(e.Graphics, form.ClientRectangle);

        var badge = new Label
        {
            Text = pairing ? "PAIRING REQUEST" : "ACCESS REQUEST",
            Font = Theme.CaptionFont,
            ForeColor = Theme.AccentLight,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(32, 26),
        };

        var title = new Label
        {
            Text = pairing ? "New Controller pairing" : "Remote access request",
            Font = Theme.TitleFont,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(30, 46),
        };

        var who = new Label
        {
            Text = headline,
            Font = Theme.ValueFont,
            ForeColor = Theme.AccentLight,
            BackColor = Color.Transparent,
            Location = new Point(32, 92),
            Size = new Size(500, 46),
            AutoEllipsis = true,
        };

        var y = 140;
        var controls = new List<Control> { badge, title, who };
        if (pairing)
        {
            var fpLabel = new Label
            {
                Text = $"From {remote}. Certificate SHA-256 fingerprint:",
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Location = new Point(32, y),
                Size = new Size(500, 20),
            };
            // Full fingerprint, read-only and selectable, in two lines so nothing is cut off
            var fp = fingerprint!;
            var half = fp.Length / 2;
            var cut = fp.LastIndexOf(':', half) is var c and > 0 ? c + 1 : half;
            var fpBox = new TextBox
            {
                Text = fp[..cut] + Environment.NewLine + fp[cut..],
                Multiline = true,
                ReadOnly = true,
                TabStop = false,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Theme.Field,
                ForeColor = Theme.Text,
                Font = Theme.MonoFont,
                Location = new Point(32, y + 22),
                Size = new Size(500, 44),
            };
            controls.Add(fpLabel);
            controls.Add(fpBox);
            y += 76;
        }

        var detail = new Label
        {
            Text = detailText,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.UiFont,
            Location = new Point(32, y),
            Size = new Size(500, 80),
        };
        controls.Add(detail);

        var countdown = new Label
        {
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Location = new Point(32, form.ClientSize.Height - 60),
            Size = new Size(240, 24),
        };
        controls.Add(countdown);

        var deny = Theme.Flat("Deny", Theme.Card, Theme.Text, (_, _) => form.DialogResult = DialogResult.Cancel, 125);
        var allow = Theme.Flat("Allow", Theme.Accent, Color.White, (_, _) => form.DialogResult = DialogResult.OK, 125);
        deny.Location = new Point(288, form.ClientSize.Height - 68);
        allow.Location = new Point(420, form.ClientSize.Height - 68);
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
            countdown.Text = $"Automatically denied in {left} s";
            if (!allow.Enabled && DateTime.UtcNow - shownAt >= AllowDelay) allow.Enabled = true;
            if (left == 0 && form.DialogResult == DialogResult.None) form.DialogResult = DialogResult.Cancel;
        }

        using var tick = new System.Windows.Forms.Timer { Interval = 250 };
        tick.Tick += (_, _) => UpdateCountdown();

        CancellationTokenRegistration reg = default;
        form.Shown += (_, _) =>
        {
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
