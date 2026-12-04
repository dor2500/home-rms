using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace HomeRms.Agent.Ui;

/// <summary>Visual style of an owner-drawn <see cref="PillButton"/>.</summary>
internal enum ButtonKind
{
    /// <summary>Teal → violet gradient, dark bold text: the one main action on a surface.</summary>
    Primary,
    /// <summary>Glass fill with a 1px border.</summary>
    Secondary,
    /// <summary>Solid rose: destructive / stop actions.</summary>
    Danger,
    /// <summary>Rose text and border on a faint rose tint: destructive but not the main action.</summary>
    DangerOutline,
    /// <summary>Deep navy fill, light text (used on top of the rose viewing banner).</summary>
    Inverse,
    /// <summary>Segmented-control item; gradient when <see cref="PillButton.Selected"/>.</summary>
    Segment,
}

/// <summary>
/// "Aurora Glass" — the single source of truth for the agent's visual theme: a deep navy canvas lit by
/// a soft teal / violet aurora, translucent glass cards with a light top edge, and one teal → violet
/// gradient for primary actions and active indicators. All sizes are in pixels on an 8px grid so layout
/// stays 1:1 on any monitor DPI.
/// </summary>
internal static class Theme
{
    // ===== Canvas & glass =====
    public static readonly Color Bg = Hex(0x0B1020);          // canvas (deep navy)
    public static readonly Color Surface = Hex(0x141A2E);     // glass cards
    public static readonly Color Card = Surface;
    public static readonly Color Elevated = Hex(0x18203A);    // raised glass / popups / menus
    public static readonly Color Hover = Hex(0x222B4A);
    public static readonly Color Field = Hex(0x0E1426);       // inputs, logs (recessed)
    public static readonly Color Line = Hex(0x2A3352);
    public static readonly Color LineStrong = Hex(0x3A4570);
    /// <summary>The lighter hairline along the top edge of glass.</summary>
    public static readonly Color Highlight = Hex(0x56628F);

    /// <summary>Glass fills are slightly translucent so the aurora glows through them.</summary>
    public static readonly Color GlassFill = Color.FromArgb(226, 0x14, 0x1A, 0x2E);
    public static readonly Color GlassRaised = Color.FromArgb(236, 0x18, 0x20, 0x3A);

    // ===== Text =====
    public static readonly Color Text = Hex(0xE6E9F5);
    public static readonly Color Text2 = Hex(0xA7AFCB);
    public static readonly Color Muted = Hex(0x6E7794);

    // ===== Accent & semantic =====
    /// <summary>Teal: gradient start, active indicators, "ok".</summary>
    public static readonly Color Accent = Hex(0x2DD4BF);
    /// <summary>Violet: gradient end.</summary>
    public static readonly Color Violet = Hex(0x8B5CF6);
    public static readonly Color AccentHover = Hex(0x5EEAD4);
    /// <summary>Text drawn on the gradient fill.</summary>
    public static readonly Color OnAccent = Hex(0x06101F);
    public static readonly Color Ok = Accent;
    public static readonly Color Warning = Hex(0xFBBF24);
    public static readonly Color Danger = Hex(0xFB7185);
    public static readonly Color DangerDeep = Hex(0xE11D48);
    public static readonly Color Info = Hex(0x38BDF8);

