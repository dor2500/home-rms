using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using HomeRms.Shared.Devices;

namespace HomeRms.Shared.Printing;

public enum PrinterErrorCode { Unreachable, Timeout, NotAuthorized, Refused, BadResponse, FormatNotSupported, BadInput, CertificateNotTrusted }

/// <summary>A printer error with a stable code the UI turns into a translated message.</summary>
public sealed class PrinterException(PrinterErrorCode code, string message, short? ippStatus = null, Exception? inner = null) : Exception(message, inner)
{
    public PrinterErrorCode Code { get; } = code;
    public short? IppStatusCode { get; } = ippStatus;
}

/// <summary>Print options sent with Print-Job (only the ones the printer says it supports are sent).</summary>
public sealed record PrintSettings
{
    public int Copies { get; init; } = 1;
    /// <summary>"color", "monochrome" or null (printer default).</summary>
    public string? ColorMode { get; init; }
    /// <summary>"one-sided", "two-sided-long-edge", "two-sided-short-edge" or null (printer default).</summary>
    public string? Sides { get; init; }
    /// <summary>PWG media name ("iso_a4_210x297mm") or null.</summary>
    public string? Media { get; init; }
}

/// <summary>Builds the IPP requests Home RMS sends and reads the answers (pure functions: tested without a printer).</summary>
public static class IppRequests
{
    /// <summary>The printer attributes the printer tab needs.</summary>
    public static readonly IReadOnlyList<string> StatusAttributes =
    [
        "printer-state", "printer-state-reasons", "printer-state-message", "printer-make-and-model", "printer-name", "printer-info",
        "printer-location", "printer-firmware-string-version", "marker-names", "marker-levels", "marker-colors", "marker-types",
        "marker-low-levels", "media-ready", "media-default", "media-col-ready", "printer-input-tray", "queued-job-count",
        "printer-uri-supported", "uri-security-supported", "document-format-supported", "color-supported", "print-color-mode-supported",
        "sides-supported", "copies-supported", "printer-impressions-completed", "pwg-raster-document-resolution-supported", "urf-supported",
    ];

    public static IppMessage GetPrinterAttributes(string printerUri, string? user, int requestId = 1)
    {
        var m = IppMessage.Request(IppOperation.GetPrinterAttributes, printerUri, user, requestId);
        m.Operation.Attributes.Add(new IppAttribute("requested-attributes", StatusAttributes.Select(IppValue.Keyword)));
        return m;
    }

    public static IppMessage GetJobs(string printerUri, string? user, bool myJobs, bool completed, int requestId = 1)
    {
        var m = IppMessage.Request(IppOperation.GetJobs, printerUri, user, requestId);
        m.Operation.Add("limit", IppValue.Int(50));
        m.Operation.Add("which-jobs", IppValue.Keyword(completed ? "completed" : "not-completed"));
        m.Operation.Add("my-jobs", IppValue.Bool(myJobs));
        m.Operation.Attributes.Add(new IppAttribute("requested-attributes",
            new[] { "job-id", "job-name", "job-originating-user-name", "job-state", "job-impressions", "job-media-sheets-completed", "time-at-creation" }.Select(IppValue.Keyword)));
        return m;
    }

    public static IppMessage CancelJob(string printerUri, string? user, int jobId, int requestId = 1)
    {
        if (jobId <= 0) throw new PrinterException(PrinterErrorCode.BadInput, "Invalid job id");
        var m = IppMessage.Request(IppOperation.CancelJob, printerUri, user, requestId);
        m.Operation.Add("job-id", IppValue.Int(jobId));
        return m;
    }

