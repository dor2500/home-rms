using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace HomeRms.Agent.Ui;

/// <summary>Modal consent dialog shown in the user's session when an operator asks to view/control.</summary>
internal static class ConsentPrompt
{
    public static bool Show(string operatorName, string action)
    {
        using var form = new Form
        {
            AutoScaleMode = AutoScaleMode.None,
            Text = "Home RMS — Access Request",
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
            ClientSize = new Size(600, 384),
        };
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
            Text = Theme.Spaced("Access request"),
            ForeColor = Theme.Accent,
            ChipFill = Theme.Mix(Theme.Bg, Theme.Accent, 22),
            ChipBorder = Theme.Mix(Theme.Bg, Theme.Accent, 90),
            DotColor = Theme.Accent,
            Location = new Point(32, 30),
        };
        badge.FitToText();

        var title = new Label
        {
            Text = "Someone wants to connect",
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
            Text = $"wants to {action} on this computer",
            Font = Theme.UiFont,
            ForeColor = Theme.Text2,
            BackColor = Theme.Elevated,
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(85, 50),
            Size = new Size(432, 24),
            UseMnemonic = false,
        };
        whoCard.Controls.AddRange(new Control[] { avatar, whoName, whoAction });

        var detail = new Label
        {
            Text = "Allow only if you expected this connection. A visible red banner will remain on your screen " +
                   "for the entire session, you can stop it at any time from the tray, and access expires " +
                   "automatically after one hour.",
            ForeColor = Theme.Text2,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            Location = new Point(32, 226),
            Size = new Size(536, 66),
        };

        var deny = Theme.Make("Deny", ButtonKind.Secondary, (_, _) => form.DialogResult = DialogResult.Cancel, 140);
        var allow = Theme.Make("Allow", ButtonKind.Primary, (_, _) => form.DialogResult = DialogResult.OK, 140);
        deny.Height = allow.Height = 44;
        deny.Location = new Point(270, 308);
        allow.Location = new Point(428, 308);

        form.Controls.AddRange(new Control[] { badge, title, whoCard, detail, deny, allow });
        form.AcceptButton = allow;
        form.CancelButton = deny;

        return form.ShowDialog() == DialogResult.OK;
    }

    private static string Initials(string name)
    {
        var parts = name.Split(new[] { ' ', '.', '_', '-', '@', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var letters = parts.Where(p => char.IsLetterOrDigit(p[0])).Take(2).Select(p => char.ToUpperInvariant(p[0])).ToArray();
        return letters.Length == 0 ? "?" : new string(letters);
    }
}