    // ===== Type =====
    // Segoe UI Variable has no Hebrew glyphs: GDI then falls back per glyph, mis-measures the line and
    // breaks Hebrew words in the middle. Hebrew therefore uses the classic Segoe UI families.
    private sealed class TypeSet(string display, string text, string strong)
    {
        private static readonly string MonoFamily = Pick("Cascadia Mono", "Consolas", "Courier New");
        public readonly Font Ui = new(text, 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Small = new(text, 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Button = new(strong, 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        public readonly Font Caption = new(strong, 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Title = new(display, 28f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Heading = new(display, 24f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Subhead = new(display, 20f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Value = new(display, 18f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Mono = new(MonoFamily, 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font MonoValue = new(MonoFamily, 17f, FontStyle.Regular, GraphicsUnit.Pixel);
        public readonly Font Banner = new(strong, 15f, FontStyle.Bold, GraphicsUnit.Pixel);
        public readonly Font Code = new(MonoFamily, 40f, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    private static readonly TypeSet Latin = new(
        Pick("Segoe UI Variable Display Semib", "Segoe UI Variable Display", "Segoe UI Semibold", "Segoe UI"),
        Pick("Segoe UI Variable Text", "Segoe UI"),
        Pick("Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI"));
    private static readonly TypeSet HebrewType = new(Pick("Segoe UI Semibold", "Segoe UI"), "Segoe UI", Pick("Segoe UI Semibold", "Segoe UI"));
    private static TypeSet Type => HomeRms.Shared.Localization.L.IsHebrew ? HebrewType : Latin;

    public static Font UiFont => Type.Ui;
    public static Font SmallFont => Type.Small;
    public static Font ButtonFont => Type.Button;
    public static Font CaptionFont => Type.Caption;
    public static Font TitleFont => Type.Title;
    public static Font HeadingFont => Type.Heading;
    public static Font SubheadFont => Type.Subhead;
    public static Font ValueFont => Type.Value;
    public static Font MonoFont => Type.Mono;
    public static Font MonoValueFont => Type.MonoValue;
    /// <summary>Bold message on the viewing banner.</summary>
    public static Font BannerFont => Type.Banner;
    /// <summary>Large monospaced one-time code (2FA).</summary>
    public static Font CodeFont => Type.Code;

    public const int CardRadius = 20;
    public const int PanelRadius = 14;
    public const int ButtonRadius = 12;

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
        string.Join("  ", caption.ToUpperInvariant().Split(' ').Select(w => string.Join(" ", w.ToCharArray())));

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
    /// Saves a shown form as PNG: a screen copy (exact, including RTL mirroring and the DWM frame),
    /// falling back to DrawToBitmap.
    /// </summary>
    public static void CaptureForm(Form form, string filePath) => CaptureBounds(form, form.Bounds, filePath);

    /// <summary>Saves a screen rectangle as PNG (falls back to the control's DrawToBitmap).</summary>
    public static void CaptureBounds(Control fallback, Rectangle bounds, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        using var bmp = new Bitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        catch
        {
            fallback.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
        }
        bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>
    /// Adds coordinate-placed controls to a dialog through one full-size transparent layer (mirrored for
    /// Hebrew). A layer at (0, 0) keeps see-through glass aligned with the aurora in a mirrored form.
    /// </summary>
    public static Panel AddLayer(Form form, Control[] controls)
    {
        var layer = new ClearPanel { Dock = DockStyle.Fill };
        layer.Controls.AddRange(controls);
        form.Controls.Add(layer);
        MirrorChildren(layer);
        return layer;
    }

    /// <summary>Section label: small, uppercase, letter-spaced, muted.</summary>
    public static Label SectionLabel(string caption) => new()
    {
        Text = Spaced(caption),
        Font = CaptionFont,
        ForeColor = Muted,
        AutoSize = true,
        BackColor = Color.Transparent,
        UseMnemonic = false,
    };

    /// <summary>Plain label on glass / canvas (transparent background so the aurora shows through).</summary>
    public static Label MakeLabel(string text, Font font, Color color, bool autoSize = true) => new()
    {
        Text = text,
        Font = font,
        ForeColor = color,
        AutoSize = autoSize,
        BackColor = Color.Transparent,
        UseMnemonic = false,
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
            Width = width == 0 ? TextRenderer.MeasureText(text, ButtonFont).Width + 48 : width,
            Margin = new Padding(0, 0, 8, 0),
        };
        b.Click += onClick;
        return b;
    }

    /// <summary>Dark Windows 11 title bar in the canvas colour, rounded corners and a coloured 1px frame.</summary>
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

    // ------------------------------------------------------------------ painting helpers

    /// <summary>Horizontal teal → violet brush across <paramref name="r"/> (optionally faded to <paramref name="alpha"/>).</summary>
    public static LinearGradientBrush AccentBrush(RectangleF r, int alpha = 255, float angle = 0f)
    {
        var rect = r.Width < 1 || r.Height < 1 ? new RectangleF(r.X, r.Y, Math.Max(1, r.Width), Math.Max(1, r.Height)) : r;
        return new LinearGradientBrush(rect, Color.FromArgb(alpha, Accent), Color.FromArgb(alpha, Violet), angle);
    }

    /// <summary>A 1px gradient line that fades out at both ends (header / card dividers).</summary>
    public static void PaintGlowLine(Graphics g, float x1, float x2, float y, int alpha = 200)
    {
        if (x2 - x1 < 2) return;
        using var brush = new LinearGradientBrush(new PointF(x1 - 1, y), new PointF(x2 + 1, y), Color.Transparent, Color.Transparent);
        brush.InterpolationColors = new ColorBlend
        {
            Colors = [Color.FromArgb(0, Accent), Color.FromArgb(alpha, Accent), Color.FromArgb(alpha, Violet), Color.FromArgb(0, Violet)],
            Positions = [0f, 0.25f, 0.75f, 1f],
        };
        g.FillRectangle(brush, x1, y, x2 - x1, 1);
    }

    private static Bitmap? _aurora;
    private static readonly object AuroraGate = new();

    /// <summary>
    /// Paints the aurora canvas (deep navy, soft teal glow top-left, violet glow bottom-right) for a
    /// surface of <paramref name="size"/>. The gradient is rendered once per size and blitted after that.
    /// </summary>
    public static void PaintAurora(Graphics g, Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        Bitmap bmp;
        lock (AuroraGate)
        {
            if (_aurora is null || _aurora.Size != size)
            {
                _aurora?.Dispose();
                _aurora = RenderAurora(size);
            }
            bmp = _aurora;
            g.DrawImageUnscaled(bmp, 0, 0);
        }
    }

    private static Bitmap RenderAurora(Size size)
    {
        var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.Clear(Bg);
        float w = size.Width, h = size.Height;
        Glow(g, new RectangleF(-w * 0.55f, -h * 0.75f, w * 1.25f, h * 1.35f), Accent, 30);
        Glow(g, new RectangleF(w * 0.30f, h * 0.35f, w * 1.25f, h * 1.25f), Violet, 34);
        return bmp;

        static void Glow(Graphics g, RectangleF ellipse, Color color, int alpha)
        {
            using var path = new GraphicsPath();
            path.AddEllipse(ellipse);
            using var brush = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(alpha, color),
                SurroundColors = [Color.FromArgb(0, color)],
                Blend = new Blend
                {
                    // smooth falloff: barely anything at the rim, full strength in the middle
                    Factors = [0f, 0.08f, 0.3f, 0.62f, 0.88f, 1f],
                    Positions = [0f, 0.2f, 0.42f, 0.64f, 0.84f, 1f],
                },
            };
            g.FillPath(brush, path);
        }
    }

    /// <summary>
    /// Glass surface: translucent navy fill, 1px border, and a lighter highlight along the top edge.
    /// <paramref name="glow"/> draws the border in the teal → violet gradient instead.
    /// </summary>
    public static void PaintGlass(Graphics g, RectangleF r, float radius, Color fill, Color border, bool highlight = true, bool glow = false)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundRect(r, radius);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (glow)
        {
            using var gb = AccentBrush(r, 255, 35f);
            using var gp = new Pen(gb, 1.2f);
            g.DrawPath(gp, path);
        }
        else
        {
            using var pen = new Pen(border);
            g.DrawPath(pen, path);
        }
        if (!highlight || r.Width < radius * 2 + 4) return;
        // top highlight: a brighter hairline just inside the top edge that fades out towards the corners
        var y = r.Top + 1f;
        using var hb = new LinearGradientBrush(new PointF(r.Left, y), new PointF(r.Right, y), Color.Transparent, Color.Transparent)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0, Highlight), Color.FromArgb(150, Highlight), Color.FromArgb(150, Highlight), Color.FromArgb(0, Highlight)],
                Positions = [0f, 0.2f, 0.8f, 1f],
            },
        };
        g.FillRectangle(hb, r.Left + radius * 0.6f, y, r.Width - radius * 1.2f, 1f);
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

    /// <summary>Applies the Aurora glass renderer to a tray / context menu.</summary>
    public static void StyleMenu(ContextMenuStrip menu)
    {
        menu.Renderer = new AuroraMenuRenderer();
        menu.BackColor = Elevated;
        menu.ForeColor = Text;
        menu.Font = UiFont;
        menu.ShowImageMargin = true;
        menu.Padding = new Padding(4, 8, 4, 8);
        foreach (ToolStripItem item in menu.Items)
        {
            item.ForeColor = Text;
            if (item is not ToolStripSeparator) item.Padding = new Padding(6, 5, 16, 5);
            if (item is ToolStripMenuItem { DropDown: ToolStripDropDownMenu dd } mi && mi.HasDropDownItems)
            {
                dd.Renderer = menu.Renderer;
                dd.BackColor = Elevated;
                dd.Font = UiFont;
                foreach (ToolStripItem sub in dd.Items) { sub.ForeColor = Text; sub.Padding = new Padding(6, 5, 16, 5); }
            }
        }
        ApplyMenuChrome(menu);
    }

    /// <summary>Rounded Windows 11 corners for a drop-down (the menu itself paints its glass frame).</summary>
    private static void ApplyMenuChrome(ToolStripDropDown dd)
    {
        void Apply()
        {
            try
            {
                int round = 3; // DWMWCP_ROUNDSMALL
                DwmSetWindowAttribute(dd.Handle, 33, ref round, 4);
            }
            catch { }
        }
        if (dd.IsHandleCreated) Apply(); else dd.HandleCreated += (_, _) => Apply();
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

            // Status indicator dot in the bottom-right corner, on a navy ring
            using var ringBrush = new SolidBrush(Bg);
            g.FillEllipse(ringBrush, 18, 18, 14, 14);
            using var dotBrush = new SolidBrush(statusColor);
            g.FillEllipse(dotBrush, 20.5f, 20.5f, 9, 9);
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

    /// <summary>
    /// True when the control should lay itself out right to left by hand: Hebrew is active and its window
    /// is NOT already mirrored by Windows (WS_EX_LAYOUTRTL flips the drawing of mirrored windows for free).
    /// </summary>
    public static bool DrawRtl(Control c)
    {
        if (c.RightToLeft != RightToLeft.Yes) return false;
        if (!c.IsHandleCreated) return true;
        const int GWL_EXSTYLE = -20, WS_EX_LAYOUTRTL = 0x00400000;
        return (GetWindowLong(c.Handle, GWL_EXSTYLE) & WS_EX_LAYOUTRTL) == 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    /// <summary>Text that should be drawn with right-to-left reading order: Hebrew without Latin words
    /// (mixed strings such as "גרסה: v2.9.0" or "24 h" read better in a left-to-right run).</summary>
    public static bool IsRtlText(string? s) =>
        s is not null && s.Any(c => c is >= '\u0590' and <= '\u05FF') && !s.Any(char.IsAsciiLetter);

    /// <summary>One or two initials for an avatar ("Dor (Office-PC)" → "DO").</summary>
    public static string Initials(string name)
    {
        var parts = name.Split(new[] { ' ', '.', '_', '-', '@', '\\', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        var letters = parts.Where(p => char.IsLetterOrDigit(p[0])).Take(2).Select(p => char.ToUpperInvariant(p[0])).ToArray();
        return letters.Length == 0 ? "?" : new string(letters);
    }
}

/// <summary>
/// Form whose background is the Aurora canvas. Children with a transparent BackColor (labels, glass
/// panels, buttons) show the aurora through them. Double-buffered; re-paints children on resize.
/// </summary>
internal class AuroraForm : Form
{
    public AuroraForm()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.UiFont;
    }

    protected override void OnPaintBackground(PaintEventArgs e) => Theme.PaintAurora(e.Graphics, ClientSize);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate(true);
    }
}

/// <summary>Transparent container (lets the aurora / glass of its parent show through).</summary>
internal sealed class ClearPanel : Panel
{
    public ClearPanel()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
    }
}

/// <summary>Rounded, owner-drawn button in one of the <see cref="ButtonKind"/> styles.</summary>
internal sealed class PillButton : Button
{
    private bool _hover, _down;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public ButtonKind Kind { get; set; } = ButtonKind.Secondary;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool Selected { get; set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public int Radius { get; set; } = Theme.ButtonRadius;
    /// <summary>Optional explicit background (behind the rounded corners); defaults to whatever is behind the button.</summary>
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

    /// <summary>
    /// ButtonBase never paints a transparent background when it is owner-drawn, so the parent (aurora,
    /// glass card) is painted into this control's buffer by hand before the button itself is drawn.
    /// </summary>
    private void PaintBehind(PaintEventArgs e)
    {
        if (Parent is not { } parent) return;
        var g = e.Graphics;
        var state = g.Save();
        try
        {
            g.TranslateTransform(-Left, -Top);
            using var pe = new PaintEventArgs(g, Bounds);
            InvokePaintBackground(parent, pe);
            InvokePaint(parent, pe);
        }
        finally { g.Restore(state); }
    }

    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaintBackground(PaintEventArgs e) { /* painted in OnPaint */ }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (Surround is { } s)
        {
            using var sb = new SolidBrush(s);
            g.FillRectangle(sb, ClientRectangle);
        }
        else PaintBehind(e);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, Radius);

        var kind = Kind == ButtonKind.Segment ? (Selected ? ButtonKind.Primary : ButtonKind.Secondary) : Kind;
        Color text;
        if (!Enabled)
        {
            // Disabled: dim glass with a faint gradient frame for primaries, so an "arming" or unavailable
            // main action is clearly not clickable yet still recognisable as the main action.
            using (var fill = new SolidBrush(Color.FromArgb(200, Theme.Field))) g.FillPath(fill, path);
            if (kind == ButtonKind.Primary)
            {
                using (var tint = Theme.AccentBrush(r, 34)) g.FillPath(tint, path);
                using var gb = Theme.AccentBrush(r, 120);
                using var gp = new Pen(gb, 1f) { DashStyle = DashStyle.Dash, DashPattern = [3f, 2.5f] };
                g.DrawPath(gp, path);
            }
            else
            {
                using var pen = new Pen(Theme.Line);
                g.DrawPath(pen, path);
            }
            text = Theme.Muted;
        }
        else
        {
            switch (kind)
            {
                case ButtonKind.Primary:
                    using (var fill = Theme.AccentBrush(r)) g.FillPath(fill, path);
                    if (_hover && !_down)
                        using (var sheen = new SolidBrush(Color.FromArgb(38, Color.White))) g.FillPath(sheen, path);
                    if (_down)
                        using (var shade = new SolidBrush(Color.FromArgb(40, Theme.OnAccent))) g.FillPath(shade, path);
                    // soft inner top highlight
                    using (var hl = new Pen(Color.FromArgb(70, Color.White)))
                        g.DrawLine(hl, r.Left + Radius, r.Top + 1, r.Right - Radius, r.Top + 1);
                    text = Theme.OnAccent;
                    break;
                case ButtonKind.Danger:
                    using (var fill = new LinearGradientBrush(r, Theme.Danger, Theme.DangerDeep, 0f)) g.FillPath(fill, path);
                    if (_hover && !_down)
                        using (var sheen = new SolidBrush(Color.FromArgb(34, Color.White))) g.FillPath(sheen, path);
                    text = Color.White;
                    break;
                case ButtonKind.DangerOutline:
                    using (var fill = new SolidBrush(Color.FromArgb(_hover ? 52 : 26, Theme.Danger))) g.FillPath(fill, path);
                    using (var pen = new Pen(Color.FromArgb(_hover ? 220 : 150, Theme.Danger))) g.DrawPath(pen, path);
                    text = Theme.Danger;
                    break;
                case ButtonKind.Inverse:
                    using (var fill = new SolidBrush(_hover ? Theme.Elevated : Theme.Bg)) g.FillPath(fill, path);
                    text = Theme.Text;
                    break;
                default: // Secondary: glass
                    using (var fill = new SolidBrush(_hover ? Theme.Hover : Theme.GlassRaised)) g.FillPath(fill, path);
                    using (var pen = new Pen(_hover ? Theme.Mix(Theme.Line, Theme.Accent, 120) : Theme.LineStrong)) g.DrawPath(pen, path);
                    if (!_hover)
                        using (var hl = new Pen(Color.FromArgb(60, Theme.Highlight)))
                            g.DrawLine(hl, r.Left + Radius, r.Top + 1, r.Right - Radius, r.Top + 1);
                    text = Kind == ButtonKind.Segment ? (_hover ? Theme.Text : Theme.Text2) : ForeColor;
                    break;
            }
        }

        if (Focused && ShowFocusCues && Enabled)
        {
            var fr = new RectangleF(2.5f, 2.5f, Width - 6f, Height - 6f);
            using var fp = Theme.RoundRect(fr, Math.Max(2, Radius - 2));
            using var pen = new Pen(kind == ButtonKind.Primary ? Theme.OnAccent : Theme.Accent, 1.6f);
            g.DrawPath(pen, fp);
        }

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
            (RightToLeft == RightToLeft.Yes && Theme.IsRtlText(Text) ? TextFormatFlags.RightToLeft : 0));
    }
}

/// <summary>Themed check box: rounded box that fills with the accent gradient and a dark tick when checked.</summary>
internal sealed class GlassCheckBox : CheckBox
{
    private bool _hover;

    public GlassCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
        Font = Theme.UiFont;
        Cursor = Cursors.Hand;
        AutoSize = true;
        UseMnemonic = false;
        Padding = new Padding(0, 4, 0, 4);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var t = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        return new Size(t.Width + 32, Math.Max(24, t.Height + 6));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    /// <summary>
    /// ButtonBase never paints a transparent background when it is owner-drawn, so the parent (aurora,
    /// glass card) is painted into this control's buffer by hand before the button itself is drawn.
    /// </summary>
    private void PaintBehind(PaintEventArgs e)
    {
        if (Parent is not { } parent) return;
        var g = e.Graphics;
        var state = g.Save();
        try
        {
            g.TranslateTransform(-Left, -Top);
            using var pe = new PaintEventArgs(g, Bounds);
            InvokePaintBackground(parent, pe);
            InvokePaint(parent, pe);
        }
        finally { g.Restore(state); }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { /* painted in OnPaint */ }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        PaintBehind(e);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rtl = Theme.DrawRtl(this);

        var boxX = rtl ? Width - 19.5f : 0.5f;
        var box = new RectangleF(boxX, (Height - 18) / 2f, 18, 18);
        using (var path = Theme.RoundRect(box, 6))
        {
            if (Checked)
            {
                using (var fill = Theme.AccentBrush(box, 255, 45f)) g.FillPath(fill, path);
                if (_hover) using (var sheen = new SolidBrush(Color.FromArgb(40, Color.White))) g.FillPath(sheen, path);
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
                using var pen = new Pen(_hover ? Theme.Accent : Theme.LineStrong, 1.2f);
                g.DrawPath(pen, path);
            }
        }

        if (Focused && ShowFocusCues)
        {
            using var fp = Theme.RoundRect(new RectangleF(box.X - 2f, box.Y - 2f, box.Width + 4, box.Height + 4), 8);
            using var pen = new Pen(Theme.Accent, 1.2f);
            g.DrawPath(pen, fp);
        }

        var textRect = rtl ? new Rectangle(0, 0, Width - 30, Height) : new Rectangle(30, 0, Width - 30, Height);
        TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? ForeColor : Theme.Muted,
            (rtl ? TextFormatFlags.Right : TextFormatFlags.Left) | (rtl && Theme.IsRtlText(Text) ? TextFormatFlags.RightToLeft : 0) |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}


/// <summary>Thin rounded progress bar with a teal → violet fill (the native ProgressBar ignores the theme).</summary>
internal sealed class ThinProgressBar : Control
{
    private int _value;

    public ThinProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Height = 6;
        BackColor = Color.Transparent;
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
        var track = new RectangleF(0, 0, Width - 1, Height - 1);
        var radius = Math.Max(1f, track.Height / 2f);
        using (var path = Theme.RoundRect(track, radius))
        using (var trackBrush = new SolidBrush(Theme.Hover))
            g.FillPath(trackBrush, path);
        if (_value <= 0) return;
        var fillW = Math.Max(track.Height, track.Width * _value / 100f);
        var rtl = Theme.DrawRtl(this);
        var fill = new RectangleF(rtl ? track.Right - fillW : track.X, track.Y, fillW, track.Height);
        using var fillPath = Theme.RoundRect(fill, radius);
        using var brush = Theme.AccentBrush(track);
        g.FillPath(brush, fillPath);
    }
}

/// <summary>
/// Glass panel with rounded corners, a 1px border and a light top highlight (cards). The background is
/// transparent: <see cref="Fill"/> is painted over whatever is behind the panel (aurora or another card).
/// </summary>
internal sealed class RoundPanel : Panel
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public int Radius { get; set; } = Theme.CardRadius;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color BorderColor { get; set; } = Theme.Line;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color Fill { get; set; } = Theme.GlassFill;
    /// <summary>Draws the teal → violet gradient border instead of the quiet one (highlighted card).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool GlowBorder { get; set; }
    /// <summary>Light hairline along the top edge (off for recessed fields such as logs).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool TopHighlight { get; set; } = true;
    /// <summary>Optional soft outer glow (used for the active-session card).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color? Halo { get; set; }

    public RoundPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e); // transparent: paints the parent behind us
        var g = e.Graphics;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        if (Halo is { } halo)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (var i = 3; i >= 1; i--)
            {
                using var hp = Theme.RoundRect(new RectangleF(r.X + i, r.Y + i, r.Width - 2 * i, r.Height - 2 * i), Math.Max(1, Radius - i));
                using var pen = new Pen(Color.FromArgb(28 * (4 - i), halo), 2f);
                g.DrawPath(pen, hp);
            }
        }
        Theme.PaintGlass(g, r, Radius, Fill, BorderColor, TopHighlight, GlowBorder);
    }
}

/// <summary>Soft status orb: a halo, a gradient (or solid) ring and a bright core (session / connection state).</summary>
internal sealed class StatusOrb : Control
{
    private Color _color = Theme.Ok;