    /// <summary>Print-Job with the document after the attributes. Only supported options are sent (an unsupported one can make a printer refuse the job).</summary>
    public static IppMessage PrintJob(string printerUri, string? user, string jobName, string format, byte[] document, PrintSettings settings, PrinterStatus? caps, int requestId = 1)
    {
        if (string.IsNullOrWhiteSpace(format) || !format.Contains('/')) throw new PrinterException(PrinterErrorCode.BadInput, "Invalid document format");
        var m = IppMessage.Request(IppOperation.PrintJob, printerUri, user, requestId);
        var name = string.IsNullOrWhiteSpace(jobName) ? "Home RMS" : jobName.Trim();
        if (name.Length > 200) name = name[..200];
        m.Operation.Add("job-name", IppValue.Name(name));
        m.Operation.Add("document-format", IppValue.Mime(format));
        var job = m.Group(IppTag.JobGroup);
        var maxCopies = caps?.MaxCopies ?? 1;
        var copies = Math.Clamp(settings.Copies, 1, Math.Max(1, Math.Min(999, maxCopies)));
        if (copies > 1) job.Add("copies", IppValue.Int(copies));
        if (settings.ColorMode is { } cm && (caps is null || cm == "monochrome" || caps.ColorSupported)) job.Add("print-color-mode", IppValue.Keyword(cm));
        if (settings.Sides is { } sides && (caps is null || caps.SidesSupported.Contains(sides))) job.Add("sides", IppValue.Keyword(sides));
        if (settings.Media is { } media) job.Add("media", IppValue.Keyword(media));
        if (job.Attributes.Count == 0) m.Groups.Remove(job);
        m.Data = document;
        return m;
    }

    // ---------------- Answers ----------------

    /// <summary>Reads a Get-Printer-Attributes answer into a <see cref="PrinterStatus"/>.</summary>
    public static PrinterStatus ParseStatus(IppMessage response, string? printerUri = null)
    {
        var p = response.GroupsOf(IppTag.PrinterGroup).FirstOrDefault() ?? new IppGroup(IppTag.PrinterGroup);
        string? Str(string n) => p[n]?.Strings.FirstOrDefault() is { Length: > 0 } s ? s : null;
        IReadOnlyList<string> Strs(string n) => p[n]?.Strings.ToList() ?? [];
        int? Int(string n) => p[n]?.Ints.Cast<int?>().FirstOrDefault();

        var state = Int("printer-state") switch
        {
            3 => PrinterState.Idle,
            4 => PrinterState.Printing,
            5 => PrinterState.Stopped,
            _ => PrinterState.Unknown,
        };

        // Supplies: parallel arrays
        var names = Strs("marker-names");
        var levels = p["marker-levels"]?.Ints.ToList() ?? [];
        var colors = Strs("marker-colors");
        var types = Strs("marker-types");
        var lows = p["marker-low-levels"]?.Ints.ToList() ?? [];
        var supplies = new List<PrinterSupply>();
        for (var i = 0; i < Math.Max(names.Count, levels.Count); i++)
        {
            var low = i < lows.Count && lows[i] is > 0 and < 100 ? Math.Max(lows[i], PrinterSupply.DefaultLowLevel) : PrinterSupply.DefaultLowLevel;
            supplies.Add(new PrinterSupply(i < names.Count ? names[i] : $"Supply {i + 1}", i < colors.Count ? colors[i] : null,
                i < types.Count ? types[i] : "", i < levels.Count ? levels[i] : -2, low));
        }

        // Trays: printer-input-tray (PWG 5100.13), else media-col-ready sources
        var trays = new List<PrinterTray>();
        foreach (var v in p["printer-input-tray"]?.Values ?? [])
        {
            if (v.AsString is not { } text) continue;
            var t = ParseInputTray(text);
            if (t is not null) trays.Add(t);
        }
        if (trays.Count == 0)
        {
            foreach (var v in p["media-col-ready"]?.Values ?? [])
            {
                if (v.Value is not IppCollection col) continue;
                var source = col["media-source"]?.Strings.FirstOrDefault() ?? "";
                var size = col["media-size-name"]?.Strings.FirstOrDefault() ?? MediaNames.FromCollection(col["media-size"]?.Values.FirstOrDefault().Value as IppCollection);
                if (source.Length == 0 && size is null) continue;
                trays.Add(new PrinterTray(source.Length > 0 ? MediaNames.SourceName(source) : MediaNames.Display(size), size is null ? null : MediaNames.Display(size), -2, -2));
            }
        }

        var formats = Strs("document-format-supported");
        var colorModes = Strs("print-color-mode-supported");
        var colorSupported = p["color-supported"]?.Values.FirstOrDefault().Value is true || colorModes.Contains("color");
        var copies = p["copies-supported"]?.Values.Select(v => v.Value).OfType<IppRange>().FirstOrDefault();
        var uris = Strs("printer-uri-supported");
        var resolutions = p["pwg-raster-document-resolution-supported"]?.Values.Select(v => v.Value).OfType<IppResolution>().Select(r => r.Dpi).Distinct().ToList() ?? [];
        var impressions = Int("printer-impressions-completed");

        return new PrinterStatus
        {
            Source = PrinterStatusSource.Ipp,
            State = state,
            Reasons = PrinterReasons.Parse(Strs("printer-state-reasons")),
            MakeAndModel = Str("printer-make-and-model"),
            Name = Str("printer-info") ?? Str("printer-name"),
            Location = Str("printer-location"),
            Firmware = Str("printer-firmware-string-version"),
            Supplies = supplies,
            Trays = trays,
            MediaReady = Strs("media-ready"),
            MediaDefault = Str("media-default"),
            QueuedJobs = Int("queued-job-count"),
            PageCount = impressions,
            DocumentFormats = formats,
            ColorSupported = colorSupported,
            SidesSupported = Strs("sides-supported"),
            MaxCopies = copies is { } c ? Math.Max(1, c.Upper) : 1,
            PrinterUri = printerUri ?? uris.FirstOrDefault(),
            PrinterUris = uris,
            PwgResolutions = resolutions,
            UrfSupported = Strs("urf-supported"),
        };
    }

