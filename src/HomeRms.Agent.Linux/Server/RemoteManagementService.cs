using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Grpc.Core;
using HomeRms.Agent.Linux.Core;
using HomeRms.Agent.Linux.Features;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Server;

namespace HomeRms.Agent.Linux.Server;

/// <summary>Linux implementation of the consent-gated Home RMS gRPC service.</summary>
public sealed class RemoteManagementService(
    ConsentCoordinator consent, ActivityLog log, ControllerPairing pairing, FileManagerOps files,
    HomeRms.Shared.Hosts.HostsManager hosts, LinuxDisplayResolution display)
    : RemoteManagement.RemoteManagementBase
{
    private const long MaxDeployBytes = 512L * 1024 * 1024;

    private static string OperatorOf(ServerCallContext ctx)
    {
        var cert = ctx.GetHttpContext().Connection.ClientCertificate;
        return cert?.GetNameInfo(X509NameType.SimpleName, forIssuer: false) ?? "unknown";
    }

    public override Task<AgentInfo> GetAgentInfo(Empty request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        // Unpinned caller while nothing is pinned yet: an on-screen Allow (or 2FA) pins it. ApprovePairing,
        // not RequestGrant: --auto-consent must never pin whoever happens to connect first.
        pairing.EnsurePairedViaConsent(context, consent.ApprovePairing);
        log.Write($"[info] '{op}' connected and requested agent info");
        using var cap = new LinuxScreenCapturer();
        var (w, h) = cap.PrimaryBounds;
        return Task.FromResult(new AgentInfo
        {
            MachineName = Environment.MachineName,
            OsVersion = LinuxOsDescription(),
            AgentVersion = typeof(RemoteManagementService).Assembly.GetName().Version?.ToString() ?? "0.6.0",
            LoggedInUser = Environment.UserName,
            PrimaryScreenWidth = w,
            PrimaryScreenHeight = h
        });
    }

    /// <summary>
    /// "Linux · Ubuntu 24.04 LTS (6.8.0-45-generic)". Environment.OSVersion only says "Unix 6.8.0"; the
    /// Controller recognises Linux endpoints (bash snippets, Windows-only features) by the word "Linux".
    /// </summary>
    private static string LinuxOsDescription()
    {
        var pretty = "";
        try
        {
            foreach (var line in File.ReadLines("/etc/os-release"))
                if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                    pretty = line["PRETTY_NAME=".Length..].Trim().Trim('"');
        }
        catch { /* no os-release: kernel version only */ }
        var kernel = Environment.OSVersion.Version.ToString();
        return string.IsNullOrWhiteSpace(pretty) ? $"Linux {kernel}" : $"Linux · {pretty} ({kernel})";
    }

    public override Task<InventorySnapshot> GetInventory(Empty request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        log.Write($"[inventory] '{op}' pulled the software/hardware inventory");
        return Task.FromResult(LinuxInventoryCollector.Collect());
    }

    public override async Task StreamScreen(
        ScreenRequest request, IServerStreamWriter<ScreenFrame> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (!consent.RequestGrant(op, "view your screen"))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Screen sharing was declined on the Linux device."));

        // x11grab tops out at 60 fps here; faster requests (LAN presets ask for up to 120) are capped.
        // lossless_refine / refine_delay_ms / supports_tiles are Windows-agent features: full MJPEG frames only.
        var fps = Math.Clamp(request.Fps <= 0 ? 15 : request.Fps, 1, 60);
        var intervalMs = 1000.0 / fps;
        var quality = Math.Clamp(request.Quality <= 0 ? 65 : request.Quality, 1, 100);
        var maxWidth = request.MaxWidth;
        var fullChroma = request.Chroma != 1; // 0 = default (4:4:4), 1 = 4:2:0, 2 = 4:4:4

        log.Write($"[screen] '{op}' started viewing the screen ({fps} fps, q{quality}, {(fullChroma ? "4:4:4" : "4:2:0")}" +
                  $"{(request.LosslessRefine ? "; lossless refine not supported on Linux" : "")})");
        // Visible notice for whoever sits at this computer (critical notification / zenity box).
        DesktopSession.ViewingStarted(op, log.Write);
        display.ViewerStarted();
        // Ends with the RPC or when the sessions are revoked (SIGUSR1 / --revoke-sessions / --reset-pins).
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, consent.SessionToken);
        var ct = session.Token;
        using var cap = new LinuxScreenCapturer();
        try
        {
            // X11: one continuous ffmpeg capture (much faster than a screenshot tool per frame). It grabs a fixed
            // size, so a resolution change (SetDisplayResolution) restarts it at the new size.
            var (sw0, sh0) = ScreenGeometry.Size ?? cap.PrimaryBounds;
            while (true)
            {
                var geometry = ScreenGeometry.Version;
                using var live = FfmpegScreenStream.TryStart(fps, quality, maxWidth, sw0, sh0, fullChroma);
                if (live is null) break;
                log.Write($"[screen] continuous X11 capture active ({live.Width}×{live.Height} @ {fps} fps)");
                await StreamFromFfmpegAsync(op, live, responseStream, ct, geometry);
                if (ct.IsCancellationRequested || !consent.HasActiveGrant(op)) return;
                if (ScreenGeometry.Version != geometry)
                {
                    (sw0, sh0) = ScreenGeometry.Current();
                    log.Write($"[screen] resolution changed: restarting the capture at {sw0}×{sh0}");
                    continue;
                }
                if (!live.HasExited) return;
                log.Write("[screen] ffmpeg capture stopped; falling back to screenshots");
                break;
            }
            await StreamScreenshotsAsync(op, cap, quality, maxWidth, 1000.0 / fps, responseStream, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* viewer left or sessions revoked */ }
        finally
        {
            log.Write(session.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested
                ? $"[screen] '{op}' viewing session was revoked"
                : $"[screen] '{op}' stopped viewing the screen");
            DesktopSession.ViewingEnded(op, log.Write);
            display.ViewerEnded();
        }
    }

    /// <summary>Fallback without ffmpeg / on Wayland: one screenshot per frame, unchanged screens are skipped.</summary>
    private async Task StreamScreenshotsAsync(string op, LinuxScreenCapturer cap, int quality, int maxWidth, double intervalMs,
        IServerStreamWriter<ScreenFrame> responseStream, CancellationToken ct)
    {
        var sw = new Stopwatch();
        long seq = 0;
        byte[]? lastSent = null;
        var geometry = ScreenGeometry.Version;
        while (!ct.IsCancellationRequested && consent.HasActiveGrant(op))
        {
            sw.Restart();
            if (ScreenGeometry.Version != geometry)
            {
                geometry = ScreenGeometry.Version;
                cap.RefreshBounds();
            }
            var (jpeg, w, h) = cap.CaptureJpeg(quality, maxWidth);
            // Identical screenshot = nothing changed: don't spend bandwidth on it
            if (lastSent is null || !jpeg.AsSpan().SequenceEqual(lastSent))
            {
                lastSent = jpeg;
                await responseStream.WriteAsync(new ScreenFrame
                {
                    Jpeg = Google.Protobuf.ByteString.CopyFrom(jpeg),
                    Width = w,
                    Height = h,
                    Sequence = ++seq,
                    CaptureUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }, ct);
            }

            var remaining = intervalMs - sw.Elapsed.TotalMilliseconds;
            if (remaining > 1)
                await Task.Delay(TimeSpan.FromMilliseconds(remaining), ct);
        }
    }

    /// <summary>Sends each new ffmpeg frame as soon as it exists; identical frames (still screen) are skipped.</summary>
    private long _ffmpegSeq; // frame numbers keep counting across capture restarts

    private async Task StreamFromFfmpegAsync(string op, FfmpegScreenStream live,
        IServerStreamWriter<ScreenFrame> responseStream, CancellationToken ct, long geometryVersion)
    {
        long sentSeq = 0;
        byte[]? lastSent = null;
        while (!ct.IsCancellationRequested && consent.HasActiveGrant(op) && !live.HasExited && ScreenGeometry.Version == geometryVersion)
        {
            var (jpeg, frameSeq) = live.Latest;
            if (jpeg is null || frameSeq == sentSeq)
            {
                await Task.Delay(4, ct);
                continue;
            }

            sentSeq = frameSeq;
            if (lastSent is not null && jpeg.AsSpan().SequenceEqual(lastSent))
                continue;
            lastSent = jpeg;

            await responseStream.WriteAsync(new ScreenFrame
            {
                Jpeg = Google.Protobuf.ByteString.CopyFrom(jpeg),
                Width = live.Width,
                Height = live.Height,
                Sequence = ++_ffmpegSeq,
                CaptureUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, ct);
        }
    }

    public override async Task<InputAck> SendInput(
        IAsyncStreamReader<InputEvent> requestStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (!consent.HasActiveGrant(op))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active control grant."));

        var geometry = ScreenGeometry.Version;
        var (w, h) = ScreenGeometry.Current();
        long applied = 0;

        if (!LinuxInputInjector.IsAvailable)
        {
            // Fail loudly instead of reporting events as applied while nothing reaches the desktop.
            log.Write($"[input] cannot control the screen for '{op}': xdotool is not installed (sudo apt install xdotool)");
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                "Remote input is unavailable on this Linux agent: xdotool is not installed. Run 'sudo apt install xdotool' on the agent and reconnect."));
        }
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, consent.SessionToken);
        try
        {
            await foreach (var ev in requestStream.ReadAllAsync(session.Token))
            {
                if (!consent.HasActiveGrant(op)) break;
                if (ScreenGeometry.Version != geometry)
                {
                    // Resolution changed mid-session: map the normalized positions onto the new size
                    geometry = ScreenGeometry.Version;
                    (w, h) = ScreenGeometry.Current();
                }
                LinuxInputInjector.Apply(ev, w, h);
                applied++;
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
        {
            log.Write($"[input] control session of '{op}' was revoked");
        }
        log.Write($"[input] applied {applied} input events from '{op}'");
        return new InputAck { EventsApplied = applied };
    }

    /// <summary>
    /// "Match my display" via xrandr. Same gate as SendInput (an active control grant); audited. Only the
    /// primary / first connected output is changed (monitor_index other than 0 is refused).
    /// </summary>
    public override Task<DisplayResolutionReply> SetDisplayResolution(DisplayResolutionRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (!consent.HasActiveGrant(op))
        {
            log.Write($"[display] refused a resolution change from '{op}': no active control grant");
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active control grant."));
        }
        if (request.MonitorIndex != 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Only the primary display can be resized on Linux."));
        if (!request.Restore && HomeRms.Shared.Display.DisplayModes.Validate(request.Width, request.Height) is { } invalid)
            throw new RpcException(new Status(StatusCode.InvalidArgument, invalid));

        log.Write(request.Restore
            ? $"[display] '{op}' asked to restore the screen resolution"
            : $"[display] '{op}' asked for {request.Width}x{request.Height}");
        // xrandr + cvt + the desktop-shell check take a few seconds: off the request thread
        return Task.Run(() => request.Restore ? display.Restore(op) : display.Change(request.Width, request.Height, op));
    }

    public override async Task Shell(
        IAsyncStreamReader<ShellInput> requestStream, IServerStreamWriter<ShellOutput> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        log.Write($"[shell] '{op}' opened a remote bash shell");

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                Arguments = "-s",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        var writeLock = new SemaphoreSlim(1, 1);
        async Task Pump(StreamReader reader, bool isError)
        {
            var buffer = new char[4096];
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                await writeLock.WaitAsync();
                try { await responseStream.WriteAsync(new ShellOutput { Data = new string(buffer, 0, n), IsError = isError }); }
                catch { break; }
                finally { writeLock.Release(); }
            }
        }

        proc.Start();
        var outTask = Pump(proc.StandardOutput, false);
        var errTask = Pump(proc.StandardError, true);

        // Revoking sessions (SIGUSR1 / --revoke-sessions / --reset-pins) also ends open shells.
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, consent.SessionToken);
        try
        {
            await foreach (var input in requestStream.ReadAllAsync(session.Token))
            {
                if (input.Close) break;
                if (!string.IsNullOrEmpty(input.Data))
                {
                    log.Write($"[shell] '{op}' > {input.Data.Trim()}");
                    await proc.StandardInput.WriteLineAsync(input.Data);
                    await proc.StandardInput.FlushAsync();
                }
            }
        }
        catch (OperationCanceledException) { }

        try { proc.StandardInput.Close(); } catch { }
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        await Task.WhenAll(outTask, errTask);
        log.Write(session.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested
            ? $"[shell] remote shell of '{op}' was revoked"
            : $"[shell] '{op}' closed the remote shell");
    }

    public override async Task<DeployResult> DeployPackage(
        IAsyncStreamReader<PackageChunk> requestStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var deployDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HomeRMS", "DeployStaging");
        Directory.CreateDirectory(deployDir);

        string fileName = "package.sh";
        string customArgs = "";
        int timeoutSec = 300;
        var tempPath = Path.Combine(deployDir, $"pkg_{Guid.NewGuid():N}.tmp");
        long totalBytes = 0;

        try
        {
            await using (var fs = File.Create(tempPath))
            {
                await foreach (var chunk in requestStream.ReadAllAsync(context.CancellationToken))
                {
                    if (!string.IsNullOrWhiteSpace(chunk.FileName))
                    {
                        var rawName = Path.GetFileName(chunk.FileName);
                        fileName = Regex.Replace(rawName, @"[^a-zA-Z0-9._\-]", "_");
                    }
                    if (!string.IsNullOrWhiteSpace(chunk.Arguments))
                        customArgs = chunk.Arguments.Trim();
                    if (chunk.TimeoutSeconds > 0)
                        timeoutSec = Math.Clamp(chunk.TimeoutSeconds, 15, 1800);

                    if (chunk.Data.Length > 0)
                    {
                        totalBytes += chunk.Data.Length;
                        if (totalBytes > MaxDeployBytes)
                            throw new InvalidOperationException("Package exceeds 512 MB limit.");
                        chunk.Data.WriteTo(fs);
                    }
                }
            }

            var ext = Path.GetExtension(fileName);
            if (!LinuxProcessRules.AllowedDeployExtensions.Contains(ext))
            {
                return new DeployResult
                {
                    Success = false,
                    ExitCode = -1,
                    CommandLine = fileName,
                    Output = $"Blocked unsupported Linux package extension '{ext}'. Allowed: .deb, .rpm, .sh, .AppImage."
                };
            }

            var finalPath = Path.Combine(deployDir, $"{Guid.NewGuid():N}_{fileName}");
            File.Move(tempPath, finalPath, overwrite: true);
            tempPath = finalPath;
            if (string.Equals(ext, ".appimage", StringComparison.OrdinalIgnoreCase) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(finalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = LinuxProcessRules.BuildDeployCommand(ext, finalPath, customArgs, out var display);
            log.Write($"[deploy] '{op}' deploying '{fileName}' ({totalBytes / 1024} KB) -> {display}");
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Timed out or the controller went away: never leave the installer running unattended.
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                var reason = context.CancellationToken.IsCancellationRequested
                    ? "Deployment was cancelled by the controller; the installer was stopped."
                    : $"Installer timed out after {timeoutSec} seconds and was stopped.";
                log.Write($"[deploy] '{fileName}': {reason}");
                return new DeployResult { Success = false, ExitCode = -2, CommandLine = display, Output = reason };
            }

            var combined = string.Join("\n", new[] { (await outTask).Trim(), (await errTask).Trim() }.Where(s => !string.IsNullOrEmpty(s)));
            var ok = proc.ExitCode == 0;
            log.Write($"[deploy] '{fileName}' finished (exit={proc.ExitCode}, ok={ok})");
            return new DeployResult { Success = ok, ExitCode = proc.ExitCode, CommandLine = display, Output = combined };
        }
        catch (Exception ex)
        {
            return new DeployResult { Success = false, ExitCode = -1, CommandLine = fileName, Output = ex.Message };
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public override Task<KillProcessResult> KillProcess(KillProcessRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (LinuxProcessRules.KillRefusal(request.Pid, Environment.ProcessId, LinuxProcessRules.ParentPid()) is { } refusal)
        {
            log.Write($"[process] '{op}' tried to terminate PID {request.Pid}: refused ({refusal})");
            return Task.FromResult(new KillProcessResult { Success = false, Message = refusal });
        }
        try
        {
            using var p = Process.GetProcessById(request.Pid);
            var name = p.ProcessName;
            // Only the selected process: its children are not silently taken down with it.
            p.Kill(entireProcessTree: false);
            log.Write($"[process] '{op}' terminated process '{name}' (PID {request.Pid})");
            return Task.FromResult(new KillProcessResult { Success = true, Message = $"Terminated '{name}' (PID {request.Pid})." });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new KillProcessResult { Success = false, Message = ex.Message });
        }
    }

    public override Task<ClipboardData> GetClipboard(Empty request, ServerCallContext context)
    {
        var text = ReadSystemClipboard() ?? "";
        log.Write($"[clipboard] '{OperatorOf(context)}' copied clipboard text from this computer ({text.Length} chars)");
        return Task.FromResult(new ClipboardData { Text = text });
    }

    public override Task<ClipboardAck> SetClipboard(ClipboardData request, ServerCallContext context)
    {
        var text = request.Text ?? "";
        if (text.Length > 1024 * 1024) text = text[..(1024 * 1024)];
        var ok = TryWriteClipboard("wl-copy", "", text) ||
                 TryWriteClipboard("xclip", "-selection clipboard", text) ||
                 TryWriteClipboard("xsel", "-ib", text);
        if (ok) Volatile.Write(ref _lastClipboardFromOperator, text);
        log.Write($"[clipboard] '{OperatorOf(context)}' pasted clipboard text to this computer ({text.Length} chars)");
        return Task.FromResult(new ClipboardAck { Success = ok });
    }

    // Text the operator last put on the clipboard — not echoed back by WatchClipboard
    private static string? _lastClipboardFromOperator;

    private static string? ReadSystemClipboard() =>
        TryReadClipboard("wl-paste", "-n")
        ?? TryReadClipboard("xclip", "-o -selection clipboard")
        ?? TryReadClipboard("xsel", "-ob");

    /// <summary>
    /// Live clipboard: every time text is copied on this computer (Ctrl+C, right-click → Copy, any app)
    /// it is sent to the operator. Only while the operator holds an active grant; each transfer is logged.
    /// </summary>
    public override async Task WatchClipboard(Empty request, IServerStreamWriter<ClipboardData> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (!consent.HasActiveGrant(op))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active grant. Start screen sharing first."));

        log.Write($"[clipboard] live copy/paste sync started for '{op}'");
        var last = ReadSystemClipboard(); // what is there now is not "new"
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, consent.SessionToken);
        try
        {
            while (!session.IsCancellationRequested && consent.HasActiveGrant(op))
            {
                await Task.Delay(400, session.Token);
                var text = ReadSystemClipboard();
                if (string.IsNullOrEmpty(text) || text == last) continue;
                last = text;
                if (text == Volatile.Read(ref _lastClipboardFromOperator)) continue;
                if (text.Length > 1024 * 1024) text = text[..(1024 * 1024)];

                await responseStream.WriteAsync(new ClipboardData { Text = text });
                log.Write($"[clipboard] text copied on this computer was sent to '{op}' ({text.Length} chars)");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            log.Write($"[clipboard] live copy/paste sync ended for '{op}'");
        }
    }

    public override async Task<SystemOpResult> SystemOp(SystemOpRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        log.Write($"[system] '{op}' requested {request.Area}/{request.Action}");
        var res = await LinuxSystemOps.RunAsync(request, context.CancellationToken);
        log.Write($"[system] {request.Area}/{request.Action} -> {(res.Success ? "OK" : "FAILED")}");
        return res;
    }

    // Privacy Mode (blank screen + input lock) relies on a Windows desktop overlay.
    public override Task<ClipboardAck> SetPrivacyMode(PrivacyModeRequest request, ServerCallContext context)
    {
        log.Write($"[privacy] '{OperatorOf(context)}' requested Privacy Mode — not supported on Linux");
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
            LinuxSystemOps.NotSupportedPrefix + "Privacy Mode (blank screen and input lock) is only available on Windows agents."));
    }

    // Rate-limited (per peer address) TOTP pairing; see ControllerPairing.
    public override Task<PairResult> PairWith2Fa(PairRequest request, ServerCallContext context) =>
        Task.FromResult(pairing.PairWith2Fa(request, context));

    // Winget is Windows-only.
    public override Task RunWinget(WingetRequest request, IServerStreamWriter<WingetProgress> responseStream, ServerCallContext context)
    {
        log.Write($"[winget] '{OperatorOf(context)}' requested winget — not available on Linux");
        throw new RpcException(new Status(StatusCode.Unimplemented, "winget is only available on Windows agents."));
    }

    // Update All: the distribution's package manager (see LinuxPackageUpgrader).
    public override Task UpgradeAll(UpgradeAllRequest request, IServerStreamWriter<WingetProgress> responseStream, ServerCallContext context) =>
        LinuxPackageUpgrader.RunAsync(request, responseStream, context, OperatorOf(context), log.Write);

    // ---------------- File manager ----------------
    public override Task<DriveList> ListDrives(Empty request, ServerCallContext context) =>
        Task.FromResult(files.ListDrives(OperatorOf(context)));

    public override Task<DirectoryListing> ListDirectory(ListDirectoryRequest request, ServerCallContext context) =>
        Task.FromResult(files.ListDirectory(request, OperatorOf(context)));

    public override Task DownloadFile(FilePathRequest request, IServerStreamWriter<FileChunk> responseStream, ServerCallContext context) =>
        files.DownloadFile(request, responseStream, context, OperatorOf(context));

    public override Task<FileOpResult> UploadFile(IAsyncStreamReader<FileUploadChunk> requestStream, ServerCallContext context) =>
        files.UploadFile(requestStream, context, OperatorOf(context));

    public override Task<FileOpResult> DeletePath(DeletePathRequest request, ServerCallContext context) =>
        Task.FromResult(files.DeletePath(request, OperatorOf(context)));

    public override Task<FileOpResult> RenamePath(RenamePathRequest request, ServerCallContext context) =>
        Task.FromResult(files.RenamePath(request, OperatorOf(context)));

    public override Task<FileOpResult> CreateDirectory(FilePathRequest request, ServerCallContext context) =>
        Task.FromResult(files.CreateDirectory(request, OperatorOf(context)));

    // ---------------- Telemetry ----------------
    public override Task GetTelemetry(TelemetryRequest request, IServerStreamWriter<TelemetrySample> responseStream, ServerCallContext context) =>
        TelemetryStreamer.RunAsync(new LinuxTelemetrySampler(), request, responseStream, context, OperatorOf(context), log.Write);

    // ---------------- Hosts file & website blocker (/etc/hosts) ----------------
    public override Task<HostsConfig> GetHostsConfig(Empty request, ServerCallContext context)
    {
        log.Write($"[hosts] '{OperatorOf(context)}' read the hosts file");
        return Task.FromResult(hosts.GetConfig());
    }

    public override Task<HostsOpResult> SetHostsBlocklist(HostsBlocklistRequest request, ServerCallContext context) =>
        hosts.SetBlocklistAsync(request, OperatorOf(context));

    public override Task<HostsOpResult> SetHostsRaw(HostsRawRequest request, ServerCallContext context) =>
        hosts.SetRawAsync(request, OperatorOf(context));

    public override Task<HostsOpResult> SetBlockListener(BlockListenerRequest request, ServerCallContext context) =>
        hosts.SetListenerAsync(request, OperatorOf(context));

    public override Task WatchAgentEvents(Empty request, IServerStreamWriter<AgentEvent> responseStream, ServerCallContext context) =>
        hosts.Events.StreamAsync(responseStream, context, OperatorOf(context), log.Write);

    private static string? TryReadClipboard(string tool, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = tool,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return null;
            var s = p.StandardOutput.ReadToEnd();
            p.WaitForExit(1000);
            return p.ExitCode == 0 ? s : null;
        }
        catch { return null; }
    }

    private static bool TryWriteClipboard(string tool, string args, string text)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = tool,
                Arguments = args,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return false;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            p.WaitForExit(1000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }
}