    public StatusOrb()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(64, 64);
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color OrbColor { get => _color; set { _color = value; Invalidate(); } }

    /// <summary>Draws the ring in the accent gradient (idle / healthy) instead of <see cref="OrbColor"/>.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool GradientRing { get; set; } = true;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var cx = Width / 2f; var cy = Height / 2f;
        var outer = Math.Min(Width, Height) / 2f - 2;
        var halo = new RectangleF(cx - outer, cy - outer, outer * 2, outer * 2);
        using (var hp = new GraphicsPath())
        {
            hp.AddEllipse(halo);
            using var hb = new PathGradientBrush(hp) { CenterColor = Color.FromArgb(70, _color), SurroundColors = [Color.FromArgb(0, _color)] };
            g.FillPath(hb, hp);
        }
        var ringR = outer * 0.62f;
        var ring = new RectangleF(cx - ringR, cy - ringR, ringR * 2, ringR * 2);
        using (var inner = new SolidBrush(Theme.Field)) g.FillEllipse(inner, ring);
        if (GradientRing)
        {
            using var rb = Theme.AccentBrush(ring, 255, 45f);
            using var rp = new Pen(rb, 2.4f);
            g.DrawEllipse(rp, ring);
        }
        else
        {
            using var rp = new Pen(_color, 2.4f);
            g.DrawEllipse(rp, ring);
        }
        var core = ringR * 0.42f;
        using var dot = new SolidBrush(_color);
        g.FillEllipse(dot, cx - core, cy - core, core * 2, core * 2);
    }
}

