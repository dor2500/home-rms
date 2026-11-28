using System.Globalization;
using System.Text.RegularExpressions;
using HomeRms.Shared.Display;

namespace HomeRms.Agent.Linux.Features;

/// <summary>One mode listed under an output by <c>xrandr --query</c>.</summary>
public sealed record XrandrMode(string Name, int Width, int Height, string? CurrentRate, bool IsCurrent, bool IsPreferred, IReadOnlyList<string> Rates);

/// <summary>One output (HDMI-1, eDP-1, ...) from <c>xrandr --query</c>.</summary>
public sealed record XrandrOutput(string Name, bool Connected, bool Primary, int Width, int Height, IReadOnlyList<XrandrMode> Modes)
{
    /// <summary>True when the output is lit (has a geometry, i.e. a mode is in use).</summary>
    public bool Active => Width > 0 && Height > 0;
    public XrandrMode? CurrentMode => Modes.FirstOrDefault(m => m.IsCurrent);
}

/// <summary>A parsed <c>cvt</c> modeline, ready for <c>xrandr --newmode</c>.</summary>
public sealed record CvtModeline(string Name, string ClockMhz, IReadOnlyList<int> Timings, IReadOnlyList<string> Flags)
{
    /// <summary>Arguments after <c>--newmode</c>: name, clock, 8 timings, flags (each a separate argv entry).</summary>
    public IReadOnlyList<string> NewModeArguments =>
        [Name, ClockMhz, .. Timings.Select(t => t.ToString(CultureInfo.InvariantCulture)), .. Flags];
}

/// <summary>
/// Pure parsing / validation behind the Linux SetDisplayResolution (nothing is executed here, so it is
/// unit-tested on Windows too). Every value that reaches an xrandr / cvt argv passes through here first.
/// </summary>
public static partial class XrandrModes
{
    [GeneratedRegex(@"^(?<name>[A-Za-z0-9][A-Za-z0-9._-]{0,63}) (?<state>connected|disconnected|unknown connection)(?<primary> primary)?(?: (?<w>\d+)x(?<h>\d+)\+-?\d+\+-?\d+)?")]
    private static partial Regex OutputLine();

    [GeneratedRegex(@"^\s+(?<name>\d+x\d+[A-Za-z0-9._-]*)\s+(?<rates>.*)$")]
    private static partial Regex ModeLine();

    [GeneratedRegex(@"^(?<w>\d+)x(?<h>\d+)")]
    private static partial Regex ModeSize();

    [GeneratedRegex(@"^\d{1,4}\.\d{1,3}\z")]
    private static partial Regex Rate();

    [GeneratedRegex("^\\s*Modeline\\s+\"(?<name>\\d{3,4}x\\d{3,4}_\\d{1,3}\\.\\d{2})\"\\s+(?<clock>\\d{1,4}\\.\\d{1,3})\\s+(?<rest>.+)$", RegexOptions.Multiline)]
    private static partial Regex CvtLine();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex SafeName();

    /// <summary>Output names and mode names that may be passed to xrandr (no option-like or odd values).</summary>
    public static bool IsSafeName(string? name) => name is not null && SafeName().IsMatch(name);

    /// <summary>Rates as printed by xrandr ("60.00"), safe for <c>--rate</c>.</summary>
    public static bool IsSafeRate(string? rate) => rate is not null && Rate().IsMatch(rate);

    /// <summary>Validates the requested size (same bounds as every agent) and returns the cvt argv.</summary>
    public static IReadOnlyList<string>? CvtArguments(int width, int height, out string? error)
    {
        error = DisplayModes.Validate(width, height);
        if (error is not null) return null;
        return [width.ToString(CultureInfo.InvariantCulture), height.ToString(CultureInfo.InvariantCulture), "60"];
    }

