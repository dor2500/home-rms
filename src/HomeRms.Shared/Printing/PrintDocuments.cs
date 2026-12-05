using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using HomeRms.Shared.Localization;

namespace HomeRms.Shared.Printing;

/// <summary>One page of pixels: 8-bit gray (1 byte per pixel) or sRGB (3 bytes per pixel), top row first.</summary>
public sealed class RasterPage
{
    public RasterPage(int width, int height, bool color, int dpi, byte[]? pixels = null)
    {
        if (width <= 0 || height <= 0 || dpi <= 0) throw new ArgumentException("Bad page size");
        Width = width;
        Height = height;
        Color = color;
        Dpi = dpi;
        Pixels = pixels ?? Enumerable.Repeat((byte)255, width * height * (color ? 3 : 1)).ToArray();
        if (Pixels.Length != width * height * BytesPerPixel) throw new ArgumentException("Pixel buffer size does not match the page");
    }

    public int Width { get; }
    public int Height { get; }
    public bool Color { get; }
    public int Dpi { get; }
    public int BytesPerPixel => Color ? 3 : 1;
    public byte[] Pixels { get; }

    public ReadOnlySpan<byte> Row(int y) => Pixels.AsSpan(y * Width * BytesPerPixel, Width * BytesPerPixel);

    /// <summary>A gray copy (luma, BT.601) for black &amp; white printing.</summary>
    public RasterPage ToGray()
    {
        if (!Color) return this;
        var g = new byte[Width * Height];
        for (int i = 0, j = 0; i < g.Length; i++, j += 3)
            g[i] = (byte)((Pixels[j] * 299 + Pixels[j + 1] * 587 + Pixels[j + 2] * 114) / 1000);
        return new RasterPage(Width, Height, false, Dpi, g);
    }
}

/// <summary>
/// Raster encoders for driverless printing: PWG Raster (PWG 5102.4, "image/pwg-raster") and Apple Raster
/// ("image/urf"). Both use the same per-line run-length scheme: a line-repeat count, then runs of
/// (count &lt;= 127: the next pixel repeated count+1 times) or (count &gt;= 129: 257-count literal pixels).
/// </summary>
public static class RasterEncoder
{
    public const int PwgHeaderSize = 1796;

    public static byte[] EncodePwg(IReadOnlyList<RasterPage> pages, string? mediaName = null, bool duplex = false, bool tumble = false) =>
        EncodePwg(pages, pages.Count, mediaName, duplex, tumble);

    /// <summary>Encodes pages as they are produced (one page in memory at a time).</summary>
    public static byte[] EncodePwg(IEnumerable<RasterPage> pages, int pageCount, string? mediaName = null, bool duplex = false, bool tumble = false)
    {
        if (pageCount <= 0) throw new ArgumentException("No pages");
        using var ms = new MemoryStream();
        ms.Write("RaS2"u8);
        foreach (var p in pages)
        {
            var h = new byte[PwgHeaderSize];
            void S(int at, string text) => Encoding.ASCII.GetBytes(text.Length > 63 ? text[..63] : text).CopyTo(h, at);
            void U(int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(at), v);
            S(0, "PwgRaster");
            U(272, duplex ? 1u : 0u);                                   // Duplex
            U(276, (uint)p.Dpi); U(280, (uint)p.Dpi);                   // HWResolution
            U(340, 1);                                                  // NumCopies (copies go in the IPP request)
            U(352, (uint)Math.Round(p.Width * 72.0 / p.Dpi));           // PageSize (points)
            U(356, (uint)Math.Round(p.Height * 72.0 / p.Dpi));
            U(368, tumble ? 1u : 0u);                                   // Tumble
            U(372, (uint)p.Width); U(376, (uint)p.Height);              // cupsWidth / cupsHeight
            U(384, 8);                                                  // cupsBitsPerColor
            U(388, (uint)(8 * p.BytesPerPixel));                        // cupsBitsPerPixel
            U(392, (uint)(p.Width * p.BytesPerPixel));                  // cupsBytesPerLine
            U(396, 0);                                                  // cupsColorOrder: chunky
            U(400, p.Color ? 19u : 18u);                                // cupsColorSpace: sRGB / sGray
            U(420, (uint)p.BytesPerPixel);                              // cupsNumColors
            U(452, (uint)pageCount);                                    // TotalPageCount
            U(456, 1); U(460, 1);                                       // CrossFeedTransform / FeedTransform
            U(476, (uint)p.Height); U(472, (uint)p.Width);              // ImageBox right / bottom
            if (mediaName is not null) S(1732, mediaName);              // cupsPageSizeName
            ms.Write(h);
            EncodeLines(ms, p);
        }
        return ms.ToArray();
    }