/// <summary>Circular avatar with initials inside a teal → violet gradient ring (consent prompts).</summary>
internal sealed class AvatarRing : Control
{
    public AvatarRing()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(64, 64);
        Font = Theme.SubheadFont;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1.5f, 1.5f, Width - 3.5f, Height - 3.5f);
        using (var ring = Theme.AccentBrush(r, 255, 45f)) g.FillEllipse(ring, r);
        var inner = RectangleF.Inflate(r, -3.5f, -3.5f);
        using (var fill = new SolidBrush(Theme.Elevated)) g.FillEllipse(fill, inner);
        using (var tint = Theme.AccentBrush(inner, 40, 45f)) g.FillEllipse(tint, inner);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Theme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
}

/// <summary>Rounded glass tile holding the brand emblem, framed by the accent gradient (window headers).</summary>
internal sealed class LogoTile : Control
{
    private readonly Image? _logo;

    public LogoTile(Image? logo)
    {
        _logo = logo;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(56, 56);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, 16);
        using (var fill = new SolidBrush(Theme.Elevated)) g.FillPath(fill, path);
        using (var tint = Theme.AccentBrush(r, 36, 45f)) g.FillPath(tint, path);
        using (var gb = Theme.AccentBrush(r, 255, 45f))
        using (var pen = new Pen(gb, 1.4f))
            g.DrawPath(pen, path);
        if (_logo is not null)
        {
            var s = (int)(Width * 0.62f);
            g.DrawImage(_logo, new Rectangle((Width - s) / 2, (Height - s) / 2, s, s));
        }
    }
}