    /// <summary>
    /// "type=sheetFeedAutoRemovableTray;mediafeed=11690;mediaxfeed=8268;maxcapacity=250;level=-2;status=0;name=Tray\ 1;"
    /// → a tray (PWG 5100.13 printer-input-tray; backslash escapes ';' / '=' / '\' in values).
    /// </summary>
    public static PrinterTray? ParseInputTray(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var key = new System.Text.StringBuilder();
        var val = new System.Text.StringBuilder();
        var inValue = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\\' && i + 1 < text.Length) { (inValue ? val : key).Append(text[++i]); continue; }
            if (!inValue && ch == '=') { inValue = true; continue; }
            if (ch == ';')
            {
                if (key.Length > 0) values[key.ToString().Trim()] = val.ToString();
                key.Clear(); val.Clear(); inValue = false;
                continue;
            }
            (inValue ? val : key).Append(ch);
        }
        if (key.Length > 0) values[key.ToString().Trim()] = val.ToString();
        if (values.Count == 0) return null;
        int I(string k) => values.TryGetValue(k, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -2;
        var name = values.GetValueOrDefault("name") is { Length: > 0 } nm ? nm : values.GetValueOrDefault("type") ?? "Tray";
        // mediafeed / mediaxfeed are in 1/10000 inch: give a paper size name when they match a known one
        var media = MediaNames.FromDimensions(I("mediaxfeed"), I("mediafeed"), 10000.0 / 25.4);
        return new PrinterTray(name, media, I("level"), I("maxcapacity"));
    }

    /// <summary>Get-Jobs answer → jobs (one job group each).</summary>
    public static IReadOnlyList<PrintJobInfo> ParseJobs(IppMessage response)
    {
        var list = new List<PrintJobInfo>();
        foreach (var g in response.GroupsOf(IppTag.JobGroup))
        {
            var id = g["job-id"]?.Ints.FirstOrDefault() ?? 0;
            if (id <= 0) continue;
            var state = (g["job-state"]?.Ints.FirstOrDefault() ?? 0) switch
            {
                3 => "pending", 4 => "pending-held", 5 => "processing", 6 => "processing-stopped",
                7 => "canceled", 8 => "aborted", 9 => "completed", _ => "unknown",
            };
            var pages = g["job-impressions"]?.Ints.Cast<int?>().FirstOrDefault() ?? g["job-media-sheets-completed"]?.Ints.Cast<int?>().FirstOrDefault();
            DateTime? created = g["time-at-creation"]?.Ints.Cast<int?>().FirstOrDefault() is { } t and > 1_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime : null;
            list.Add(new PrintJobInfo(id, g["job-name"]?.Strings.FirstOrDefault() ?? "", g["job-originating-user-name"]?.Strings.FirstOrDefault() ?? "", state, pages, created));
        }
        return list;
    }