    public static byte[] EncodeUrf(IReadOnlyList<RasterPage> pages, bool duplex = false, bool tumble = false) => EncodeUrf(pages, pages.Count, duplex, tumble);

    public static byte[] EncodeUrf(IEnumerable<RasterPage> pages, int pageCount, bool duplex = false, bool tumble = false)
    {
        if (pageCount <= 0) throw new ArgumentException("No pages");
        using var ms = new MemoryStream();
        ms.Write("UNIRAST\0"u8);
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(four, (uint)pageCount);
        ms.Write(four);
        foreach (var p in pages)
        {
            var h = new byte[32];
            h[0] = (byte)(8 * p.BytesPerPixel);           // bits per pixel
            h[1] = (byte)(p.Color ? 1 : 0);               // colour space: 1 sRGB, 0 sGray
            h[2] = (byte)(duplex ? (tumble ? 2 : 3) : 1); // duplex mode
            h[3] = 4;                                     // quality: normal
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), (uint)p.Width);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(16), (uint)p.Height);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(20), (uint)p.Dpi);
            ms.Write(h);
            EncodeLines(ms, p);
        }
        return ms.ToArray();
    }

    private static void EncodeLines(Stream s, RasterPage p)
    {
        var bpp = p.BytesPerPixel;
        var y = 0;
        while (y < p.Height)
        {
            var row = p.Row(y);
            var repeat = 0;
            while (repeat < 255 && y + repeat + 1 < p.Height && p.Row(y + repeat + 1).SequenceEqual(row)) repeat++;
            s.WriteByte((byte)repeat);
            EncodeRow(s, row, bpp);
            y += repeat + 1;
        }
    }

    private static void EncodeRow(Stream s, ReadOnlySpan<byte> row, int bpp)
    {
        var pixels = row.Length / bpp;
        var x = 0;
        while (x < pixels)
        {
            // run of identical pixels?
            var run = 1;
            while (run < 128 && x + run < pixels && row.Slice((x + run) * bpp, bpp).SequenceEqual(row.Slice(x * bpp, bpp))) run++;
            if (run > 1)
            {
                s.WriteByte((byte)(run - 1));
                s.Write(row.Slice(x * bpp, bpp));
                x += run;
                continue;
            }
            // literal pixels until the next run of 2+
            var start = x;
            var count = 0;
            while (count < 128 && x < pixels)
            {
                if (x + 1 < pixels && row.Slice((x + 1) * bpp, bpp).SequenceEqual(row.Slice(x * bpp, bpp))) break;
                x++;
                count++;
            }
            if (count == 0) { x = start; continue; }
            s.WriteByte((byte)(257 - count));
            s.Write(row.Slice(start * bpp, count * bpp));
        }
    }

    /// <summary>Decodes one page body (tests): the run-length lines back to pixels.</summary>
    public static byte[] DecodeLines(ReadOnlySpan<byte> data, ref int pos, int width, int height, int bpp)
    {
        var outBytes = new byte[width * height * bpp];
        var y = 0;
        while (y < height)
        {
            var repeat = data[pos++] + 1;
            var line = new byte[width * bpp];
            var x = 0;
            while (x < width)
            {
                var c = data[pos++];
                if (c <= 127)
                {
                    var px = data.Slice(pos, bpp);
                    pos += bpp;
                    for (var k = 0; k <= c && x < width; k++, x++) px.CopyTo(line.AsSpan(x * bpp));
                }
                else
                {
                    var n = 257 - c;
                    data.Slice(pos, n * bpp).CopyTo(line.AsSpan(x * bpp));
                    pos += n * bpp;
                    x += n;
                }
            }
            for (var r = 0; r < repeat && y < height; r++, y++) line.CopyTo(outBytes, y * width * bpp);
        }
        return outBytes;
    }
}

