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
    private readonly PillButton _stop;
    private string? _operator;
    private string _message = "";
    private readonly Action _onStop;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 650 };
    private bool _pulseOn = true;
    private const int PillLeft = 14, PillWidth = 76;

    public ViewingBanner(Action onStop)
    {
        _onStop = onStop;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        // Solid safety rose: the one place the UI deliberately breaks from the calm navy palette
        BackColor = Theme.Danger;
        Width = 680;
        Height = 58;
        Theme.ApplyWindowChrome(this, Theme.DangerDeep);

        _pulse.Tick += (_, _) => { _pulseOn = !_pulseOn; Invalidate(new Rectangle(PillLeft, 0, PillWidth + 2, Height)); };

        var stop = _stop = Theme.Make(L.T("Stop"), ButtonKind.Inverse, (_, _) => _onStop(), 96);
        stop.Dock = DockStyle.Right;
        stop.Height = 40;
        var stopWrap = new ClearPanel { Dock = DockStyle.Right, Width = 112, Padding = new Padding(0, 9, 12, 9) };
        stopWrap.Controls.Add(stop);
        Controls.Add(stopWrap);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        var r = ClientRectangle;
        using (var fill = new LinearGradientBrush(r, Theme.Danger, Theme.DangerDeep, 0f)) g.FillRectangle(fill, r);
        // glassy top sheen + darker bottom edge so the bar reads as a raised strip on any wallpaper
        using (var sheen = new LinearGradientBrush(new Rectangle(0, 0, r.Width, r.Height / 2 + 1), Color.FromArgb(56, Color.White), Color.FromArgb(0, Color.White), 90f))
            g.FillRectangle(sheen, 0, 0, r.Width, r.Height / 2);
        using (var edge = new Pen(Color.FromArgb(90, 0x4C, 0x05, 0x19))) g.DrawLine(edge, 0, r.Height - 1, r.Width, r.Height - 1);
        using (var top = new Pen(Color.FromArgb(120, Color.White))) g.DrawLine(top, 0, 0, r.Width, 0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Navy "● LIVE" pill; the dot pulses so the banner catches the eye
        var pill = new RectangleF(PillLeft, Height / 2f - 15, PillWidth, 30);
        using (var path = Theme.RoundRect(pill, 15))
        using (var fill = new SolidBrush(Theme.Bg))
            g.FillPath(fill, path);
        var cy = pill.Y + pill.Height / 2f;
        if (_pulseOn)
        {
            using var halo = new SolidBrush(Color.FromArgb(110, Theme.Danger));
            g.FillEllipse(halo, pill.X + 9, cy - 8, 16, 16);
        }
        using (var dot = new SolidBrush(Theme.Danger)) g.FillEllipse(dot, pill.X + 12.5f, cy - 4.5f, 9, 9);
        TextRenderer.DrawText(g, "LIVE", Theme.CaptionFont, new Rectangle((int)pill.X + 30, (int)pill.Y, 42, (int)pill.Height),
            Theme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        var textLeft = PillLeft + PillWidth + 16;
        var textRect = new Rectangle(textLeft, 0, Width - textLeft - 120, Height);
        var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        if (RightToLeft == RightToLeft.Yes) flags |= TextFormatFlags.RightToLeft;
        TextRenderer.DrawText(g, _message, Theme.BannerFont, textRect, Theme.OnAccent, flags);
    }

    public void ShowFor(string operatorName)
    {
        _operator = operatorName;
        Theme.ApplyRtl(this);
        _stop.Text = L.T("Stop");
        _message = L.T("\"{0}\" is viewing this screen", operatorName);
        Invalidate();
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 12);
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