    /// <summary>Plain-language error for a refused request.</summary>
    public static PrinterException ErrorFor(IppMessage response)
    {
        var msg = response.Find("status-message")?.Strings.FirstOrDefault();
        var code = response.Code switch
        {
            IppStatus.Forbidden or IppStatus.NotAuthenticated or IppStatus.NotAuthorized => PrinterErrorCode.NotAuthorized,
            IppStatus.DocumentFormatNotSupported => PrinterErrorCode.FormatNotSupported,
            _ => PrinterErrorCode.Refused,
        };
        return new PrinterException(code, $"IPP status 0x{response.Code:X4}{(msg is null ? "" : ": " + msg)}", response.Code);
    }
}

/// <summary>PWG media names ("iso_a4_210x297mm") for display and from sizes.</summary>
public static class MediaNames
{
    private static readonly (string Pwg, double W, double H)[] Known =
    [
        ("iso_a4_210x297mm", 210, 297), ("na_letter_8.5x11in", 215.9, 279.4), ("na_legal_8.5x14in", 215.9, 355.6),
        ("iso_a5_148x210mm", 148, 210), ("iso_a3_297x420mm", 297, 420), ("na_index-4x6_4x6in", 101.6, 152.4),
        ("iso_a6_105x148mm", 105, 148), ("na_number-10_4.125x9.5in", 104.8, 241.3), ("iso_dl_110x220mm", 110, 220),
    ];

    /// <summary>"iso_a4_210x297mm" → "A4", "na_letter_8.5x11in" → "Letter", others → the middle part.</summary>
    public static string Display(string? pwg)
    {
        if (string.IsNullOrWhiteSpace(pwg)) return "";
        var parts = pwg.Split('_');
        if (parts.Length < 3) return pwg;
        var n = parts[1];
        return n switch
        {
            "a3" or "a4" or "a5" or "a6" => n.ToUpperInvariant(),
            "letter" => "Letter",
            "legal" => "Legal",
            "index-4x6" => "4×6",
            "number-10" => "#10",
            "dl" => "DL",
            _ => n,
        };
    }

    /// <summary>A media-size collection (x/y-dimension in 1/100 mm) → the PWG name of a known size.</summary>
    public static string? FromCollection(IppCollection? size)
    {
        if (size is null) return null;
        var x = size["x-dimension"]?.Ints.FirstOrDefault() ?? 0;
        var y = size["y-dimension"]?.Ints.FirstOrDefault() ?? 0;
        return FromDimensions(x, y, 100);
    }

    /// <summary>A size in some unit (per mm) → the PWG name of a known size (±2 mm), else null.</summary>
    public static string? FromDimensions(int x, int y, double unitsPerMm)
    {
        if (x <= 0 || y <= 0) return null;
        var w = Math.Min(x, y) / unitsPerMm;
        var h = Math.Max(x, y) / unitsPerMm;
        return Known.FirstOrDefault(k => Math.Abs(k.W - w) <= 2 && Math.Abs(k.H - h) <= 2).Pwg;
    }

    /// <summary>Page size in points (1/72 inch) for a PWG name; A4 when unknown.</summary>
    public static (double Width, double Height) PointsOf(string? pwg)
    {
        var k = Known.FirstOrDefault(k => string.Equals(k.Pwg, pwg, StringComparison.OrdinalIgnoreCase));
        if (k.Pwg is null) k = Known[0];
        return (k.W / 25.4 * 72, k.H / 25.4 * 72);
    }

