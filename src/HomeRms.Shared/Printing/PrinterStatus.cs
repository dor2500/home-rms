using System.Globalization;
using System.Text.RegularExpressions;
using HomeRms.Shared.Localization;

namespace HomeRms.Shared.Printing;

/// <summary>What the printer is doing (IPP printer-state / host-resources hrPrinterStatus).</summary>
public enum PrinterState { Unknown, Idle, Printing, Stopped, WarmingUp }

/// <summary>How serious a printer-state reason is (the IPP keyword suffix: -error, -warning, -report).</summary>
public enum ReasonSeverity { Info, Warning, Error }

/// <summary>Where a status came from.</summary>
public enum PrinterStatusSource { Ipp, Snmp, Sample }

/// <summary>How full a supply is, for the gauge colour and alerts.</summary>
public enum SupplyCondition { Ok, Low, Empty, Unknown }

/// <summary>One printer-state reason ("media-jam-error") with its plain-language text.</summary>
public sealed record PrinterReason(string Keyword, ReasonSeverity Severity)
{
    /// <summary>The keyword without its -error / -warning / -report suffix.</summary>
    public string Base => PrinterReasons.StripSuffix(Keyword);
    public string Text => PrinterReasons.Describe(Keyword);
}

/// <summary>
/// One ink / toner / drum / waste supply. <see cref="Level"/> is a percentage 0–100, or the Printer-MIB / IPP
/// special values: -1 other / unavailable, -2 unknown, -3 "some remaining" (shown as OK, not as a number).
/// </summary>
public sealed record PrinterSupply(string Name, string? Color, string Type, int Level, int LowLevel = PrinterSupply.DefaultLowLevel)
{
    /// <summary>At or below this the supply counts as low (unless the printer says otherwise).</summary>
    public const int DefaultLowLevel = 15;

    public bool HasPercent => Level is >= 0 and <= 100;

    /// <summary>The number shown in the gauge (0 when not measurable).</summary>
    public int Percent => HasPercent ? Level : 0;

    /// <summary>Waste toner / waste ink boxes fill up instead of running out: their level is not a remaining amount.</summary>
    public bool IsWaste => Type.Contains("waste", StringComparison.OrdinalIgnoreCase);

    public SupplyCondition Condition => Level switch
    {
        -3 => SupplyCondition.Ok,
        < 0 or > 100 => SupplyCondition.Unknown,
        _ when IsWaste => SupplyCondition.Ok,
        0 => SupplyCondition.Empty,
        _ when Level <= Math.Max(1, LowLevel) => SupplyCondition.Low,
        _ => SupplyCondition.Ok,
    };

    /// <summary>"45%", "Some left" (the printer only says some remains), "Unknown".</summary>
    public string LevelText => Level switch
    {
        -3 => L.T("Some left"),
        < 0 or > 100 => L.T("Unknown"),
        _ => Level.ToString(CultureInfo.InvariantCulture) + "%",
    };

    /// <summary>The colour as #RRGGBB: the printer's own value, else guessed from the name ("Cyan toner"), else null.</summary>
    public string? DisplayColor => PrinterColors.Normalize(Color) ?? PrinterColors.FromName(Name);
}

/// <summary>A paper tray (input).</summary>
public sealed record PrinterTray(string Name, string? Media, int Level, int MaxCapacity, bool Missing = false)
{
    /// <summary>Percentage of paper left, or null when the printer does not measure it (-2 unknown, -3 some remaining).</summary>
    public int? Percent => Level >= 0 && MaxCapacity > 0 ? Math.Clamp((int)Math.Round(Level * 100.0 / MaxCapacity), 0, 100) : null;

    public bool IsEmpty => Level == 0;

    public string LevelText => Missing ? L.T("Missing") : Level switch
    {
        0 => L.T("Empty"),
        -3 => L.T("Paper loaded"),
        _ when Percent is { } p => p.ToString(CultureInfo.InvariantCulture) + "%",
        _ => L.T("Unknown"),
    };
}

/// <summary>A job in the printer's queue (IPP Get-Jobs).</summary>
public sealed record PrintJobInfo(int Id, string Name, string User, string State, int? Pages = null, DateTime? CreatedUtc = null)
{
    /// <summary>True when the job belongs to <paramref name="userName"/> (the IPP requesting-user-name of this PC).</summary>
    public bool IsMine(string userName) => string.Equals(User, userName, StringComparison.OrdinalIgnoreCase);

    public bool IsActive => State is "pending" or "pending-held" or "processing" or "processing-stopped";

    public string StateText => State switch
    {
        "pending" => L.T("Waiting"),
        "pending-held" => L.T("Held"),
        "processing" => L.T("Printing"),
        "processing-stopped" => L.T("Stopped"),
        "canceled" => L.T("Cancelled"),
        "aborted" => L.T("Failed"),
        "completed" => L.T("Done"),
        _ => State,
    };
}