/// <summary>
/// A tiny PDF writer (PDF 1.4, no dependencies): pages of filled rectangles and text in the standard Helvetica /
/// Courier fonts (WinAnsi, so Latin-1 text only; other scripts go through the raster path). Used for the test page
/// and for printing plain text to printers that accept PDF.
/// </summary>
public sealed class PdfWriter(double pageWidth = 595.28, double pageHeight = 841.89)
{
    private readonly List<StringBuilder> _pages = [];
    private StringBuilder? _page;

    public double PageWidth { get; } = pageWidth;
    public double PageHeight { get; } = pageHeight;
    public int PageCount => _pages.Count;

    public PdfWriter NewPage()
    {
        _page = new StringBuilder();
        _pages.Add(_page);
        return this;
    }

    private StringBuilder Page => _page ?? NewPage()._page!;
    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Filled rectangle; coordinates from the top-left in points; colour 0–1 RGB.</summary>
    public PdfWriter Rect(double x, double y, double w, double h, double r, double g, double b)
    {
        Page.Append($"{N(r)} {N(g)} {N(b)} rg {N(x)} {N(PageHeight - y - h)} {N(w)} {N(h)} re f\n");
        return this;
    }

    /// <summary>Text with its baseline at (x, y) from the top-left. Mono uses Courier.</summary>
    public PdfWriter Text(double x, double y, string text, double size = 11, bool bold = false, bool mono = false, double gray = 0)
    {
        var font = mono ? "/F3" : bold ? "/F2" : "/F1";
        Page.Append($"BT {N(gray)} g {font} {N(size)} Tf {N(x)} {N(PageHeight - y)} Td ({Escape(text)}) Tj ET\n");
        return this;
    }

    /// <summary>True when the text can be written with the standard fonts (WinAnsi / Latin-1).</summary>
    public static bool CanEncode(string text) => text.All(c => c is '\t' or '\n' or '\r' || (c >= 0x20 && c <= 0xFF));

    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is '(' or ')' or '\\') sb.Append('\\').Append(c);
            else if (c == '\t') sb.Append("    ");
            else if (c < 0x20) continue;
            else if (c > 0xFF) sb.Append('?');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public byte[] ToBytes()
    {
        if (_pages.Count == 0) NewPage();
        var latin1 = Encoding.Latin1;
        using var ms = new MemoryStream();
        var offsets = new List<long>();
        void W(string s) { var b = latin1.GetBytes(s); ms.Write(b); }
        void Obj(string body) { offsets.Add(ms.Position); W($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }

        W("%PDF-1.4\n%âãÏÓ\n");
        // 1 catalog, 2 pages, 3-5 fonts, then (page, content) pairs
        var pageIds = Enumerable.Range(0, _pages.Count).Select(i => 6 + i * 2).ToList();
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj($"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] /Count {_pages.Count} >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>");
        for (var i = 0; i < _pages.Count; i++)
        {
            var content = latin1.GetBytes(_pages[i].ToString());
            Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(PageWidth)} {N(PageHeight)}] /Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R >> >> /Contents {pageIds[i] + 1} 0 R >>");
            offsets.Add(ms.Position);
            W($"{offsets.Count} 0 obj\n<< /Length {content.Length} >>\nstream\n");
            ms.Write(content);
            W("\nendstream\nendobj\n");
        }
        var xref = ms.Position;
        W($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:D10} 00000 n \n");
        W($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    /// <summary>Plain text as a PDF in Courier (long lines wrapped, form feeds start a page). Null when the text is not Latin-1.</summary>
    public static byte[]? FromText(string text, string title, string? mediaName = null)
    {
        if (!CanEncode(text.Replace('\f', '\n'))) return null;
        var (w, h) = MediaNames.PointsOf(mediaName);
        var pdf = new PdfWriter(w, h);
        const double margin = 54, size = 10, lead = 12.5;
        var maxChars = (int)((w - 2 * margin) / (size * 0.6));
        var linesPerPage = (int)((h - 2 * margin - 24) / lead);
        var pageNo = 0;
        foreach (var block in text.Replace("\r\n", "\n").Split('\f'))
        {
            var lines = block.Split('\n').SelectMany(l => Wrap(l.Replace("\t", "    "), maxChars)).ToList();
            for (var start = 0; start == 0 || start < lines.Count; start += linesPerPage)
            {
                pdf.NewPage();
                pageNo++;
                pdf.Text(margin, margin - 18, title, 8, gray: 0.45).Text(w - margin - 40, margin - 18, pageNo.ToString(CultureInfo.InvariantCulture), 8, gray: 0.45);
                var y = margin + 6;
                foreach (var line in lines.Skip(start).Take(linesPerPage))
                {
                    pdf.Text(margin, y, line, size, mono: true);
                    y += lead;
                }
                if (lines.Count == 0) break;
            }
        }
        return pdf.ToBytes();
    }

    private static IEnumerable<string> Wrap(string line, int max)
    {
        if (line.Length <= max) { yield return line; yield break; }
        for (var i = 0; i < line.Length; i += max) yield return line.Substring(i, Math.Min(max, line.Length - i));
    }
}