    /// <summary>Parses <c>xrandr --query</c>. Unassociated mode details (verbose lines) are ignored.</summary>
    public static List<XrandrOutput> ParseQuery(string text)
    {
        var outputs = new List<XrandrOutput>();
        string? name = null;
        bool connected = false, primary = false;
        int w = 0, h = 0;
        List<XrandrMode>? modes = null;

        void Flush()
        {
            if (name is not null) outputs.Add(new XrandrOutput(name, connected, primary, w, h, modes ?? []));
            name = null; modes = null;
        }

        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith("Screen ", StringComparison.Ordinal)) continue;
            var o = OutputLine().Match(raw);
            if (o.Success)
            {
                Flush();
                name = o.Groups["name"].Value;
                connected = o.Groups["state"].Value == "connected";
                primary = o.Groups["primary"].Success;
                w = o.Groups["w"].Success ? int.Parse(o.Groups["w"].Value, CultureInfo.InvariantCulture) : 0;
                h = o.Groups["h"].Success ? int.Parse(o.Groups["h"].Value, CultureInfo.InvariantCulture) : 0;
                modes = new List<XrandrMode>();
                continue;
            }
            if (modes is null) continue;

            var m = ModeLine().Match(raw);
            if (!m.Success) continue;
            var rest = m.Groups["rates"].Value;
            if (rest.Contains("(0x", StringComparison.Ordinal)) continue; // "--verbose"-style unassociated mode
            var size = ModeSize().Match(m.Groups["name"].Value);
            if (!size.Success || !int.TryParse(size.Groups["w"].Value, out var mw) || !int.TryParse(size.Groups["h"].Value, out var mh)) continue;

            var rates = new List<string>();
            string? currentRate = null;
            var isCurrent = false;
            var isPreferred = false;
            foreach (var token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "+") { isPreferred = true; continue; } // "60.00 +" (preferred, separated)
                var bare = token.TrimEnd('*', '+');
                if (!IsSafeRate(bare)) continue;
                rates.Add(bare);
                if (token.Contains('*')) { isCurrent = true; currentRate = bare; }
                if (token.Contains('+')) isPreferred = true;
            }
            modes.Add(new XrandrMode(m.Groups["name"].Value, mw, mh, currentRate, isCurrent, isPreferred, rates));
        }
        Flush();
        return outputs;
    }

    /// <summary>The output to resize: the connected primary one, else the first connected lit one, else the first connected.</summary>
    public static XrandrOutput? PickOutput(IReadOnlyList<XrandrOutput> outputs) =>
        outputs.FirstOrDefault(o => o.Connected && o.Primary) ??
        outputs.FirstOrDefault(o => o.Connected && o.Active) ??
        outputs.FirstOrDefault(o => o.Connected);

    /// <summary>An existing mode on <paramref name="output"/> with exactly this size (plain "WxH" names first).</summary>
    public static XrandrMode? FindExact(XrandrOutput output, int width, int height) =>
        output.Modes.Where(m => m.Width == width && m.Height == height && IsSafeName(m.Name))
            .OrderBy(m => m.Name.Length) // "1920x1080" before "1920x1080_60.00"
            .FirstOrDefault();

    /// <summary>
    /// Parses the <c>Modeline</c> line of <c>cvt W H 60</c> (or <c>gtf W H 60</c>, indented, "-HSync +Vsync"), e.g.
    /// <c>Modeline "1920x1080_60.00"  173.00  1920 2048 2248 2576  1080 1083 1088 1120 -hsync +vsync</c>.
    /// Strict: the name must match the requested size, 8 increasing-per-axis timings, known flags only.
    /// </summary>
    public static CvtModeline? ParseCvt(string text, int width, int height)
    {
        var m = CvtLine().Match(text.Replace("\r", ""));
        if (!m.Success) return null;
        var name = m.Groups["name"].Value;
        if (!name.StartsWith($"{width}x{height}_", StringComparison.Ordinal)) return null;

        var parts = m.Groups["rest"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8) return null;
        var timings = new List<int>(8);
        for (var i = 0; i < 8; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var t) || t is <= 0 or > 20000) return null;
            timings.Add(t);
        }
        // hdisp <= hsyncstart <= hsyncend <= htotal, same for v; and the displayed size is the requested one
        if (timings[0] != width || timings[4] != height) return null;
        for (var i = 1; i < 4; i++)
            if (timings[i] < timings[i - 1] || timings[i + 4] < timings[i + 3]) return null;

        var flags = parts.Skip(8).Select(f => f.ToLowerInvariant()).ToList();
        if (flags.Count > 4 || flags.Any(f => f is not ("-hsync" or "+hsync" or "-vsync" or "+vsync" or "interlace" or "doublescan"))) return null;
        return new CvtModeline(name, m.Groups["clock"].Value, timings, flags);
    }
}
