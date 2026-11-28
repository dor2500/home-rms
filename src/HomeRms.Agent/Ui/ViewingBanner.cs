using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// Always-on-top banner shown at the top of the screen whenever a remote operator
/// is viewing. It cannot be dismissed without stopping the session, so the person
/// at the machine is always aware they are being viewed.
/// </summary>
internal sealed class ViewingBanner : Form
{
    private readonly Label _label;
    private readonly PillButton _stop;
    private string? _operator;
    private readonly Action _onStop;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 650 };
    private bool _pulseOn = true;

    public ViewingBanner(Action onStop)
    {
        _onStop = onStop;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        // Solid safety red: the one place the UI deliberately breaks from the quiet obsidian palette
        BackColor = Theme.Danger;
        Width = 620;
        Height = 52;
        Theme.ApplyWindowChrome(this, Theme.Danger);

        _label = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = Theme.OnAccent,
            BackColor = Theme.Danger,
            Font = new Font(Theme.ButtonFont.FontFamily, 14.5f, FontStyle.Bold, GraphicsUnit.Pixel),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(94, 0, 0, 0),
            AutoEllipsis = true,
            UseMnemonic = false,
        };
        // Black "● LIVE" pill on the left; the dot pulses so the banner catches the eye
        _label.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var pill = new RectangleF(12, _label.Height / 2f - 14, 70, 28);
            using (var path = Theme.RoundRect(pill, 14))
            using (var fill = new SolidBrush(Theme.Bg))
                g.FillPath(fill, path);
            var cy = pill.Y + pill.Height / 2f;
            if (_pulseOn)
            {
                using var halo = new SolidBrush(Color.FromArgb(90, Theme.Danger));
                g.FillEllipse(halo, pill.X + 8, cy - 7, 14, 14);
            }
            using (var dot = new SolidBrush(Theme.Danger)) g.FillEllipse(dot, pill.X + 11, cy - 4, 8, 8);
            TextRenderer.DrawText(g, "LIVE", Theme.CaptionFont, new Rectangle((int)pill.X + 26, (int)pill.Y, 40, (int)pill.Height),
                Theme.Text, Theme.Bg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        };
        _pulse.Tick += (_, _) => { _pulseOn = !_pulseOn; _label.Invalidate(new Rectangle(12, 0, 72, _label.Height)); };

        var stop = _stop = Theme.Make(L.T("Stop"), ButtonKind.Inverse, (_, _) => _onStop(), 92);
        stop.Dock = DockStyle.Right;
        stop.Surround = Theme.Danger;
        var stopWrap = new Panel { Dock = DockStyle.Right, Width = 104, Padding = new Padding(0, 8, 10, 8), BackColor = Theme.Danger };
        stopWrap.Controls.Add(stop);

        Controls.Add(_label);
        Controls.Add(stopWrap);
    }

    public void ShowFor(string operatorName)
    {
        _operator = operatorName;
        Theme.ApplyRtl(this);
        _stop.Text = L.T("Stop");
        _label.Text = L.T("\"{0}\" is viewing this screen", operatorName);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 10);
        Show();
    }

    /// <summary>Re-applies the UI language (after the tray language switch).</summary>
    public void Relocalize()
    {
        if (Visible && _operator is not null) ShowFor(_operator);
        else { Theme.ApplyRtl(this); _stop.Text = L.T("Stop"); }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        _pulse.Enabled = Visible;
        base.OnVisibleChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _pulse.Dispose();
        base.Dispose(disposing);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }
}