/// <summary>The Home RMS test page as a PDF: colour bars (CMYK and RGB), a gray ramp, and the printer's name.</summary>
public static class TestPage
{
    /// <summary>Bars printed on the test page: name and sRGB colour.</summary>
    public static readonly IReadOnlyList<(string Name, byte R, byte G, byte B)> Bars =
    [
        ("Cyan", 0, 174, 239), ("Magenta", 236, 0, 140), ("Yellow", 255, 230, 0), ("Black", 20, 20, 20),
        ("Red", 229, 57, 53), ("Green", 67, 160, 71), ("Blue", 30, 99, 214),
    ];

    public static byte[] Pdf(string printerName, DateTime local, bool color = true, string? mediaName = null)
    {
        var (w, h) = MediaNames.PointsOf(mediaName);
        var pdf = new PdfWriter(w, h).NewPage();
        const double m = 56;
        string Safe(string s) => PdfWriter.CanEncode(s) ? s : new string(s.Select(c => c <= 0xFF ? c : '?').ToArray());
        pdf.Rect(0, 0, w, 10, 0.31, 0.27, 0.9);
        pdf.Text(m, m + 20, "Home RMS test page", 26, bold: true);
        pdf.Text(m, m + 44, Safe(printerName), 13, gray: 0.25);
        pdf.Text(m, m + 62, local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + (color ? "  -  color" : "  -  black & white"), 10, gray: 0.45);

        var barW = (w - 2 * m) / Bars.Count;
        for (var i = 0; i < Bars.Count; i++)
        {
            var (name, r, g, b) = Bars[i];
            double R = r / 255.0, G = g / 255.0, B = b / 255.0;
            if (!color) R = G = B = (r * 0.299 + g * 0.587 + b * 0.114) / 255.0;
            pdf.Rect(m + i * barW + 2, m + 96, barW - 4, 150, R, G, B);
            pdf.Text(m + i * barW + 4, m + 262, name, 9, gray: 0.3);
        }
        for (var i = 0; i <= 10; i++)
        {
            var v = 1 - i / 10.0;
            pdf.Rect(m + i * (w - 2 * m) / 11, m + 290, (w - 2 * m) / 11, 40, v, v, v);
            pdf.Text(m + i * (w - 2 * m) / 11 + 4, m + 346, (i * 10).ToString(CultureInfo.InvariantCulture) + "%", 8, gray: 0.4);
        }
        pdf.Rect(m, m + 370, w - 2 * m, 0.6, 0.6, 0.6, 0.6);
        var y = m + 396;
        foreach (var line in new[]
                 {
                     "If every bar above is solid and evenly coloured, the printer and its ink or toner are working.",
                     "Streaks or missing colours usually mean a cartridge is low or the print head needs cleaning.",
                     "Sent by Home RMS over IPP (driverless printing).",
                 })
        {
            pdf.Text(m, y, line, 10.5, gray: 0.2);
            y += 18;
        }
        // Corner marks: the printable area reaches the page edges
        foreach (var (x0, y0) in new[] { (m - 20, m - 20), (w - m + 4, m - 20), (m - 20, h - m + 4), (w - m + 4, h - m + 4) })
            pdf.Rect(x0, y0, 16, 16, 0.31, 0.27, 0.9);
        return pdf.ToBytes();
    }
}