/// <summary>Round icon badge with a glyph ("!" / "i") in a tinted circle (risk callouts).</summary>
internal sealed class GlyphBadge : Control
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color Tint { get; set; } = Theme.Info;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public string Glyph { get; set; } = "i";

    public GlyphBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(32, 32);
        Font = Theme.BannerFont;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var fill = new SolidBrush(Color.FromArgb(46, Tint))) g.FillEllipse(fill, r);
        using (var pen = new Pen(Color.FromArgb(150, Tint))) g.DrawEllipse(pen, r);
        TextRenderer.DrawText(g, Glyph, Font, ClientRectangle, Tint,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
}

/// <summary>Small pill chip (version badges, "ACCESS REQUEST" tags, LIVE markers).</summary>
internal sealed class Chip : Control
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color ChipFill { get; set; } = Theme.GlassRaised;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color ChipBorder { get; set; } = Theme.Line;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public Color? DotColor { get; set; }
    /// <summary>Paints the dot (and the border) in the accent gradient.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public bool GradientAccent { get; set; }

    public Chip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = Theme.CaptionFont;
        ForeColor = Theme.Text2;
    }

    public void FitToText()
    {
        var t = TextRenderer.MeasureText(Text, Font);
        var dot = DotColor is not null || GradientAccent;
        Size = new Size(t.Width + (dot ? 40 : 24), Math.Max(26, t.Height + 10));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, Height / 2f);
        using (var fill = new SolidBrush(ChipFill)) g.FillPath(fill, path);
        if (GradientAccent)
        {
            using var gb = Theme.AccentBrush(r, 170);
            using var pen = new Pen(gb);
            g.DrawPath(pen, path);
        }
        else
        {
            using var pen = new Pen(ChipBorder);
            g.DrawPath(pen, path);
        }
        var rtl = Theme.DrawRtl(this);
        var textLeft = 12;
        if (DotColor is not null || GradientAccent)
        {
            var dot = new RectangleF(rtl ? Width - 21 : 13, Height / 2f - 4f, 8, 8);
            using (var halo = new SolidBrush(Color.FromArgb(60, DotColor ?? Theme.Accent)))
                g.FillEllipse(halo, RectangleF.Inflate(dot, 3, 3));
            if (GradientAccent) { using var db = Theme.AccentBrush(dot, 255, 45f); g.FillEllipse(db, dot); }
            else { using var db = new SolidBrush(DotColor!.Value); g.FillEllipse(db, dot); }
            textLeft = 28;
        }
        var textRect = rtl ? new Rectangle(8, 0, Width - textLeft - 8, Height) : new Rectangle(textLeft, 0, Width - textLeft - 8, Height);
        TextRenderer.DrawText(g, Text, Font, textRect, ForeColor,
            (rtl ? TextFormatFlags.Right : TextFormatFlags.Left) | (rtl && Theme.IsRtlText(Text) ? TextFormatFlags.RightToLeft : 0) |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}