    /// <summary>"tray-1" → "Tray 1", "main" → "Main tray", "manual" → "Manual feed"…</summary>
    public static string SourceName(string source) => source switch
    {
        "main" => "Main tray",
        "manual" => "Manual feed",
        "by-pass-tray" => "Bypass tray",
        "auto" => "Automatic",
        _ when source.StartsWith("tray-", StringComparison.Ordinal) => "Tray " + source[5..],
        _ => source,
    };
}

/// <summary>
/// IPP client (RFC 8010 / 8011 over HTTP POST, application/ipp). ipp:// is sent as http://host:631/…, ipps:// as https.
/// Like the Home Assistant client it never switches off TLS validation: a self-signed printer certificate is accepted
/// only when it is exactly a certificate the user already trusted for that host (any port: printers use one
/// certificate for their web page and IPP).
/// </summary>
public sealed class IppClient : IDisposable
{
    private readonly HttpClient _http;
    private int _requestId;

    public IppClient(Uri printerUri, string? userName = null, IEnumerable<PinnedCertificate>? pins = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        if (printerUri.Scheme is not ("ipp" or "ipps" or "http" or "https")) throw new PrinterException(PrinterErrorCode.BadInput, "Not an IPP address");
        PrinterUri = printerUri;
        HttpUri = ToHttp(printerUri);
        UserName = string.IsNullOrWhiteSpace(userName) ? DefaultUserName : userName.Trim();
        var pinList = pins?.ToList() ?? [];
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (cert is null || request.RequestUri is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
                var sha = CertificatePinning.Sha256(cert.RawData);
                var host = request.RequestUri.IdnHost.Trim('[', ']');
                return pinList.Any(p => p.Origin.StartsWith(host.ToLowerInvariant() + ":", StringComparison.OrdinalIgnoreCase) && CertificatePinning.FingerprintsEqual(p.Sha256, sha));
            },
        })
        { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
    }

    /// <summary>The user name sent as requesting-user-name (jobs of this name are "mine").</summary>
    public static string DefaultUserName => string.IsNullOrWhiteSpace(Environment.UserName) ? "HomeRMS" : Environment.UserName;

    public Uri PrinterUri { get; }
    public Uri HttpUri { get; }
    public string UserName { get; }

    /// <summary>ipp://host/ipp/print → http://host:631/ipp/print; ipps → https (port 631 unless given).</summary>
    public static Uri ToHttp(Uri ipp)
    {
        if (ipp.Scheme is "http" or "https") return ipp;
        var b = new UriBuilder(ipp) { Scheme = ipp.Scheme == "ipps" ? "https" : "http" };
        if (ipp.IsDefaultPort || ipp.Port <= 0) b.Port = 631;
        return b.Uri;
    }

    /// <summary>Common printer paths, most likely first (IPP Everywhere / AirPrint printers use /ipp/print).</summary>
    public static readonly IReadOnlyList<string> CommonPaths = ["/ipp/print", "/ipp/printer", "/ipp", "/printer", "/"];

    public async Task<IppMessage> SendAsync(IppMessage request, CancellationToken ct = default)
    {
        request.RequestId = Interlocked.Increment(ref _requestId);
        var body = request.Encode();
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        using var http = new HttpRequestMessage(HttpMethod.Post, HttpUri) { Content = content };
        http.Headers.ExpectContinue = false;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(http, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PrinterException(PrinterErrorCode.Timeout, "The printer did not answer in time", null, ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new PrinterException(PrinterErrorCode.CertificateNotTrusted, "The printer's certificate is not trusted", null, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PrinterException(PrinterErrorCode.Unreachable, ex.Message, null, ex);
        }
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new PrinterException(PrinterErrorCode.NotAuthorized, $"HTTP {(int)response.StatusCode}");
            if (!response.IsSuccessStatusCode) throw new PrinterException(PrinterErrorCode.BadResponse, $"HTTP {(int)response.StatusCode}");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            try { return IppMessage.Decode(bytes); }
            catch (IppFormatException ex) { throw new PrinterException(PrinterErrorCode.BadResponse, "Unreadable IPP answer: " + ex.Message, null, ex); }
        }
    }

    private async Task<IppMessage> SendOkAsync(IppMessage request, CancellationToken ct)
    {
        var r = await SendAsync(request, ct).ConfigureAwait(false);
        if (!IppStatus.IsSuccess(r.Code)) throw IppRequests.ErrorFor(r);
        return r;
    }

    public async Task<PrinterStatus> GetStatusAsync(CancellationToken ct = default) =>
        IppRequests.ParseStatus(await SendOkAsync(IppRequests.GetPrinterAttributes(PrinterUri.AbsoluteUri, UserName), ct).ConfigureAwait(false), PrinterUri.AbsoluteUri);

    public async Task<IReadOnlyList<PrintJobInfo>> GetJobsAsync(bool myJobs = false, bool completed = false, CancellationToken ct = default) =>
        IppRequests.ParseJobs(await SendOkAsync(IppRequests.GetJobs(PrinterUri.AbsoluteUri, UserName, myJobs, completed), ct).ConfigureAwait(false));

    public Task CancelJobAsync(int jobId, CancellationToken ct = default) =>
        SendOkAsync(IppRequests.CancelJob(PrinterUri.AbsoluteUri, UserName, jobId), ct);

    /// <summary>Cancels every unfinished job of this user; returns how many were cancelled.</summary>
    public async Task<int> CancelMyJobsAsync(CancellationToken ct = default)
    {
        var jobs = await GetJobsAsync(myJobs: true, ct: ct).ConfigureAwait(false);
        var count = 0;
        // my-jobs is advisory on some printers: only jobs that carry this user's name are touched
        foreach (var job in jobs.Where(j => j.IsActive && j.IsMine(UserName)))
        {
            await CancelJobAsync(job.Id, ct).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    /// <summary>Sends a document with Print-Job; returns the job id.</summary>
    public async Task<int> PrintAsync(byte[] document, string format, PrintSettings settings, string jobName, PrinterStatus? caps = null, CancellationToken ct = default)
    {
        var r = await SendOkAsync(IppRequests.PrintJob(PrinterUri.AbsoluteUri, UserName, jobName, format, document, settings, caps), ct).ConfigureAwait(false);
        return r.Find("job-id")?.Ints.FirstOrDefault() ?? 0;
    }

    /// <summary>
    /// Finds the printer's IPP address: each common path on ipp:// (port 631) then ipps://, with a read-only
    /// Get-Printer-Attributes. Returns null when nothing answers like a printer.
    /// </summary>
    public static async Task<IppClient?> FindAsync(string host, IEnumerable<PinnedCertificate>? pins = null, int port = 631, TimeSpan? timeout = null,
        HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        if (!await NetworkDeviceDiscovery.PortOpenAsync(host, port, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false)) return null;
        foreach (var scheme in new[] { "ipp", "ipps" })
        {
            foreach (var path in CommonPaths)
            {
                var client = new IppClient(new Uri($"{scheme}://{h}:{port}{path}"), null, pins, handler, timeout ?? TimeSpan.FromSeconds(4));
                try
                {
                    var r = await client.SendAsync(IppRequests.GetPrinterAttributes(client.PrinterUri.AbsoluteUri, client.UserName), ct).ConfigureAwait(false);
                    if (IppStatus.IsSuccess(r.Code) && r.GroupsOf(IppTag.PrinterGroup).Any()) return client;
                }
                catch (PrinterException ex) when (ex.Code is PrinterErrorCode.Unreachable or PrinterErrorCode.CertificateNotTrusted)
                {
                    client.Dispose();
                    break; // this scheme does not work on this port: try the next scheme
                }
                catch (PrinterException)
                {
                    // wrong path: try the next
                }
                client.Dispose();
            }
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
