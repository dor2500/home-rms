using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Printing;

namespace HomeRms.Controller.Services;

/// <summary>A document ready for IPP Print-Job.</summary>
public sealed record PreparedJob(byte[] Data, string Format, string Description, int Pages, string JobName);

/// <summary>
/// Turns files and the test page into something the printer accepts (WPF rendering on the UI thread): PDF and JPEG
/// pass through, plain text becomes a PDF (or raster pages for scripts the standard PDF fonts lack), pictures and PDF
/// pages (Windows' own PDF renderer) become PWG / Apple raster or JPEG pages. Office files are not converted.
/// </summary>
public static class PrintRendering
{
    public const long MaxFileBytes = 100L * 1024 * 1024;
    public const int MaxPages = 60;

    /// <summary>Page size in pixels at <paramref name="dpi"/> for a PWG media name (A4 when unknown).</summary>
    public static (int Width, int Height) PagePixels(string? media, int dpi)
    {
        var (w, h) = MediaNames.PointsOf(media);
        return ((int)Math.Round(w / 72 * dpi), (int)Math.Round(h / 72 * dpi));
    }

    /// <summary>True when the text has Hebrew or Arabic letters (drawn right to left).</summary>
    private static bool ContainsRtl(string text) => text.Any(c => c is >= (char)0x0590 and <= (char)0x08FF);

    private static Typeface Face(string family, bool bold = false) =>
        new(new FontFamily(family), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);

    private static FormattedText Text(string text, double sizePx, Brush brush, bool bold = false, string family = "Segoe UI", FlowDirection flow = FlowDirection.LeftToRight) =>
        new(text, CultureInfo.CurrentUICulture, flow, Face(family, bold), sizePx, brush, 1.0);