/// <summary>Everything the printer tab shows, from IPP (preferred) or SNMP.</summary>
public sealed class PrinterStatus
{
    public PrinterStatusSource Source { get; init; }
    public PrinterState State { get; init; }
    public IReadOnlyList<PrinterReason> Reasons { get; init; } = [];
    /// <summary>The printer's own alert texts (SNMP prtAlertDescription), shown as they are.</summary>
    public IReadOnlyList<string> Alerts { get; init; } = [];
    public string? MakeAndModel { get; init; }
    public string? Name { get; init; }
    public string? Location { get; init; }
    public string? Firmware { get; init; }
    public IReadOnlyList<PrinterSupply> Supplies { get; init; } = [];
    public IReadOnlyList<PrinterTray> Trays { get; init; } = [];
    /// <summary>Media loaded, as PWG names ("iso_a4_210x297mm").</summary>
    public IReadOnlyList<string> MediaReady { get; init; } = [];
    public string? MediaDefault { get; init; }
    public int? QueuedJobs { get; init; }
    /// <summary>Pages (impressions) printed over the printer's life.</summary>
    public long? PageCount { get; init; }
    public IReadOnlyList<string> DocumentFormats { get; init; } = [];
    public bool ColorSupported { get; init; }
    public IReadOnlyList<string> SidesSupported { get; init; } = [];
    public int MaxCopies { get; init; } = 1;
    /// <summary>The ipp:// or ipps:// address that answered.</summary>
    public string? PrinterUri { get; init; }
    public IReadOnlyList<string> PrinterUris { get; init; } = [];
    /// <summary>PWG raster resolutions (dpi) the printer accepts.</summary>
    public IReadOnlyList<int> PwgResolutions { get; init; } = [];
    /// <summary>Apple raster (URF) capability keywords ("W8", "SRGB24", "RS300-600", "DM1").</summary>
    public IReadOnlyList<string> UrfSupported { get; init; } = [];
    public DateTime CheckedUtc { get; init; } = DateTime.UtcNow;

    public bool SupportsDuplex => SidesSupported.Any(s => s.StartsWith("two-sided", StringComparison.Ordinal));
    public bool AcceptsJobs => PrinterUri is not null;

    /// <summary>The most serious reason, if any.</summary>
    public ReasonSeverity? WorstSeverity => Reasons.Count == 0 ? null : Reasons.Max(r => r.Severity);

    /// <summary>"Ready", "Printing", "Stopped"… (shown big on the printer tab).</summary>
    public string StateText => State switch
    {
        PrinterState.Idle => Reasons.Any(r => r.Severity == ReasonSeverity.Error) ? L.T("Needs attention") : L.T("Ready"),
        PrinterState.Printing => L.T("Printing"),
        PrinterState.Stopped => L.T("Stopped"),
        PrinterState.WarmingUp => L.T("Warming up"),
        _ => L.T("Status unknown"),
    };

    /// <summary>A short one-line summary for the result panel and the activity log.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { StateText };
            parts.AddRange(Reasons.Where(r => r.Severity != ReasonSeverity.Info).Select(r => r.Text));
            if (Supplies.Count > 0)
                parts.Add(string.Join(", ", Supplies.Where(s => !s.IsWaste).Select(s => $"{PrinterColors.ShortName(s)} {s.LevelText}")));
            if (QueuedJobs is { } q) parts.Add(L.T("{0} job(s) in the queue", q));
            if (PageCount is { } pc) parts.Add(L.T("{0} pages printed", pc.ToString("N0", CultureInfo.CurrentCulture)));
            return string.Join(" · ", parts.Where(p => p.Length > 0));
        }
    }
}

/// <summary>Plain-language texts for IPP printer-state-reasons keywords and the SNMP error bits.</summary>
public static class PrinterReasons
{
    private static readonly string[] Suffixes = ["-error", "-warning", "-report"];

    public static string StripSuffix(string keyword)
    {
        foreach (var s in Suffixes)
            if (keyword.EndsWith(s, StringComparison.Ordinal)) return keyword[..^s.Length];
        return keyword;
    }

    /// <summary>
    /// Severity from the suffix; keywords without one (RFC 8011 says "error") are read by meaning instead, because many
    /// printers send "media-low" or "toner-low" without a suffix: "low" / "almost" / "near" are warnings.
    /// </summary>
    public static ReasonSeverity SeverityOf(string keyword)
    {
        if (keyword.EndsWith("-error", StringComparison.Ordinal)) return ReasonSeverity.Error;
        if (keyword.EndsWith("-warning", StringComparison.Ordinal)) return ReasonSeverity.Warning;
        if (keyword.EndsWith("-report", StringComparison.Ordinal)) return ReasonSeverity.Info;
        var b = StripSuffix(keyword);
        if (b.EndsWith("-low", StringComparison.Ordinal) || b.Contains("almost", StringComparison.Ordinal) || b.Contains("near", StringComparison.Ordinal)
            || b is "moving-to-paused" or "connecting-to-device" or "cups-waiting-for-job-completed" or "identify-printer-requested" or "power-save")
            return ReasonSeverity.Warning;
        if (b is "paused" or "offline" or "shutdown") return ReasonSeverity.Error;
        return ReasonSeverity.Error;
    }

