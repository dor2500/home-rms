using Grpc.Core;
using HomeRms.Agent.Features;
using HomeRms.Shared.Display;
using HomeRms.Shared.Protocol;

/// <summary>
/// Fake display for the loopback run: SetDisplayResolution must never change the test PC's real display.
/// Starts at 1920x1080@60 with a small list of supported modes.
/// </summary>
sealed class FakeDisplaySetter : IDisplaySetter
{
    private readonly object _gate = new();
    public DisplayMode Current { get; private set; } = new(1920, 1080, 60);
    public List<DisplayMode> Applied { get; } = [];

    public IReadOnlyList<DisplayMode> GetModes(int monitorIndex) =>
        monitorIndex == 0 ? [new(1920, 1080, 60), new(1600, 900, 60), new(1280, 720, 60), new(1280, 1024, 60), new(2560, 1440, 60)] : [];

    public DisplayMode? GetCurrent(int monitorIndex) { lock (_gate) return monitorIndex == 0 ? Current : null; }

    public string? Apply(int monitorIndex, DisplayMode mode)
    {
        lock (_gate)
        {
            if (monitorIndex != 0) return "no such display";
            Current = mode;
            Applied.Add(mode);
            return null;
        }
    }
}

static class DisplayResolutionChecks
{
    private static DateTime Deadline(int s) => DateTime.UtcNow.AddSeconds(s);

    private static async Task<StatusCode?> StatusOf(Func<Task> call)
    {
        try { await call(); return null; }
        catch (RpcException ex) { return ex.StatusCode; }
    }

    /// <summary>No grant at all: every SetDisplayResolution is refused and nothing is applied.</summary>
    public static async Task RunWithoutGrantAsync(RemoteManagement.RemoteManagementClient client, FakeDisplaySetter fake, List<string> failures)
    {
        var change = await StatusOf(() => client.SetDisplayResolutionAsync(
            new DisplayResolutionRequest { Width = 1280, Height = 720 }, deadline: Deadline(10)).ResponseAsync);
        var restore = await StatusOf(() => client.SetDisplayResolutionAsync(
            new DisplayResolutionRequest { Restore = true }, deadline: Deadline(10)).ResponseAsync);
        Console.WriteLine($"[test] SetDisplayResolution without a grant -> change {change}, restore {restore}");
        if (change != StatusCode.PermissionDenied) failures.Add($"SetDisplayResolution without a grant was not denied (got {change})");
        if (restore != StatusCode.PermissionDenied) failures.Add($"SetDisplayResolution restore without a grant was not denied (got {restore})");
        if (fake.Applied.Count != 0) failures.Add("SetDisplayResolution changed the display without a grant");
    }

    /// <summary>Grant but no open stream: a change is refused (same gate as SendInput), a restore answers sensibly.</summary>
    public static async Task RunGrantWithoutViewingAsync(RemoteManagement.RemoteManagementClient client, FakeDisplaySetter fake, List<string> failures)
    {
        var change = await StatusOf(() => client.SetDisplayResolutionAsync(
            new DisplayResolutionRequest { Width = 1280, Height = 720 }, deadline: Deadline(10)).ResponseAsync);
        if (change != StatusCode.PermissionDenied) failures.Add($"SetDisplayResolution outside a viewing session was not denied (got {change})");
        var restore = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Restore = true }, deadline: Deadline(10));
        Console.WriteLine($"[test] SetDisplayResolution with a grant but no viewing -> change {change}, restore ok={restore.Ok} '{restore.Message}'");
        if (!restore.Ok || !restore.Message.Contains("Nothing to restore")) failures.Add($"restore with nothing changed answered '{restore.Message}'");
        if (fake.Applied.Count != 0) failures.Add("SetDisplayResolution changed the display outside a viewing session");
    }

    /// <summary>While viewing: closest mode, validation, restore on request, automatic restore after the stream ends.</summary>
    public static async Task RunWhileViewingAsync(RemoteManagement.RemoteManagementClient client, FakeDisplaySetter fake, DisplayResolutionController controller,
        List<string> failures)
    {
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        using (var stream = client.StreamScreen(new ScreenRequest { Fps = 5, Quality = 50, OperatorName = "loopback-display" }, cancellationToken: cts.Token))
        {
            if (!await stream.ResponseStream.MoveNext(cts.Token)) { failures.Add("display checks: stream delivered no frame"); return; }

            var exact = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Width = 1280, Height = 720 }, deadline: Deadline(10));
            if (!exact.Ok || exact.Width != 1280 || exact.Height != 720 || fake.Current != new DisplayMode(1280, 720, 60))
                failures.Add($"exact mode request: ok={exact.Ok} {exact.Width}x{exact.Height}, fake now {fake.Current}");

            var closest = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Width = 1700, Height = 950 }, deadline: Deadline(10));
            Console.WriteLine($"[test] SetDisplayResolution 1700x950 while viewing -> ok={closest.Ok} {closest.Width}x{closest.Height} '{closest.Message}'");
            if (!closest.Ok || closest.Width != 1600 || closest.Height != 900 || fake.Current.Width != 1600)
                failures.Add($"closest mode for 1700x950 was {closest.Width}x{closest.Height} (expected 1600x900)");

            var invalid = await StatusOf(() => client.SetDisplayResolutionAsync(
                new DisplayResolutionRequest { Width = 100, Height = 100 }, deadline: Deadline(10)).ResponseAsync);
            var badMonitor = await StatusOf(() => client.SetDisplayResolutionAsync(
                new DisplayResolutionRequest { Width = 1280, Height = 720, MonitorIndex = -1 }, deadline: Deadline(10)).ResponseAsync);
            if (invalid != StatusCode.InvalidArgument) failures.Add($"100x100 was not rejected as InvalidArgument (got {invalid})");
            if (badMonitor != StatusCode.InvalidArgument) failures.Add($"monitor -1 was not rejected as InvalidArgument (got {badMonitor})");
            var missing = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Width = 1280, Height = 720, MonitorIndex = 7 }, deadline: Deadline(10));
            if (missing.Ok) failures.Add("a resolution change on a missing monitor reported success");

            var restored = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Restore = true }, deadline: Deadline(10));
            Console.WriteLine($"[test] SetDisplayResolution restore -> ok={restored.Ok} {restored.Width}x{restored.Height} '{restored.Message}'");
            if (!restored.Ok || fake.Current != new DisplayMode(1920, 1080, 60) || controller.ChangedMonitors.Count != 0)
                failures.Add($"restore did not put back the original 1920x1080@60 (fake now {fake.Current})");

            // Changed again, then the viewer leaves: the agent restores by itself
            var again = await client.SetDisplayResolutionAsync(new DisplayResolutionRequest { Width = 2560, Height = 1440 }, deadline: Deadline(10));
            if (!again.Ok || fake.Current.Width != 2560) failures.Add("second change to 2560x1440 failed");
            cts.Cancel();
        }

        var wait = DisplayResolutionController.RestoreDelayAfterLastViewer + TimeSpan.FromSeconds(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < wait && fake.Current.Width != 1920) await Task.Delay(100);
        Console.WriteLine($"[test] display after the viewer left -> {fake.Current} ({sw.Elapsed.TotalSeconds:0.0} s)");
        if (fake.Current != new DisplayMode(1920, 1080, 60)) failures.Add($"resolution not restored after the last viewer left (fake now {fake.Current})");
    }
}
