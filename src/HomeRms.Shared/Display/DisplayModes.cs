namespace HomeRms.Shared.Display;

/// <summary>One display mode (pixels and refresh rate; 0 Hz = unknown / driver default).</summary>
public readonly record struct DisplayMode(int Width, int Height, int RefreshHz = 0)
{
    public override string ToString() => RefreshHz > 0 ? $"{Width}x{Height}@{RefreshHz}" : $"{Width}x{Height}";
}

/// <summary>
/// Pure helpers behind SetDisplayResolution ("match my display"): request validation and choosing the
/// supported mode closest to what the controller asked for. Shared by the Windows and Linux agents and
/// the controller (which validates before it asks).
/// </summary>
public static class DisplayModes
{
    public const int MinWidth = 640, MaxWidth = 7680, MinHeight = 480, MaxHeight = 4320;

    /// <summary>Null when the size is acceptable, else a readable reason.</summary>
    public static string? Validate(int width, int height)
    {
        if (width is < MinWidth or > MaxWidth) return $"Width must be {MinWidth}..{MaxWidth} (got {width}).";
        if (height is < MinHeight or > MaxHeight) return $"Height must be {MinHeight}..{MaxHeight} (got {height}).";
        return null;
    }

    /// <summary>
    /// The supported mode closest to <paramref name="width"/>×<paramref name="height"/>:
    /// <list type="number">
    /// <item>an exact size match (highest refresh rate, or the one nearest <paramref name="preferredHz"/>);</item>
    /// <item>otherwise the largest mode that fits inside the request with (nearly) the same aspect ratio,
    /// so the picture fills the controller's screen with no or minimal letterboxing;</item>
    /// <item>otherwise the largest mode that fits inside the request;</item>
    /// <item>otherwise (everything is bigger) the smallest mode by area.</item>
    /// </list>
    /// Null when <paramref name="modes"/> is empty.
    /// </summary>
    public static DisplayMode? SelectClosest(IEnumerable<DisplayMode> modes, int width, int height, int preferredHz = 0)
    {
        var list = modes.Where(m => m.Width > 0 && m.Height > 0).ToList();
        if (list.Count == 0 || width <= 0 || height <= 0) return null;

        var exact = list.Where(m => m.Width == width && m.Height == height).ToList();
        if (exact.Count > 0) return BestRefresh(exact, preferredHz);

        var aspect = width / (double)height;
        var fitting = list.Where(m => m.Width <= width && m.Height <= height).ToList();
        var sameAspect = fitting.Where(m => Math.Abs(m.Width / (double)m.Height - aspect) / aspect < 0.02).ToList();
        var pool = sameAspect.Count > 0 ? sameAspect : fitting;
        if (pool.Count > 0)
        {
            var maxArea = pool.Max(Area);
            return BestRefresh(pool.Where(m => Area(m) == maxArea).ToList(), preferredHz);
        }

        var minArea = list.Min(Area);
        return BestRefresh(list.Where(m => Area(m) == minArea).ToList(), preferredHz);
    }

    private static long Area(DisplayMode m) => (long)m.Width * m.Height;

    private static DisplayMode BestRefresh(List<DisplayMode> sameSize, int preferredHz) =>
        preferredHz > 0
            ? sameSize.OrderBy(m => Math.Abs(m.RefreshHz - preferredHz)).ThenByDescending(m => m.RefreshHz).First()
            : sameSize.OrderByDescending(m => m.RefreshHz).First();
}