/// <summary>What kind of file the user picked, from its extension.</summary>
public enum PrintSourceKind { Pdf, Jpeg, Png, OtherImage, Text, PostScript, PwgRaster, Urf, Office, Unknown }

/// <summary>How a file gets to the printer.</summary>
public enum PrintRoute
{
    /// <summary>Sent unchanged in <see cref="PrintPlan.Format"/>.</summary>
    AsIs,
    /// <summary>Plain text → built-in PDF (Latin-1 text only).</summary>
    TextToPdf,
    /// <summary>Rendered to pixels (text, images, PDF pages) → <see cref="PrintPlan.Format"/> (PWG / URF raster or JPEG).</summary>
    Raster,
    /// <summary>Cannot be printed from Home RMS; <see cref="PrintPlan.Reason"/> says why and what to do.</summary>
    Unsupported,
}

public sealed record PrintPlan(PrintRoute Route, string? Format, string Description, string? Reason = null)
{
    public bool CanPrint => Route != PrintRoute.Unsupported;
}

/// <summary>Chooses how to send a file to a printer, from the formats it lists in document-format-supported.</summary>
public static class PrintPlanner
{
    public const string Pdf = "application/pdf", Jpeg = "image/jpeg", Pwg = "image/pwg-raster", Urf = "image/urf", PostScript = "application/postscript",
        OctetStream = "application/octet-stream";

    public static PrintSourceKind KindOf(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => PrintSourceKind.Pdf,
        ".jpg" or ".jpeg" or ".jfif" => PrintSourceKind.Jpeg,
        ".png" => PrintSourceKind.Png,
        ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp" or ".heic" => PrintSourceKind.OtherImage,
        ".txt" or ".log" or ".csv" or ".md" or ".ini" or ".json" or ".xml" or ".cfg" or ".conf" or ".ps1" or ".sh" or ".yaml" or ".yml" => PrintSourceKind.Text,
        ".ps" or ".eps" => PrintSourceKind.PostScript,
        ".pwg" => PrintSourceKind.PwgRaster,
        ".urf" => PrintSourceKind.Urf,
        ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".odt" or ".ods" or ".odp" or ".rtf" or ".pages" or ".numbers" => PrintSourceKind.Office,
        _ => PrintSourceKind.Unknown,
    };

    /// <summary>The raster format for this printer: PWG raster, then Apple raster, then JPEG (single page only); null when none.</summary>
    public static string? RasterFormat(IReadOnlyCollection<string> formats, bool multiPage)
    {
        if (formats.Contains(Pwg)) return Pwg;
        if (formats.Contains(Urf)) return Urf;
        if (!multiPage && formats.Contains(Jpeg)) return Jpeg;
        return null;
    }

