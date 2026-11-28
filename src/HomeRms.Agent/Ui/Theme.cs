using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace HomeRms.Agent.Ui;

/// <summary>Visual style of an owner-drawn <see cref="PillButton"/>.</summary>
internal enum ButtonKind
{
    /// <summary>Lime fill, black text: the one main action on a surface.</summary>
    Primary,
    /// <summary>Transparent with a quiet border.</summary>
    Secondary,
    /// <summary>Solid red: destructive / stop actions.</summary>
    Danger,
    /// <summary>Red text and border on a faint red tint: destructive but not the main action.</summary>
    DangerOutline,
    /// <summary>Near-black fill, light text (used on top of the red viewing banner).</summary>
    Inverse,
    /// <summary>Segmented-control item; lime when <see cref="PillButton.Selected"/>.</summary>
    Segment,
}

/// <summary>
/// "Obsidian &amp; Lime" — the single source of truth for the agent's visual theme: warm near-black
/// surfaces, one electric lime accent, large radii and quiet 1px borders. All sizes are in pixels so
/// layout stays 1:1 on any monitor DPI.
/// </summary>
internal static class Theme
{
    // ===== Surfaces =====
    public static readonly Color Bg = Hex(0x0F0F0D);        // canvas
    public static readonly Color Surface = Hex(0x161614);   // cards
    public static readonly Color Card = Surface;
    public static readonly Color Elevated = Hex(0x1C1C19);  // raised cards / popups
    public static readonly Color Hover = Hex(0x23231F);
    public static readonly Color Field = Hex(0x121210);     // inputs, logs
    public static readonly Color Line = Hex(0x2A2A25);
    public static readonly Color LineStrong = Hex(0x3A3A33);

    // ===== Text =====
    public static readonly Color Text = Hex(0xF2F1EA);
    public static readonly Color Text2 = Hex(0xB9B7AC);
    public static readonly Color Muted = Hex(0x85837A);

    // ===== Accent & semantic =====
    public static readonly Color Accent = Hex(0xC6F432);
    public static readonly Color AccentHover = Hex(0xD3FA55);
    /// <summary>Kept for older call sites: the lime accent (there is no second accent colour any more).</summary>
    public static readonly Color AccentLight = Accent;
    public static readonly Color Accent2 = Accent;
    /// <summary>Text drawn on a lime fill.</summary>
    public static readonly Color OnAccent = Hex(0x0F0F0D);
    public static readonly Color Ok = Hex(0x4ADE80);
    public static readonly Color Warning = Hex(0xFBBF24);
    public static readonly Color Danger = Hex(0xFF5A5F);
    public static readonly Color Info = Hex(0x38BDF8);

    // ===== Type =====
    private static readonly string DisplayFamily = Pick("Segoe UI Variable Display Semib", "Segoe UI Semibold", "Segoe UI");
    private static readonly string TextFamily = Pick("Segoe UI Variable Text", "Segoe UI");
    private static readonly string TextStrongFamily = Pick("Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");
    private static readonly string MonoFamily = Pick("Cascadia Mono", "Consolas", "Courier New");