/// <summary>
/// Multi-line transparent label that wraps by whole words itself. GDI's own word wrap (Label) splits
/// Hebrew words at the end of a right-to-left line, so lines are measured and drawn one by one.
/// </summary>
internal sealed class WrapLabel : Control
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public HorizontalAlignment Align { get; set; } = HorizontalAlignment.Left;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int LineGap { get; set; } = 3;

    public WrapLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
        Font = Theme.UiFont;
    }

    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    private List<string> Lines(int width)
    {
        var lines = new List<string>();
        foreach (var para in (Text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = "";
            foreach (var word in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && TextRenderer.MeasureText(candidate, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > width)
                {
                    lines.Add(line);
                    line = word;
                }
                else line = candidate;
            }
            lines.Add(line);
        }
        return lines;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var rtl = Theme.DrawRtl(this);
        var lineH = TextRenderer.MeasureText("Ag", Font, Size.Empty, TextFormatFlags.NoPadding).Height + LineGap;
        var y = 0;
        var align = Align switch
        {
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            HorizontalAlignment.Right => rtl ? TextFormatFlags.Left : TextFormatFlags.Right,
            _ => rtl ? TextFormatFlags.Right : TextFormatFlags.Left,
        };
        var flags = align | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                    (RightToLeft == RightToLeft.Yes ? TextFormatFlags.RightToLeft : 0);
        foreach (var line in Lines(Width))
        {
            if (y + lineH > Height + LineGap) break;
            TextRenderer.DrawText(g, line, Font, new Rectangle(0, y, Width, lineH), Enabled ? ForeColor : Theme.Muted, flags);
            y += lineH;
        }
    }
}

