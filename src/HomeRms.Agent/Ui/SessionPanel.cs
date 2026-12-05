using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using HomeRms.Agent.Core;
using HomeRms.Shared.Localization;

namespace HomeRms.Agent.Ui;

/// <summary>
/// Small floating, draggable session panel shown (together with the top banner) while someone is
/// connected: who it is, what they can do, how long the session has run, and a big Disconnect button.
/// It never takes focus away from the user's own work.
/// </summary>
internal sealed class SessionPanel : AuroraForm
{
    private readonly Action _onDisconnect;
    private readonly AvatarRing _avatar;
    private readonly Label _name;
    private readonly Label _elapsed;
    private readonly Chip[] _caps = new Chip[3];
    private readonly ClearPanel _capsRow;
    private readonly PillButton _disconnect;
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private DateTime _since = DateTime.UtcNow;
    private string? _operator;
    private bool _placed;

    public SessionPanel(Action onDisconnect)
    {
        _onDisconnect = onDisconnect;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        ClientSize = new Size(340, 232);
        Theme.ApplyWindowChrome(this, Theme.Danger);

        _avatar = new AvatarRing { Location = new Point(20, 52), Size = new Size(48, 48), Font = Theme.ValueFont };
        _name = Theme.MakeLabel("", Theme.ValueFont, Theme.Text, autoSize: false);
        _name.AutoEllipsis = true;
        _name.Location = new Point(80, 54);
        _name.Size = new Size(240, 26);
        var connected = Theme.MakeLabel(L.T("Connected"), Theme.SmallFont, Theme.Text2);
        connected.Location = new Point(81, 80);
        _elapsed = Theme.MakeLabel("00:00", Theme.MonoFont, Theme.Text);
        _elapsed.RightToLeft = RightToLeft.No;
        _elapsed.Location = new Point(84, 17);

        _capsRow = new ClearPanel { Location = new Point(20, 116), Size = new Size(300, 28) };
        for (var i = 0; i < _caps.Length; i++)
        {
            _caps[i] = new Chip { Height = 26, ForeColor = Theme.Text2 };
            _capsRow.Controls.Add(_caps[i]);
        }

        _disconnect = Theme.Make(L.T("Disconnect"), ButtonKind.Danger, (_, _) => _onDisconnect(), 300);
        _disconnect.Location = new Point(20, 164);
        _disconnect.Height = 48;
        _disconnect.Font = Theme.BannerFont;

        Theme.AddLayer(this, [_avatar, _name, connected, _elapsed, _capsRow, _disconnect]);

        // Drag anywhere (except the button) to move the panel
        foreach (var c in new Control[] { this, _avatar, _name, connected, _elapsed, _capsRow, Controls[0] })
            c.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BeginDrag(); };

        _clock.Tick += (_, _) => UpdateClock();
        AgentPreferences.Changed += OnPreferencesChanged;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // rose strip along the top + "● LIVE" pill: the panel reads as part of the session warning
        using (var strip = new LinearGradientBrush(new Rectangle(0, 0, Width, 4), Theme.Danger, Theme.DangerDeep, 0f))
            g.FillRectangle(strip, 0, 0, Width, 4);
        var rtl = RightToLeft == RightToLeft.Yes; // the content layer repaints this surface unmirrored
        var pill = new RectangleF(rtl ? Width - 76 : 16, 14, 60, 24);
        using (var path = Theme.RoundRect(pill, 12))
        using (var fill = new SolidBrush(Color.FromArgb(60, Theme.Danger)))
        {
            g.FillPath(fill, path);
            using var pen = new Pen(Color.FromArgb(150, Theme.Danger));
            g.DrawPath(pen, path);
        }
        using (var dot = new SolidBrush(Theme.Danger)) g.FillEllipse(dot, pill.X + 10, pill.Y + 8, 8, 8);
        TextRenderer.DrawText(g, "LIVE", Theme.CaptionFont, new Rectangle((int)pill.X + 24, (int)pill.Y, 34, (int)pill.Height),
            Theme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        // "drag me" grip
        using var grip = new SolidBrush(Theme.LineStrong);
        for (var i = 0; i < 3; i++) g.FillEllipse(grip, (rtl ? 16 : Width - 30) + i * 6, 24, 3, 3);
    }

    public void ShowFor(string operatorName)
    {
        if (_operator != operatorName || !Visible) _since = DateTime.UtcNow;
        _operator = operatorName;
        Theme.ApplyRtl(this);
        _avatar.Text = Theme.Initials(operatorName);
        _name.Text = operatorName;
        _disconnect.Text = L.T("Disconnect");
        RenderCaps();
        UpdateClock();
        if (!_placed)
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Location = new Point(area.Right - Width - 24, area.Bottom - Height - 24);
            _placed = true;
        }
        Show();
        _clock.Start();
    }

    public new void Hide()
    {
        _clock.Stop();
        base.Hide();
    }

    private void RenderCaps()
    {
        var control = AgentPreferences.RemoteControlAllowed;
        (string Text, Color Color)[] caps =
        [
            (L.T("Screen"), Theme.Accent),
            (control ? L.T("Mouse & keyboard") : L.T("View only"), control ? Theme.Accent : Theme.Warning),
            (L.T("Clipboard"), Theme.Accent),
        ];
        var x = 0;
        for (var i = 0; i < _caps.Length; i++)
        {
            _caps[i].Text = caps[i].Text;
            _caps[i].DotColor = caps[i].Color;
            _caps[i].ChipFill = Color.FromArgb(28, caps[i].Color);
            _caps[i].ChipBorder = Color.FromArgb(90, caps[i].Color);
            _caps[i].FitToText();
            _caps[i].Location = new Point(x, 0);
            x += _caps[i].Width + 6;
            _caps[i].Invalidate();
        }
        if (Theme.DrawRtl(_capsRow))
            foreach (var c in _caps) c.Left = _capsRow.Width - c.Left - c.Width;
    }

    private void UpdateClock()
    {
        var t = DateTime.UtcNow - _since;
        _elapsed.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private void OnPreferencesChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(OnPreferencesChanged); return; }
        RenderCaps();
    }

    private void BeginDrag()
    {
        ReleaseCapture();
        SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */, 0);
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clock.Dispose();
            AgentPreferences.Changed -= OnPreferencesChanged;
        }
        base.Dispose(disposing);
    }
}