    /// <summary>Parses printer-state-reasons ("none" dropped, duplicates removed, most serious first).</summary>
    public static IReadOnlyList<PrinterReason> Parse(IEnumerable<string> keywords) =>
    [
        .. keywords.Select(k => k.Trim()).Where(k => k.Length > 0 && k != "none").Distinct(StringComparer.Ordinal)
            .Select(k => new PrinterReason(k, SeverityOf(k))).OrderByDescending(r => r.Severity),
    ];

    public static string Describe(string keyword)
    {
        var b = StripSuffix(keyword);
        return b switch
        {
            "media-empty" or "media-needed" => L.T("Out of paper"),
            "media-low" => L.T("Paper is running low"),
            "media-jam" or "jam" => L.T("Paper jam"),
            "input-tray-missing" => L.T("A paper tray is missing"),
            "output-tray-missing" => L.T("The output tray is missing"),
            "output-area-full" => L.T("The output tray is full"),
            "output-area-almost-full" => L.T("The output tray is almost full"),
            "toner-low" => L.T("Toner is low"),
            "toner-empty" => L.T("Toner is empty"),
            "marker-supply-low" => L.T("Ink or toner is low"),
            "marker-supply-empty" => L.T("Ink or toner is empty"),
            "marker-supply-missing" => L.T("An ink cartridge or toner is missing"),
            "marker-waste-almost-full" => L.T("The waste ink / toner box is almost full"),
            "marker-waste-full" => L.T("The waste ink / toner box is full"),
            "developer-low" or "developer-empty" => L.T("The developer unit needs replacing"),
            "opc-near-eol" or "opc-life-over" => L.T("The drum unit needs replacing"),
            "fuser-over-temp" or "fuser-under-temp" => L.T("The fuser temperature is out of range"),
            "door-open" or "cover-open" or "interlock-open" => L.T("A door or cover is open"),
            "paused" => L.T("Paused"),
            "moving-to-paused" => L.T("Pausing"),
            "offline" => L.T("Offline"),
            "shutdown" => L.T("Shutting down"),
            "stopped-partly" => L.T("Partly stopped"),
            "stopping" => L.T("Stopping"),
            "timed-out" => L.T("Not answering"),
            "connecting-to-device" => L.T("Connecting to the printer"),
            "spool-area-full" => L.T("The printer's memory is full"),
            "interpreter-resource-unavailable" => L.T("The printer ran out of memory for this job"),
            "service-requested" => L.T("Service is requested"),
            "power-save" or "sleep" => L.T("Sleeping (power save)"),
            "other" => L.T("Something needs attention (see the printer)"),
            _ => L.T("Printer message: {0}", b),
        };
    }
}

/// <summary>Supply colours: IPP marker-colors ("#00FFFF", "#00FFFF#FF00FF" for multi-colour) and names.</summary>
public static partial class PrinterColors
{
    [GeneratedRegex("^#?(?<h>[0-9A-Fa-f]{6})")] private static partial Regex Hex();

    /// <summary>"#00ffff" / "#00FFFF#FF00FF" → "#00FFFF" (the first colour); "none" / junk → null.</summary>
    public static string? Normalize(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        var m = Hex().Match(color.Trim());
        if (m.Success) return "#" + m.Groups["h"].Value.ToUpperInvariant();
        return FromName(color);
    }

    /// <summary>Colour from a supply or colorant name ("Black Toner", "cyan", "Photo Magenta"…).</summary>
    public static string? FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.ToLowerInvariant();
        if (n.Contains("cyan")) return "#00AEEF";
        if (n.Contains("magenta")) return "#EC008C";
        if (n.Contains("yellow")) return "#FFE600";
        if (n.Contains("black") || n.Contains("photoblack") || n.Contains("matte")) return "#1A1A1A";
        if (n.Contains("gray") || n.Contains("grey")) return "#8C8C8C";
        if (n.Contains("red")) return "#E53935";
        if (n.Contains("green")) return "#43A047";
        if (n.Contains("blue")) return "#1E63D6";
        if (n.Contains("tri-colo") || n.Contains("color") || n.Contains("colour")) return "#9C27B0";
        return null;
    }

    /// <summary>"Black", "Cyan", or the supply name (for one-line summaries).</summary>
    public static string ShortName(PrinterSupply s)
    {
        var n = s.Name.ToLowerInvariant();
        if (n.Contains("black")) return L.T("Black");
        if (n.Contains("cyan")) return L.T("Cyan");
        if (n.Contains("magenta")) return L.T("Magenta");
        if (n.Contains("yellow")) return L.T("Yellow");
        return s.Name;
    }
}