/// <summary>Glass tray / context-menu renderer: raised navy surface, rounded hover rows with a gradient
/// indicator, gradient check boxes.</summary>
internal sealed class AuroraMenuRenderer : ToolStripProfessionalRenderer
{
    public AuroraMenuRenderer() : base(new AuroraColors()) { RoundedEdges = false; }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        using (var b = new SolidBrush(Theme.Elevated)) g.FillRectangle(b, e.AffectedBounds);
        // faint aurora wash across the top of the menu
        var top = new RectangleF(0, 0, e.ToolStrip.Width, Math.Min(90, e.ToolStrip.Height));
        using var wash = new LinearGradientBrush(top, Color.FromArgb(22, Theme.Accent), Color.FromArgb(0, Theme.Violet), 90f);
        g.FillRectangle(wash, top);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        using var pen = new Pen(Theme.LineStrong);
        g.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        Theme.PaintGlowLine(g, 12, e.ToolStrip.Width - 12, 0, 160);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { /* background already painted */ }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
        using (var path = Theme.RoundRect(r, 9))
        {
            using var hover = new SolidBrush(Theme.Hover);
            g.FillPath(hover, path);
            using var tint = Theme.AccentBrush(r, 26);
            g.FillPath(tint, path);
        }
        var rtl = e.Item.RightToLeft == RightToLeft.Yes;
        var bar = new RectangleF(rtl ? r.Right - 5 : r.Left + 2, r.Top + 7, 3, r.Height - 14);
        using var bp = Theme.RoundRect(bar, 1.5f);
        using var bb = Theme.AccentBrush(bar, 255, 90f);
        g.FillPath(bb, bp);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Theme.Muted : e.Item.Font.Bold ? Theme.Accent : e.Item.Selected ? Theme.Text : Theme.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Selected == true ? Theme.Text : Theme.Text2;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawLine(pen, 14, y, e.Item.Width - 14, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        var box = new RectangleF(r.X + r.Width / 2f - 8, r.Y + r.Height / 2f - 8, 16, 16);
        using var path = Theme.RoundRect(box, 5);
        using (var fill = Theme.AccentBrush(box, 255, 45f)) g.FillPath(fill, path);
        using var tick = new Pen(Theme.OnAccent, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(tick, new[]
        {
            new PointF(box.X + 4f, box.Y + 8.5f),
            new PointF(box.X + 7f, box.Y + 11.5f),
            new PointF(box.X + 12f, box.Y + 5f),
        });
    }

    private sealed class AuroraColors : ProfessionalColorTable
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