    public static readonly Font UiFont = new(TextFamily, 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font SmallFont = new(TextFamily, 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font ButtonFont = new(TextStrongFamily, 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font CaptionFont = new(TextStrongFamily, 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font TitleFont = new(DisplayFamily, 28f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font HeadingFont = new(DisplayFamily, 22f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font ValueFont = new(DisplayFamily, 18f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font MonoFont = new(MonoFamily, 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
    public static readonly Font MonoValueFont = new(MonoFamily, 17f, FontStyle.Regular, GraphicsUnit.Pixel);

    public const int CardRadius = 16;
    public const int ButtonRadius = 10;

    private static Color Hex(int rgb) => Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);

    private static string Pick(params string[] families)
    {
        try
        {
            using var installed = new InstalledFontCollection();
            var names = new HashSet<string>(installed.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var f in families)
                if (names.Contains(f)) return f;
        }
        catch { }
        return families[^1];
    }

    /// <summary>Small uppercase, letter-spaced section label text ("L I V E  L O G" style, using hair spaces).</summary>
    /// Hebrew has no letter case and must not be letter-spaced (it breaks the word shapes), so it is returned as is.
    public static string Spaced(string caption) =>
        caption.Any(c => c is >= '\u0590' and <= '\u05FF') ? caption :
        string.Join("  ", caption.ToUpperInvariant().Split(' ').Select(w => string.Join(" ", w.ToCharArray())));

    /// <summary>
    /// Right-to-left layout for Hebrew: RightToLeft on the control (inherited by its children) and, for a
    /// form, RightToLeftLayout so docking, positions and painting are mirrored. No-op in English.
    /// </summary>
    public static void ApplyRtl(Control c)
    {
        var rtl = HomeRms.Shared.Localization.L.IsRightToLeft;
        c.RightToLeft = rtl ? RightToLeft.Yes : RightToLeft.No;
        if (c is Form f) f.RightToLeftLayout = rtl;
    }

    /// <summary>
    /// RightToLeftLayout only mirrors a form's direct children, so panels that place their children by
    /// coordinates (header, cards) are mirrored here: after every layout pass each undocked child is moved
    /// to <c>width - left - childWidth</c>. Positions computed by layout code are taken as the LTR source;
    /// positions this mirror set last are mapped back first, so repeated passes never flip-flop.
    /// Docked children swap Left/Right once. No-op in English.
    /// </summary>
    public static void MirrorChildren(Control container)
    {
        if (!HomeRms.Shared.Localization.L.IsRightToLeft) return;
        foreach (Control c in container.Controls)
            c.Dock = c.Dock switch { DockStyle.Left => DockStyle.Right, DockStyle.Right => DockStyle.Left, var d => d };
        var ltr = new Dictionary<Control, (int Ltr, int Set)>();
        var busy = false;
        void Apply()
        {
            if (busy) return;
            busy = true;
            try
            {
                var w = container.ClientSize.Width;
                foreach (Control c in container.Controls)
                {
                    if (c.Dock != DockStyle.None) continue;
                    var source = ltr.TryGetValue(c, out var prev) && prev.Set == c.Left ? prev.Ltr : c.Left;
                    var target = w - source - c.Width;
                    ltr[c] = (source, target);
                    if (c.Left != target) c.Left = target;
                }
            }
            finally { busy = false; }
        }
        container.Layout += (_, _) => Apply();
        container.Resize += (_, _) => Apply();
        Apply();
    }

    /// <summary>MessageBox options for the active language (RTL reading + right alignment in Hebrew).</summary>
    public static MessageBoxOptions MessageOptions =>
        HomeRms.Shared.Localization.L.IsRightToLeft ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : 0;

    /// <summary>
    /// Saves a shown form as PNG: a screen copy (exact, including RTL mirroring), falling back to DrawToBitmap.
    /// </summary>
    public static void CaptureForm(Form form, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var bounds = form.Bounds;
        using var bmp = new Bitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        catch
        {
            form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
        }
        bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>Section label: small, uppercase, letter-spaced, muted.</summary>
    public static Label SectionLabel(string caption) => new()
    {
        Text = Spaced(caption),
        Font = CaptionFont,
        ForeColor = Muted,
        AutoSize = true,
        BackColor = Color.Transparent,
    };

    /// <summary>Creates a themed button of the given kind.</summary>
    public static PillButton Make(string text, ButtonKind kind, EventHandler onClick, int width = 0)
    {
        var b = new PillButton
        {
            Text = text,
            Kind = kind,
            Font = ButtonFont,
            Height = 40,
            Cursor = Cursors.Hand,
            Width = width == 0 ? TextRenderer.MeasureText(text, ButtonFont).Width + 44 : width,
            Margin = new Padding(0, 0, 10, 0),
        };
        b.Click += onClick;
        return b;
    }

    /// <summary>Compatibility factory: Accent → primary, Danger → danger, anything else → secondary.</summary>
    public static Button Flat(string text, Color back, Color fore, EventHandler onClick, int width = 0)
    {
        var kind = back == Accent ? ButtonKind.Primary : back == Danger ? ButtonKind.Danger : ButtonKind.Secondary;
        var b = Make(text, kind, onClick, width);
        if (kind == ButtonKind.Secondary) b.ForeColor = fore;
        return b;
    }

    /// <summary>Dark Windows 11 title bar + rounded corners in the app's colours.</summary>
    public static void ApplyWindowChrome(Form form, Color? border = null)
    {
        void Apply()
        {
            try
            {
                int on = 1, caption = ToColorRef(Bg), text = ToColorRef(Text), edge = ToColorRef(border ?? Line), round = 2;
                DwmSetWindowAttribute(form.Handle, 20, ref on, 4);       // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(form.Handle, 35, ref caption, 4);  // DWMWA_CAPTION_COLOR
                DwmSetWindowAttribute(form.Handle, 36, ref text, 4);     // DWMWA_TEXT_COLOR
                DwmSetWindowAttribute(form.Handle, 34, ref edge, 4);     // DWMWA_BORDER_COLOR
                DwmSetWindowAttribute(form.Handle, 33, ref round, 4);    // DWMWA_WINDOW_CORNER_PREFERENCE = round
            }
            catch { /* older Windows: keep the default frame */ }
        }
        if (form.IsHandleCreated) Apply(); else form.HandleCreated += (_, _) => Apply();
    }

    /// <summary>Paints the flat canvas with a hairline at the bottom (used by headers).</summary>
    public static void PaintBackdrop(Graphics g, Rectangle r)
    {
        using (var bg = new SolidBrush(Bg)) g.FillRectangle(bg, r);
        using var pen = new Pen(Line);
        g.DrawLine(pen, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        radius = Math.Max(0.5f, Math.Min(radius, Math.Min(r.Width, r.Height) / 2f));
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>Gives a control the Windows dark scrollbars.</summary>
    public static void UseDarkScrollbars(Control control)
    {
        try { SetWindowTheme(control.Handle, "DarkMode_Explorer", null); } catch { }
    }

    /// <summary>Applies the dark Obsidian renderer to a tray / context menu.</summary>
    public static void StyleMenu(ContextMenuStrip menu)
    {
        menu.Renderer = new ObsidianMenuRenderer();
        menu.BackColor = Elevated;
        menu.ForeColor = Text;
        menu.Font = UiFont;
        menu.ShowImageMargin = true;
        foreach (ToolStripItem item in menu.Items)
        {
            item.ForeColor = Text;
            if (item is not ToolStripSeparator) item.Padding = new Padding(4, 6, 12, 6);
        }
    }

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Loads the embedded Agent application icon for windows and dialogs.</summary>
    public static Icon LoadAppIcon()
    {
        try
        {
            using var stream = typeof(Theme).Assembly.GetManifestResourceStream("HomeRms.Agent.Assets.agent.ico");
            if (stream is not null)
                return new Icon(stream);
        }
        catch { }

        try
        {
            if (Icon.ExtractAssociatedIcon(Application.ExecutablePath) is { } assoc)
                return assoc;
        }
        catch { }

        return CreateDot(Accent);
    }

    /// <summary>Loads the embedded Agent brand bitmap for headers.</summary>
    public static Bitmap? LoadBrandBitmap()
    {
        try
        {
            using var stream = typeof(Theme).Assembly.GetManifestResourceStream("HomeRms.Agent.Assets.agent.png");
            if (stream is not null)
                return new Bitmap(stream);
        }
        catch { }
        return null;
    }

    /// <summary>Renders a crisp tray icon combining the Agent emblem with a live status indicator dot.</summary>
    public static Icon CreateDot(Color statusColor)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);

            using var brand = LoadBrandBitmap();
            if (brand is not null)
            {
                g.DrawImage(brand, new Rectangle(0, 0, 32, 32));
            }
            else
            {
                using var fallbackBrush = new SolidBrush(Surface);
                g.FillEllipse(fallbackBrush, 2, 2, 28, 28);
            }

            // Status indicator dot in bottom-right corner
            using var ringBrush = new SolidBrush(Bg);
            g.FillEllipse(ringBrush, 19, 19, 13, 13);
            using var dotBrush = new SolidBrush(statusColor);
            g.FillEllipse(dotBrush, 21, 21, 9, 9);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Blends <paramref name="top"/> over <paramref name="bottom"/> (alpha 0..255) into an opaque colour.</summary>
    public static Color Mix(Color bottom, Color top, int alpha)
    {
        var a = alpha / 255f;
        return Color.FromArgb(
            (int)(bottom.R + (top.R - bottom.R) * a),
            (int)(bottom.G + (top.G - bottom.G) * a),
            (int)(bottom.B + (top.B - bottom.B) * a));
    }
}

/// <summary>Rounded, owner-drawn button in one of the <see cref="ButtonKind"/> styles.</summary>
internal sealed class PillButton : Button
{
    private bool _hover, _down;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public ButtonKind Kind { get; set; } = ButtonKind.Secondary;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool Selected { get; set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public int Radius { get; set; } = Theme.ButtonRadius;
    /// <summary>Optional explicit background (behind the rounded corners); defaults to the parent's colour.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color? Surround { get; set; }

    public PillButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var surround = Surround ?? Parent?.BackColor ?? Theme.Bg;
        using (var parentBg = new SolidBrush(surround)) g.FillRectangle(parentBg, ClientRectangle);

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, Radius);

        Color fill, text;
        Color? border = null;
        var kind = Kind == ButtonKind.Segment ? (Selected ? ButtonKind.Primary : ButtonKind.Secondary) : Kind;
        if (!Enabled)
        {
            fill = Theme.Mix(surround, Theme.Elevated, 255);
            text = Theme.Muted;
            border = Theme.Line;
        }
        else switch (kind)
        {
            case ButtonKind.Primary:
                fill = _hover ? Theme.AccentHover : Theme.Accent;
                text = Theme.OnAccent;
                break;
            case ButtonKind.Danger:
                fill = _hover ? ControlPaint.Light(Theme.Danger, 0.25f) : Theme.Danger;
                text = Color.White;
                break;
            case ButtonKind.DangerOutline:
                fill = Theme.Mix(surround, Theme.Danger, _hover ? 46 : 22);
                text = Theme.Danger;
                border = Theme.Mix(surround, Theme.Danger, _hover ? 200 : 130);
                break;
            case ButtonKind.Inverse:
                fill = _hover ? Theme.Hover : Theme.Bg;
                text = Theme.Text;
                break;
            default: // Secondary
                fill = _hover ? Theme.Hover : surround;
                text = Kind == ButtonKind.Segment ? (_hover ? Theme.Text : Theme.Text2) : ForeColor;
                border = _hover ? Theme.Muted : Theme.LineStrong;
                break;
        }
        if (_down) fill = ControlPaint.Dark(fill, 0.04f);

        using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        if (border is { } b)
        {
            using var pen = new Pen(b);
            g.DrawPath(pen, path);
        }

        if (Focused && ShowFocusCues && Enabled)
        {
            var fr = new RectangleF(2f, 2f, Width - 5f, Height - 5f);
            using var fp = Theme.RoundRect(fr, Math.Max(2, Radius - 2));
            using var pen = new Pen(kind == ButtonKind.Primary ? Theme.OnAccent : Theme.Accent, 1.5f) { DashStyle = DashStyle.Solid };
            g.DrawPath(pen, fp);
        }

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, text, fill,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>Themed check box: rounded box that fills lime with a black tick when checked.</summary>
internal sealed class LimeCheckBox : CheckBox
{
    private bool _hover;

    public LimeCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        ForeColor = Theme.Text;
        Font = Theme.UiFont;
        Cursor = Cursors.Hand;
        AutoSize = true;
        Padding = new Padding(0, 4, 0, 4);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var t = TextRenderer.MeasureText(Text, Font);
        return new Size(t.Width + 30, Math.Max(24, t.Height + 6));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var back = Parent?.BackColor ?? Theme.Bg;
        using (var bg = new SolidBrush(back)) g.FillRectangle(bg, ClientRectangle);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var box = new RectangleF(0.5f, (Height - 18) / 2f, 18, 18);
        using (var path = Theme.RoundRect(box, 5))
        {
            if (Checked)
            {
                using var fill = new SolidBrush(_hover ? Theme.AccentHover : Theme.Accent);
                g.FillPath(fill, path);
                using var tick = new Pen(Theme.OnAccent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(tick, new[]
                {
                    new PointF(box.X + 4.5f, box.Y + 9.5f),
                    new PointF(box.X + 7.8f, box.Y + 12.8f),
                    new PointF(box.X + 13.5f, box.Y + 5.8f),
                });
            }
            else
            {
                using var fill = new SolidBrush(Theme.Field);
                g.FillPath(fill, path);
                using var pen = new Pen(_hover ? Theme.Muted : Theme.LineStrong, 1.2f);
                g.DrawPath(pen, path);
            }
        }

        if (Focused && ShowFocusCues)
        {
            using var fp = Theme.RoundRect(new RectangleF(box.X - 0.5f, box.Y - 0.5f, box.Width + 1, box.Height + 1), 6);
            using var pen = new Pen(Theme.AccentHover, 1.2f);
            g.DrawPath(pen, fp);
        }

        var textRect = new Rectangle(28, 0, Width - 28, Height);
        TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? ForeColor : Theme.Muted, back,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

/// <summary>Thin rounded progress bar in solid lime (the native ProgressBar ignores the theme).</summary>
internal sealed class ThinProgressBar : Control
{
    private int _value;

    public ThinProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 6;
        BackColor = Theme.Card;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set { var v = Math.Clamp(value, 0, 100); if (v != _value) { _value = v; Invalidate(); } }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new SolidBrush(Parent?.BackColor ?? Theme.Card)) g.FillRectangle(bg, ClientRectangle);
        var track = new RectangleF(0, 0, Width - 1, Height - 1);
        var radius = Math.Max(1f, track.Height / 2f);
        using (var path = Theme.RoundRect(track, radius))
        using (var trackBrush = new SolidBrush(Theme.Hover))
            g.FillPath(trackBrush, path);
        if (_value <= 0) return;
        var fill = new RectangleF(track.X, track.Y, Math.Max(track.Height, track.Width * _value / 100f), track.Height);
        using var fillPath = Theme.RoundRect(fill, radius);
        using var brush = new SolidBrush(Theme.Accent);
        g.FillPath(brush, fillPath);
    }
}

/// <summary>Panel with rounded corners and a hairline border (cards).</summary>
internal sealed class RoundPanel : Panel
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public int Radius { get; set; } = Theme.CardRadius;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color BorderColor { get; set; } = Theme.Line;
    /// <summary>Draws a lime hairline instead of the quiet border (highlighted card).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool GlowBorder { get; set; }

    public RoundPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Card;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var outer = new SolidBrush(Parent?.BackColor ?? Theme.Bg)) g.FillRectangle(outer, ClientRectangle);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, Radius);
        using (var fill = new SolidBrush(BackColor)) g.FillPath(fill, path);
        using var pen = new Pen(GlowBorder ? Theme.Mix(BackColor, Theme.Accent, 150) : BorderColor);
        g.DrawPath(pen, path);
    }
}

/// <summary>Soft status orb: a tinted halo with a solid dot (session / connection state).</summary>
internal sealed class StatusOrb : Control
{
    private Color _color = Theme.Ok;

    public StatusOrb()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(44, 44);
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color OrbColor { get => _color; set { _color = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var back = Parent?.BackColor ?? Theme.Card;
        using (var bg = new SolidBrush(back)) g.FillRectangle(bg, ClientRectangle);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var cx = Width / 2f; var cy = Height / 2f;
        using (var halo = new SolidBrush(Theme.Mix(back, _color, 34))) g.FillEllipse(halo, cx - 20, cy - 20, 40, 40);
        using (var ring = new Pen(Theme.Mix(back, _color, 90))) g.DrawEllipse(ring, cx - 20, cy - 20, 40, 40);
        using (var dot = new SolidBrush(_color)) g.FillEllipse(dot, cx - 6, cy - 6, 12, 12);
    }
}

/// <summary>Small rounded chip (version badges, "ACCESS REQUEST" tags).</summary>
internal sealed class Chip : Control
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color ChipFill { get; set; } = Theme.Elevated;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color ChipBorder { get; set; } = Theme.Line;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color? DotColor { get; set; }

    public Chip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = Theme.CaptionFont;
        ForeColor = Theme.Text2;
    }

    public void FitToText()
    {
        var t = TextRenderer.MeasureText(Text, Font);
        Size = new Size(t.Width + (DotColor is null ? 22 : 36), Math.Max(26, t.Height + 10));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var back = Parent?.BackColor ?? Theme.Bg;
        using (var bg = new SolidBrush(back)) g.FillRectangle(bg, ClientRectangle);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Height / 2f);
        using (var fill = new SolidBrush(ChipFill)) g.FillPath(fill, path);
        using (var pen = new Pen(ChipBorder)) g.DrawPath(pen, path);
        var textLeft = 11;
        if (DotColor is { } dc)
        {
            using var dot = new SolidBrush(dc);
            g.FillEllipse(dot, 12, Height / 2f - 3.5f, 7, 7);
            textLeft = 25;
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(textLeft, 0, Width - textLeft - 8, Height), ForeColor, ChipFill,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

/// <summary>Dark tray / context-menu renderer: elevated surface, rounded hover rows, lime check marks.</summary>
internal sealed class ObsidianMenuRenderer : ToolStripProfessionalRenderer
{
    public ObsidianMenuRenderer() : base(new ObsidianColors()) { RoundedEdges = false; }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var b = new SolidBrush(Theme.Elevated);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(Theme.LineStrong);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var b = new SolidBrush(Theme.Elevated);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(Theme.Elevated)) g.FillRectangle(bg, new Rectangle(Point.Empty, e.Item.Size));
        if (!e.Item.Selected || !e.Item.Enabled) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.RoundRect(new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2), 7);
        using var hover = new SolidBrush(Theme.Hover);
        g.FillPath(hover, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Theme.Muted : e.Item.Font.Bold ? Theme.Accent : Theme.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        var box = new RectangleF(r.X + r.Width / 2f - 8, r.Y + r.Height / 2f - 8, 16, 16);
        using var path = Theme.RoundRect(box, 4);
        using (var fill = new SolidBrush(Theme.Accent)) g.FillPath(fill, path);
        using var tick = new Pen(Theme.OnAccent, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(tick, new[]
        {
            new PointF(box.X + 4f, box.Y + 8.5f),
            new PointF(box.X + 7f, box.Y + 11.5f),
            new PointF(box.X + 12f, box.Y + 5f),
        });
    }

    private sealed class ObsidianColors : ProfessionalColorTable
    {
        public override Color MenuBorder => Theme.LineStrong;
        public override Color MenuItemBorder => Theme.Hover;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color ToolStripDropDownBackground => Theme.Elevated;
        public override Color ImageMarginGradientBegin => Theme.Elevated;
        public override Color ImageMarginGradientMiddle => Theme.Elevated;
        public override Color ImageMarginGradientEnd => Theme.Elevated;
        public override Color SeparatorDark => Theme.Line;
        public override Color SeparatorLight => Theme.Line;
        public override Color CheckBackground => Theme.Elevated;
        public override Color CheckSelectedBackground => Theme.Hover;
        public override Color CheckPressedBackground => Theme.Hover;
    }
}