    /// <summary>Renders a drawing callback (coordinates in pixels) to a page.</summary>
    private static RasterPage Render(int width, int height, int dpi, bool color, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            draw(dc);
        }
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        return FromBitmap(bmp, dpi, color);
    }

    /// <summary>Pixels of a bitmap as an 8-bit RGB or gray page.</summary>
    public static RasterPage FromBitmap(BitmapSource source, int dpi, bool color)
    {
        var format = color ? PixelFormats.Rgb24 : PixelFormats.Gray8;
        var converted = new FormatConvertedBitmap(source, format, null, 0);
        var bpp = color ? 3 : 1;
        var stride = converted.PixelWidth * bpp;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return new RasterPage(converted.PixelWidth, converted.PixelHeight, color, dpi, pixels);
    }

    public static BitmapSource ToBitmap(RasterPage page) =>
        BitmapSource.Create(page.Width, page.Height, page.Dpi, page.Dpi, page.Color ? PixelFormats.Rgb24 : PixelFormats.Gray8, null, page.Pixels, page.Width * page.BytesPerPixel);

    public static byte[] ToJpeg(RasterPage page, int quality = 90)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(ToBitmap(page)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    // ---------------- Test page ----------------

    /// <summary>The Home RMS test page as pixels (for printers without PDF): the same layout as <see cref="TestPage.Pdf"/>.</summary>
    public static RasterPage RenderTestPage(string printerName, DateTime local, int dpi, bool color, string? media)
    {
        var (w, h) = PagePixels(media, dpi);
        var k = dpi / 72.0; // points → pixels
        return Render(w, h, dpi, color, dc =>
        {
            var m = 56 * k;
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(79, 70, 229)), null, new Rect(0, 0, w, 10 * k));
            dc.DrawText(Text("Home RMS test page", 26 * k, Brushes.Black, bold: true), new Point(m, m));
            dc.DrawText(Text(printerName, 13 * k, new SolidColorBrush(Color.FromRgb(64, 64, 64)), flow: ContainsRtl(printerName) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight),
                new Point(ContainsRtl(printerName) ? w - m : m, m + 30 * k));
            dc.DrawText(Text(local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + (color ? "  -  color" : "  -  black & white"), 10 * k, Brushes.Gray),
                new Point(m, m + 52 * k));
            var barW = (w - 2 * m) / TestPage.Bars.Count;
            for (var i = 0; i < TestPage.Bars.Count; i++)
            {
                var (name, r, g, b) = TestPage.Bars[i];
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(r, g, b)), null, new Rect(m + i * barW + 2 * k, m + 96 * k, barW - 4 * k, 150 * k));
                dc.DrawText(Text(name, 9 * k, Brushes.DimGray), new Point(m + i * barW + 4 * k, m + 252 * k));
            }
            var cell = (w - 2 * m) / 11;
            for (var i = 0; i <= 10; i++)
            {
                var v = (byte)Math.Round(255 * (1 - i / 10.0));
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(v, v, v)), null, new Rect(m + i * cell, m + 290 * k, cell, 40 * k));
                dc.DrawText(Text((i * 10).ToString(CultureInfo.InvariantCulture) + "%", 8 * k, Brushes.Gray), new Point(m + i * cell + 4 * k, m + 336 * k));
            }
            dc.DrawRectangle(Brushes.Silver, null, new Rect(m, m + 370 * k, w - 2 * m, Math.Max(1, 0.6 * k)));
            var y = m + 384 * k;
            foreach (var line in new[]
                     {
                         "If every bar above is solid and evenly coloured, the printer and its ink or toner are working.",
                         "Streaks or missing colours usually mean a cartridge is low or the print head needs cleaning.",
                         "Sent by Home RMS over IPP (driverless printing).",
                     })
            {
                dc.DrawText(Text(line, 10.5 * k, new SolidColorBrush(Color.FromRgb(51, 51, 51))), new Point(m, y));
                y += 18 * k;
            }
            var accent = new SolidColorBrush(Color.FromRgb(79, 70, 229));
            foreach (var (x0, y0) in new[] { (m - 20 * k, m - 20 * k), (w - m + 4 * k, m - 20 * k), (m - 20 * k, h - m + 4 * k), (w - m + 4 * k, h - m + 4 * k) })
                dc.DrawRectangle(accent, null, new Rect(x0, y0, 16 * k, 16 * k));
        });
    }

    // ---------------- Text ----------------

    /// <summary>Plain text as pages of pixels (any script; right-to-left lines are right-aligned). Gray: text needs no colour.</summary>
    public static IEnumerable<RasterPage> RenderText(string text, string title, int dpi, string? media)
    {
        var (w, h) = PagePixels(media, dpi);
        var k = dpi / 72.0;
        var margin = 54 * k;
        var size = 10 * k;
        var lead = 12.5 * k;
        var linesPerPage = Math.Max(1, (int)((h - 2 * margin - 24 * k) / lead));
        var maxWidth = w - 2 * margin;
        var lines = WrapLines(text.Replace("\r\n", "\n").Replace('\f', '\n').Replace("\t", "    "), size, maxWidth).ToList();
        var pages = Math.Max(1, (int)Math.Ceiling(lines.Count / (double)linesPerPage));
        for (var p = 0; p < Math.Min(pages, MaxPages); p++)
        {
            var chunk = lines.Skip(p * linesPerPage).Take(linesPerPage).ToList();
            var pageNo = p + 1;
            yield return Render(w, h, dpi, color: false, dc =>
            {
                dc.DrawText(Text(title, 8 * k, Brushes.Gray), new Point(margin, margin - 24 * k));
                dc.DrawText(Text(pageNo.ToString(CultureInfo.InvariantCulture), 8 * k, Brushes.Gray), new Point(w - margin - 20 * k, margin - 24 * k));
                var y = margin;
                foreach (var line in chunk)
                {
                    var rtl = ContainsRtl(line);
                    var ft = Text(line, size, Brushes.Black, family: "Consolas, Courier New", flow: rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight);
                    dc.DrawText(ft, new Point(rtl ? w - margin : margin, y));
                    y += lead;
                }
            });
        }
    }

    private static IEnumerable<string> WrapLines(string text, double size, double maxWidth)
    {
        var probe = Text("M", size, Brushes.Black, family: "Consolas, Courier New");
        var maxChars = Math.Max(10, (int)(maxWidth / Math.Max(1, probe.WidthIncludingTrailingWhitespace)));
        foreach (var line in text.Split('\n'))
        {
            if (line.Length <= maxChars) { yield return line; continue; }
            for (var i = 0; i < line.Length; i += maxChars) yield return line.Substring(i, Math.Min(maxChars, line.Length - i));
        }
    }

    /// <summary>Reads a text file (UTF-8 with or without BOM, UTF-16 with BOM, else the Windows code page).</summary>
    public static string ReadText(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return new StreamReader(new MemoryStream(bytes), true).ReadToEnd();
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes);
        }
    }

    // ---------------- Pictures ----------------

    public static BitmapSource LoadImage(byte[] bytes)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        img.StreamSource = new MemoryStream(bytes);
        img.EndInit();
        img.Freeze();
        return img;
    }

    /// <summary>A picture fitted to the page (turned when that fits better), with a small margin.</summary>
    public static RasterPage RenderImage(BitmapSource image, int dpi, string? media, bool color)
    {
        var (w, h) = PagePixels(media, dpi);
        var margin = dpi / 4.0;
        var iw = (double)image.PixelWidth;
        var ih = (double)image.PixelHeight;
        var rotate = iw > ih;
        if (rotate) (iw, ih) = (ih, iw);
        var scale = Math.Min((w - 2 * margin) / iw, (h - 2 * margin) / ih);
        var dw = iw * scale;
        var dh = ih * scale;
        return Render(w, h, dpi, color, dc =>
        {
            var rect = new Rect((w - dw) / 2, margin, dw, dh);
            if (rotate)
            {
                dc.PushTransform(new RotateTransform(90, rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
                rect = new Rect(rect.X + (rect.Width - rect.Height) / 2, rect.Y + (rect.Height - rect.Width) / 2, rect.Height, rect.Width);
            }
            dc.DrawImage(image, rect);
            if (rotate) dc.Pop();
        });
    }

    // ---------------- PDF pages (Windows.Data.Pdf) ----------------

    /// <summary>Renders the pages of a PDF with Windows' built-in PDF renderer.</summary>
    public static async Task<IReadOnlyList<BitmapSource>> RenderPdfAsync(string path, int dpi)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        var doc = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
        var list = new List<BitmapSource>();
        for (uint i = 0; i < Math.Min(doc.PageCount, (uint)MaxPages); i++)
        {
            using var page = doc.GetPage(i);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            // Size is in device-independent pixels (1/96 inch)
            var options = new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = (uint)Math.Round(page.Size.Width / 96 * dpi) };
            await page.RenderToStreamAsync(stream, options);
            var bytes = new byte[stream.Size];
            using (var s = stream.AsStreamForRead()) await s.ReadExactlyAsync(bytes);
            list.Add(LoadImage(bytes));
        }
        return list;
    }

    // ---------------- Jobs ----------------

    private static IReadOnlyCollection<string> Formats(PrinterStatus s) => s.DocumentFormats;

    /// <summary>The test page in the best format this printer takes (PDF, else PWG / Apple raster, else JPEG).</summary>
    public static PreparedJob PrepareTestPage(PrinterStatus status, string printerName, bool color)
    {
        var now = DateTime.Now;
        color = color && status.ColorSupported;
        if (Formats(status).Contains(PrintPlanner.Pdf))
            return new PreparedJob(TestPage.Pdf(printerName, now, color, status.MediaDefault), PrintPlanner.Pdf, L.T("Test page (PDF)"), 1, "Home RMS test page");
        var format = PrintPlanner.RasterFormat(Formats(status), multiPage: false)
                     ?? throw new PrinterException(PrinterErrorCode.FormatNotSupported, L.T("This printer does not accept a format Home RMS can make (PDF, PWG raster, Apple raster or JPEG). Print it from its own app instead."));
        var dpi = PrintPlanner.RasterDpi(status, format);
        var rasterColor = PrintPlanner.RasterColor(status, format, color);
        var page = RenderTestPage(printerName, now, dpi, rasterColor, status.MediaDefault);
        var data = Encode(format, [page], 1, status.MediaDefault, null);
        return new PreparedJob(data, format, L.T("Test page ({0})", PrintPlanner.FormatName(format)), 1, "Home RMS test page");
    }

    private static byte[] Encode(string format, IEnumerable<RasterPage> pages, int count, string? media, string? sides)
    {
        var duplex = sides is not null && sides.StartsWith("two-sided", StringComparison.Ordinal);
        var tumble = sides == "two-sided-short-edge";
        return format switch
        {
            PrintPlanner.Pwg => RasterEncoder.EncodePwg(pages, count, MediaForPwg(media), duplex, tumble),
            PrintPlanner.Urf => RasterEncoder.EncodeUrf(pages, count, duplex, tumble),
            PrintPlanner.Jpeg => ToJpeg(pages.First()),
            _ => throw new PrinterException(PrinterErrorCode.FormatNotSupported, format),
        };
    }

    private static string MediaForPwg(string? media) => string.IsNullOrWhiteSpace(media) ? "iso_a4_210x297mm" : media;

    /// <summary>Prepares a file for this printer, or throws <see cref="PrinterException"/> (FormatNotSupported) with the reason to show.</summary>
    public static async Task<PreparedJob> PrepareFileAsync(string path, PrinterStatus status, bool color, string? sides)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new PrinterException(PrinterErrorCode.BadInput, L.T("The file was not found."));
        if (info.Length > MaxFileBytes) throw new PrinterException(PrinterErrorCode.BadInput, L.T("The file is larger than 100 MB."));
        var kind = PrintPlanner.KindOf(path);
        var bytes = await File.ReadAllBytesAsync(path);
        string? text = kind == PrintSourceKind.Text ? ReadText(bytes) : null;
        var plan = PrintPlanner.Plan(kind, Formats(status), canRenderPdf: true, textIsLatin: text is null || PdfWriter.CanEncode(text));
        if (!plan.CanPrint) throw new PrinterException(PrinterErrorCode.FormatNotSupported, plan.Reason ?? L.T("This file cannot be printed here."));
        var name = Path.GetFileName(path);
        var media = status.MediaDefault;
        switch (plan.Route)
        {
            case PrintRoute.AsIs:
                return new PreparedJob(bytes, plan.Format!, plan.Description, 0, name);
            case PrintRoute.TextToPdf:
                return new PreparedJob(PdfWriter.FromText(text!, name, media)!, PrintPlanner.Pdf, plan.Description, 0, name);
        }

        var format = plan.Format!;
        var dpi = PrintPlanner.RasterDpi(status, format);
        var rasterColor = PrintPlanner.RasterColor(status, format, color);
        switch (kind)
        {
            case PrintSourceKind.Text:
            {
                var pages = RenderText(text!, name, dpi, media).ToList();
                return new PreparedJob(Encode(format, pages, pages.Count, media, sides), format, plan.Description, pages.Count, name);
            }
            case PrintSourceKind.Pdf:
            {
                IReadOnlyList<BitmapSource> images;
                try { images = await RenderPdfAsync(path, dpi); }
                catch (Exception ex) { throw new PrinterException(PrinterErrorCode.BadInput, L.T("The PDF could not be opened ({0}). If it has a password, print it from its own app.", ex.Message)); }
                if (images.Count == 0) throw new PrinterException(PrinterErrorCode.BadInput, L.T("The PDF has no pages."));
                var pages = images.Select(i => RenderImage(i, dpi, media, rasterColor));
                return new PreparedJob(Encode(format, pages, images.Count, media, sides), format, plan.Description, images.Count, name);
            }
            default:
            {
                BitmapSource image;
                try { image = LoadImage(bytes); }
                catch (Exception ex) { throw new PrinterException(PrinterErrorCode.BadInput, L.T("The picture could not be read ({0}).", ex.Message)); }
                var page = RenderImage(image, dpi, media, rasterColor);
                return new PreparedJob(Encode(format, [page], 1, media, sides), format, plan.Description, 1, name);
            }
        }
    }
}