    /// <summary>
    /// The plan for a file. <paramref name="canRenderPdf"/>: this PC can turn PDF pages into pixels (Windows PDF
    /// renderer); <paramref name="textIsLatin"/>: the text fits the built-in PDF fonts.
    /// </summary>
    public static PrintPlan Plan(PrintSourceKind kind, IReadOnlyCollection<string> formats, bool canRenderPdf = true, bool textIsLatin = true)
    {
        var pdf = formats.Contains(Pdf);
        string? Raster(bool multi) => RasterFormat(formats, multi);
        PrintPlan Ras(string? f, string what) => f is null
            ? new PrintPlan(PrintRoute.Unsupported, null, "", L.T("This printer does not accept a format Home RMS can make (PDF, PWG raster, Apple raster or JPEG). Print it from its own app instead."))
            : new PrintPlan(PrintRoute.Raster, f, L.T("{0}, converted to {1}", what, FormatName(f)));

        switch (kind)
        {
            case PrintSourceKind.Pdf:
                if (pdf) return new PrintPlan(PrintRoute.AsIs, Pdf, L.T("Sent as PDF"));
                return canRenderPdf ? Ras(Raster(true), L.T("PDF pages"))
                    : new PrintPlan(PrintRoute.Unsupported, null, "", L.T("This printer does not accept PDF files and this PC cannot convert them."));
            case PrintSourceKind.Jpeg:
                if (formats.Contains(Jpeg)) return new PrintPlan(PrintRoute.AsIs, Jpeg, L.T("Sent as JPEG"));
                return Ras(Raster(false), L.T("Picture"));
            case PrintSourceKind.Png:
            case PrintSourceKind.OtherImage:
                return Ras(Raster(false), L.T("Picture"));
            case PrintSourceKind.Text:
                if (pdf && textIsLatin) return new PrintPlan(PrintRoute.TextToPdf, Pdf, L.T("Text, converted to PDF"));
                return Ras(Raster(true), L.T("Text"));
            case PrintSourceKind.PostScript:
                return formats.Contains(PostScript)
                    ? new PrintPlan(PrintRoute.AsIs, PostScript, L.T("Sent as PostScript"))
                    : new PrintPlan(PrintRoute.Unsupported, null, "", L.T("This printer does not accept PostScript. Save the file as PDF and print that."));
            case PrintSourceKind.PwgRaster:
                return formats.Contains(Pwg) ? new PrintPlan(PrintRoute.AsIs, Pwg, L.T("Sent as PWG raster")) : new PrintPlan(PrintRoute.Unsupported, null, "", L.T("This printer does not accept PWG raster files."));
            case PrintSourceKind.Urf:
                return formats.Contains(Urf) ? new PrintPlan(PrintRoute.AsIs, Urf, L.T("Sent as Apple raster")) : new PrintPlan(PrintRoute.Unsupported, null, "", L.T("This printer does not accept Apple raster files."));
            case PrintSourceKind.Office:
                return new PrintPlan(PrintRoute.Unsupported, null, "",
                    pdf || Raster(true) is not null
                        ? L.T("Office documents cannot be converted here. Save it as PDF in its app (File > Save as > PDF), then print the PDF.")
                        : L.T("Office documents cannot be converted here. Print it from its own app."));
            default:
                return new PrintPlan(PrintRoute.Unsupported, null, "", L.T("Home RMS cannot print this type of file. Supported: PDF, pictures (JPEG, PNG, BMP, GIF, TIFF) and plain text."));
        }
    }

    public static string FormatName(string mime) => mime switch
    {
        Pdf => "PDF",
        Jpeg => "JPEG",
        Pwg => L.T("PWG raster"),
        Urf => L.T("Apple raster"),
        PostScript => "PostScript",
        _ => mime,
    };

    /// <summary>Raster resolution: 300 dpi when the printer takes it, else the nearest it lists (PWG), or URF "RS" values.</summary>
    public static int RasterDpi(PrinterStatus status, string format)
    {
        IEnumerable<int> list = format == Urf
            ? status.UrfSupported.Where(k => k.StartsWith("RS", StringComparison.Ordinal))
                .SelectMany(k => k[2..].Split('-')).Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
            : status.PwgResolutions;
        var options = list.Where(d => d is >= 72 and <= 1200).Distinct().ToList();
        if (options.Count == 0 || options.Contains(300)) return 300;
        return options.OrderBy(d => Math.Abs(d - 300)).ThenBy(d => d).First();
    }

    /// <summary>True when the raster should be sent in colour (asked for and supported).</summary>
    public static bool RasterColor(PrinterStatus status, string format, bool wantColor)
    {
        if (!wantColor || !status.ColorSupported) return false;
        if (format == Urf && status.UrfSupported.Count > 0) return status.UrfSupported.Any(k => k.StartsWith("SRGB", StringComparison.Ordinal));
        return true;
    }
}
