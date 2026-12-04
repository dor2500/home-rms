using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Windows.Forms;
using Grpc.Core;
using HomeRms.Agent.Core;
using HomeRms.Agent.Features;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;
using HomeRms.Shared.Server;

namespace HomeRms.Agent.Server;

/// <summary>Server-side implementation of the consent-gated remote management RPCs.</summary>
[SupportedOSPlatform("windows")]
public sealed class RemoteManagementService(
    ConsentCoordinator consent, ActivityLog log, ControllerPairing pairing, FileManagerOps files, AgentUpdater updater,
    HomeRms.Shared.Hosts.HostsManager hosts, DisplayResolutionController display)
    : RemoteManagement.RemoteManagementBase
{
    // gRPC creates a new service instance per call, so the monitor chosen by StreamScreen must
    // outlive that call for SendInput (a separate call) to map clicks onto the same display.
    private static volatile int _activeMonitorIndex;

    /// <summary>Display name (certificate CN, sanitized). Never use it for authorization decisions.</summary>
    private static string OperatorOf(ServerCallContext ctx)
    {
        var cert = ctx.GetHttpContext().Connection.ClientCertificate;
        return ConsentCoordinator.SanitizeName(cert?.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
    }

    /// <summary>Authorization identity: SHA-256 fingerprint of the caller's client certificate.</summary>
    private static string KeyOf(ServerCallContext ctx) => ControllerPairing.ControllerKeyOf(ctx);

    /// <summary>Caller address for the accept dialog ("ipv4:192.168.1.20:52114" → "192.168.1.20:52114"). Display only.</summary>
    private static string? PeerOf(ServerCallContext ctx)
    {
        var peer = ctx.Peer;
        if (string.IsNullOrWhiteSpace(peer)) return null;
        var colon = peer.IndexOf(':');
        return colon > 0 && peer[..colon] is "ipv4" or "ipv6" ? Uri.UnescapeDataString(peer[(colon + 1)..]) : peer;
    }

    public override Task<AgentInfo> GetAgentInfo(Empty request, ServerCallContext context)
    {
        var op = OperatorOf(context);

        // Unpinned caller while nothing is pinned yet: a dedicated on-device pairing prompt (never
        // auto-approved, no control grant) or 2FA pins it. Every other RPC is refused by
        // PinnedControllerInterceptor until this succeeds.
        pairing.EnsurePairedViaPrompt(context, consent.RequestPairing);

        log.Write($"[info] '{op}' connected and requested agent info");
        // Probed often (discovery, reconnects): just ask GDI, don't build a capturer / JPEG encoder
        var (w, h) = ScreenCapturer.GetPrimaryBounds();
        return Task.FromResult(new AgentInfo
        {
            MachineName = Environment.MachineName,
            OsVersion = Environment.OSVersion.VersionString,
            AgentVersion = typeof(RemoteManagementService).Assembly.GetName().Version?.ToString() ?? "1.0",
            LoggedInUser = Environment.UserName,
            PrimaryScreenWidth = w,
            PrimaryScreenHeight = h,
            MonitorCount = Math.Max(1, Screen.AllScreens.Length)
        });
    }

    public override Task<InventorySnapshot> GetInventory(Empty request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        log.Write($"[inventory] '{op}' pulled the software/hardware inventory");
        return Task.FromResult(InventoryCollector.Collect());
    }

    public override async Task StreamScreen(
        ScreenRequest request, IServerStreamWriter<ScreenFrame> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var key = KeyOf(context);
        if (!consent.RequestGrant(key, op, "view your screen", context.CancellationToken, PeerOf(context)))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Screen sharing was declined on the device."));

        // Older controllers send only fps/quality; every newer field defaults to the original behaviour
        var fps = Math.Clamp(request.Fps <= 0 ? 15 : request.Fps, 1, 120);
        var quality = Math.Clamp(request.Quality <= 0 ? 88 : request.Quality, 1, 100);
        var maxWidth = request.MaxWidth;
        var fullChroma = request.Chroma != 1; // 0 = agent default (4:4:4), 1 = 4:2:0, 2 = 4:4:4
        var options = new TileOptions(quality, fullChroma, request.LosslessRefine, request.RefineDelayMs);

        _activeMonitorIndex = request.MonitorIndex;
        using var _ = consent.BeginViewing(key, op);
        using var cap = new ScreenCapturer { MonitorIndex = request.MonitorIndex, FullChroma = fullChroma };
        if (request.RefineDelayMs > 0) cap.RefineAfterMs = Math.Clamp(request.RefineDelayMs, 30, 10_000);
        using var pacer = new FramePacer(fps);
        long seq = 0;

        // Tile-capable controller at native resolution on primary monitor: GPU capture + dirty tiles
        if (request.SupportsTiles && cap.MonitorIndex == 0 && (maxWidth <= 0 || maxWidth >= cap.PrimaryBounds.Width))
        {
            using var tiles = new TileStreamer(log.Write);
            if (tiles.Available)
            {
                log.Write($"[screen] '{op}': tiles, up to {fps} fps, q{quality}, {(fullChroma ? "4:4:4" : "4:2:0")}" +
                          $"{(options.LosslessRefine ? ", lossless refine" : "")}, refine after {(options.RefineDelayMs > 0 ? options.RefineDelayMs : TileStreamer.DefaultRefineDelayMs)} ms");
                await StreamTilesAsync(op, key, tiles, cap, options, pacer, responseStream, context);
                return;
            }
        }

        while (!context.CancellationToken.IsCancellationRequested)
        {
            if (!consent.HasActiveGrant(key))
            {
                log.Write($"[screen] grant for '{op}' expired/revoked — stopping stream");
                break;
            }

            try { await pacer.WaitAsync(context.CancellationToken); }
            catch (OperationCanceledException) { break; }

            var capturedAt = Stopwatch.GetTimestamp();
            byte[]? jpeg;
            int w, h;
            try { (jpeg, w, h) = cap.CaptureNext(quality, maxWidth); }
            catch (Exception ex) { log.Write($"[screen] capture error: {ex.Message}"); break; }

            // null = screen unchanged since the last frame: send nothing
            if (jpeg is not null)
            {
                await responseStream.WriteAsync(new ScreenFrame
                {
                    Jpeg = Google.Protobuf.UnsafeByteOperations.UnsafeWrap(jpeg),
                    Width = w,
                    Height = h,
                    Sequence = ++seq,
                    CaptureUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
            }
            pacer.MarkSent(capturedAt); // GDI capture polls at the requested rate
        }
    }

    /// <summary>
    /// Event-driven loop: waits on the GPU for the next change (instead of polling on a timer),
    /// so an update leaves the agent within milliseconds of appearing on screen. The pacer only
    /// caps the rate (high-resolution timer, so 60–120 fps really are 60–120 fps).
    /// Falls back to full GDI frames while GPU capture is unavailable (UAC prompt, lock screen).
    /// </summary>
    private async Task StreamTilesAsync(string op, string key, TileStreamer tiles, ScreenCapturer cap, TileOptions options, FramePacer pacer,
        IServerStreamWriter<ScreenFrame> responseStream, ServerCallContext context)
    {
        long seq = 0;
        var fallbackFrames = 0;
        // Bounded wait for a change: keeps refine passes and grant checks timely while the screen is idle
        var acquireWaitMs = (int)Math.Clamp(pacer.IntervalMs, 8, 16);

        while (!context.CancellationToken.IsCancellationRequested)
        {
            if (!consent.HasActiveGrant(key))
            {
                log.Write($"[screen] grant for '{op}' expired/revoked — stopping stream");
                break;
            }

            // Frame-rate cap: wait *before* capturing so what we send is always the freshest image
            try { await pacer.WaitAsync(context.CancellationToken); }
            catch (OperationCanceledException) { break; }

            ScreenFrame? frame;
            try
            {
                if (tiles.Available)
                {
                    fallbackFrames = 0;
                    frame = tiles.Next(options, acquireWaitMs); // blocks until the desktop or pointer changes
                }
                else
                {
                    // GPU capture is down: keep the picture alive with a few GDI frames per second
                    var (jpeg, w, h) = cap.CaptureJpeg(options.Quality, 0);
                    frame = new ScreenFrame
                    {
                        Jpeg = Google.Protobuf.UnsafeByteOperations.UnsafeWrap(jpeg), Width = w, Height = h,
                        CaptureUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    fallbackFrames++;
                    await Task.Delay(fallbackFrames < 3 ? 100 : 400, context.CancellationToken);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.Write($"[screen] capture error: {ex.Message}"); break; }

            if (frame is null) continue; // nothing changed: nothing encoded, nothing sent

            var capturedAt = Stopwatch.GetTimestamp();
            frame.Sequence = ++seq;
            await responseStream.WriteAsync(frame);
            pacer.MarkSent(capturedAt);
        }
    }

    public override async Task<InputAck> SendInput(
        IAsyncStreamReader<InputEvent> requestStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var key = KeyOf(context);
        // Input is only injected while this controller's screen stream is open, i.e. while the red
        // "being viewed" banner is on screen — a bare grant (or merely being paired) is not enough.
        if (!consent.HasActiveGrant(key) || !consent.IsViewing(key))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active viewing session. Start screen sharing first."));
        // The person at this PC can switch remote control off (view only) from the agent window.
        if (!AgentPreferences.RemoteControlAllowed)
        {
            log.Write($"[input] refused input from '{op}': remote control is switched off on this computer");
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Remote control is switched off on this computer (view only)."));
        }

        long applied = 0, dropped = 0;
        await foreach (var ev in requestStream.ReadAllAsync(context.CancellationToken))
        {
            if (!consent.HasActiveGrant(key)) break;
            // Between two streams (display / preset switch) no banner is shown: drop, don't inject
            if (!consent.IsViewing(key) || !AgentPreferences.RemoteControlAllowed) { dropped++; continue; }
            InputInjector.Apply(ev, _activeMonitorIndex);
            applied++;
        }
        log.Write($"[input] applied {applied} input events from '{op}'{(dropped > 0 ? $" ({dropped} dropped outside a viewing session)" : "")}");
        return new InputAck { EventsApplied = applied };
    }

    /// <summary>
    /// "Match my display": same gate as SendInput (grant + open viewing session) for a change; a restore only
    /// needs the grant (putting the original mode back is always allowed). Audited in the activity log.
    /// </summary>
    public override Task<DisplayResolutionReply> SetDisplayResolution(DisplayResolutionRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var key = KeyOf(context);
        if (!consent.HasActiveGrant(key) || (!request.Restore && !consent.IsViewing(key)))
        {
            log.Write($"[display] refused a resolution change from '{op}': no active viewing / control session");
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active viewing session. Start screen sharing first."));
        }
        if (request.MonitorIndex < 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Pick a single display (the all-displays view cannot be resized)."));
        if (!request.Restore && HomeRms.Shared.Display.DisplayModes.Validate(request.Width, request.Height) is { } invalid)
            throw new RpcException(new Status(StatusCode.InvalidArgument, invalid));

        log.Write(request.Restore
            ? $"[display] '{op}' asked to restore the resolution of display {request.MonitorIndex + 1}"
            : $"[display] '{op}' asked for {request.Width}x{request.Height} on display {request.MonitorIndex + 1}");
        return Task.FromResult(request.Restore
            ? display.Restore(request.MonitorIndex, op)
            : display.Change(request.MonitorIndex, request.Width, request.Height, op));
    }

    public override async Task Shell(
        IAsyncStreamReader<ShellInput> requestStream, IServerStreamWriter<ShellOutput> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        log.Write($"[shell] '{op}' opened a remote shell");

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoLogo -NoProfile -NonInteractive -Command -",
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
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buffer)) > 0)
                {
                    await writeLock.WaitAsync();
                    try { await responseStream.WriteAsync(new ShellOutput { Data = new string(buffer, 0, n), IsError = isError }); }
                    catch { break; }
                    finally { writeLock.Release(); }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* process killed */ }
        }

        proc.Start();
        var outTask = Pump(proc.StandardOutput, false);
        var errTask = Pump(proc.StandardError, true);
        var stopped = false;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        // "Stop session" on the device ends every open shell (process and call)
        using var revocation = consent.RegisterRevocable(() =>
        {
            stopped = true;
            KillTree(proc);
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { }
        });

        try
        {
            try
            {
                await foreach (var input in requestStream.ReadAllAsync(stopCts.Token))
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
            catch (IOException) when (proc.HasExited) { /* shell exited (or was stopped) while input was pending */ }

            // Close / end of stream: let what was sent finish (scripts that send Data + Close at once
            // still get their output), then end. Kill only on timeout or cancellation.
            try { proc.StandardInput.Close(); } catch { }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            timeout.CancelAfter(ShellDrainTimeout);
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                log.Write(context.CancellationToken.IsCancellationRequested
                    ? $"[shell] '{op}' disconnected — stopping the shell"
                    : $"[shell] '{op}': shell still running {ShellDrainTimeout.TotalSeconds:0} s after close — stopping it");
            }
        }
        catch (OperationCanceledException) { /* client disconnected */ }
        finally
        {
            KillTree(proc);
            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        log.Write(stopped ? $"[shell] remote shell of '{op}' was stopped on this computer" : $"[shell] '{op}' closed the remote shell");
    }

    private static readonly TimeSpan ShellDrainTimeout = TimeSpan.FromSeconds(120);

    private static void KillTree(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    private const long MaxDeployBytes = 512L * 1024 * 1024; // 512 MB limit against disk exhaustion
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".ps1", ".cmd", ".bat"
    };

    public override async Task<DeployResult> DeployPackage(
        IAsyncStreamReader<PackageChunk> requestStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        // Elevated agent: stage in an admin-only folder, otherwise unprivileged code could swap the
        // package between upload and the elevated launch. Unelevated: the per-user folder (same
        // privilege as the agent itself; never the shared %TEMP%).
        string deployDir;
        try
        {
            deployDir = SecureDirectory.IsElevated()
                ? SecureDirectory.GetAdminOnlySubdirectory("DeployStaging")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS", "DeployStaging");
            Directory.CreateDirectory(deployDir);
        }
        catch (Exception ex)
        {
            log.Write($"[deploy] refused: no safe staging folder ({ex.Message})");
            return new DeployResult { Success = false, ExitCode = -1, Output = $"No safe staging folder for the package: {ex.Message}" };
        }

        string fileName = "installer.exe";
        string customArgs = "";
        int timeoutSec = 300;
        var tempPath = Path.Combine(deployDir, $"pkg_{Guid.NewGuid():N}.tmp");
        long totalBytes = 0;
        FileStream? hold = null;
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);

        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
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
                        {
                            throw new InvalidOperationException($"Package exceeds maximum allowed size ({MaxDeployBytes / (1024 * 1024)} MB).");
                        }
                        chunk.Data.WriteTo(fs);
                        sha.AppendData(chunk.Data.Span);
                    }
                }
            }

            var ext = Path.GetExtension(fileName);
            if (!AllowedExtensions.Contains(ext))
            {
                return new DeployResult
                {
                    Success = false,
                    ExitCode = -1,
                    CommandLine = fileName,
                    Output = $"Blocked unsupported file extension '{ext}'. Allowed: .exe, .msi, .msp, .ps1, .cmd, .bat."
                };
            }

            if (totalBytes == 0)
            {
                return new DeployResult
                {
                    Success = false,
                    ExitCode = -1,
                    Output = "Uploaded package was empty (0 bytes)."
                };
            }

            var finalPath = Path.Combine(deployDir, $"{Guid.NewGuid():N}_{fileName}");
            File.Move(tempPath, finalPath, overwrite: false);
            tempPath = finalPath;

            // Hold the package open (others may only read it — no write, no delete/rename) until the
            // installer has exited, and make sure what is on disk is exactly what was uploaded.
            var uploadedHash = sha.GetHashAndReset();
            hold = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var onDiskHash = await System.Security.Cryptography.SHA256.HashDataAsync(hold, context.CancellationToken);
            if (!onDiskHash.AsSpan().SequenceEqual(uploadedHash))
                throw new InvalidDataException("The staged package changed after upload — refusing to run it.");

            var (exeFile, finalArgs, displayCmd) = BuildSilentCommand(finalPath, fileName, customArgs);
            log.Write($"[deploy] '{op}' deploying '{fileName}' ({totalBytes / 1024} KB) -> {displayCmd}");

            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exeFile,
                    Arguments = finalArgs,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = deployDir
                }
            };

            proc.Start();
            using var revocation = consent.RegisterRevocable(() => KillTree(proc)); // "Stop session" ends it
            var stdOutTask = proc.StandardOutput.ReadToEndAsync();
            var stdErrTask = proc.StandardError.ReadToEndAsync();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                KillTree(proc);
                log.Write($"[deploy] '{fileName}' timed out after {timeoutSec}s");
                return new DeployResult
                {
                    Success = false,
                    ExitCode = -2,
                    CommandLine = displayCmd,
                    Output = $"Installer timed out after {timeoutSec} seconds."
                };
            }

            var stdOut = await stdOutTask;
            var stdErr = await stdErrTask;
            var code = proc.ExitCode;
            // Exit codes 0, 1641 (reboot initiated), and 3010 (reboot required) are standard Windows installer success codes
            var ok = code is 0 or 1641 or 3010;
            var combined = string.Join("\r\n", new[] { stdOut.Trim(), stdErr.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
            if (string.IsNullOrWhiteSpace(combined))
                combined = ok ? $"Silent installation completed successfully (Exit Code {code})." : $"Installer exited with code {code}.";

            log.Write($"[deploy] '{fileName}' finished (exit={code}, ok={ok})");
            return new DeployResult
            {
                Success = ok,
                ExitCode = code,
                CommandLine = displayCmd,
                Output = combined
            };
        }
        catch (Exception ex)
        {
            log.Write($"[deploy] error installing '{fileName}': {ex.Message}");
            return new DeployResult
            {
                Success = false,
                ExitCode = -1,
                CommandLine = fileName,
                Output = ex.Message
            };
        }
        finally
        {
            hold?.Dispose();
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static (string Exe, string Args, string Display) BuildSilentCommand(string fullPath, string fileName, string customArgs)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var auto = string.IsNullOrWhiteSpace(customArgs) || string.Equals(customArgs, "AUTO", StringComparison.OrdinalIgnoreCase);

        if (ext == ".msi")
        {
            var msiFlags = auto ? "/qn /norestart" : customArgs;
            var args = $"/i \"{fullPath}\" {msiFlags}";
            return ("msiexec.exe", args, $"msiexec.exe /i \"{fileName}\" {msiFlags}");
        }

        if (ext == ".msp")
        {
            var mspFlags = auto ? "/qn /norestart" : customArgs;
            var args = $"/p \"{fullPath}\" {mspFlags}";
            return ("msiexec.exe", args, $"msiexec.exe /p \"{fileName}\" {mspFlags}");
        }

        if (ext == ".ps1")
        {
            var extra = auto ? "" : $" {customArgs}";
            var psArgs = $"-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{fullPath}\"{extra}";
            return ("powershell.exe", psArgs, $"powershell.exe -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{fileName}\"{extra}");
        }

        if (ext is ".cmd" or ".bat")
        {
            var extra = auto ? "" : $" {customArgs}";
            var cmdArgs = $"/d /s /c \"\"{fullPath}\"{extra}\"";
            return ("cmd.exe", cmdArgs, $"cmd.exe /d /c \"{fileName}\"{extra}");
        }

        var flags = auto ? DetectExeSilentFlags(fullPath) : customArgs;
        return (fullPath, flags, $"{fileName} {flags}".Trim());
    }

    private static string DetectExeSilentFlags(string exePath)
    {
        try
        {
            // Inspect up to first 4 MB of the binary for known installer engine markers
            using var fs = File.OpenRead(exePath);
            var len = (int)Math.Min(fs.Length, 4 * 1024 * 1024);
            var buf = new byte[len];
            _ = fs.Read(buf, 0, len);
            var ascii = System.Text.Encoding.Latin1.GetString(buf);

            if (ascii.Contains("Inno Setup", StringComparison.OrdinalIgnoreCase))
                return "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-";
            if (ascii.Contains("Nullsoft", StringComparison.OrdinalIgnoreCase) || ascii.Contains("NSIS", StringComparison.Ordinal))
                return "/S";
            if (ascii.Contains("WixBurn", StringComparison.OrdinalIgnoreCase) || ascii.Contains("Burn v", StringComparison.OrdinalIgnoreCase))
                return "/quiet /norestart";
            if (ascii.Contains("InstallShield", StringComparison.OrdinalIgnoreCase))
                return "/s /v\"/qn /norestart\"";
        }
        catch { }

        return "/S";
    }

    public override Task<KillProcessResult> KillProcess(KillProcessRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        try
        {
            using var p = Process.GetProcessById(request.Pid);
            var name = p.ProcessName;
            p.Kill(entireProcessTree: true);
            log.Write($"[process] '{op}' terminated process '{name}' (PID {request.Pid})");
            return Task.FromResult(new KillProcessResult
            {
                Success = true,
                Message = $"Terminated '{name}' (PID {request.Pid})."
            });
        }
        catch (Exception ex)
        {
            log.Write($"[process] '{op}' failed to terminate PID {request.Pid}: {ex.Message}");
            return Task.FromResult(new KillProcessResult
            {
                Success = false,
                Message = ex.Message
            });
        }
    }

    public override Task<ClipboardData> GetClipboard(Empty request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        // Reading the clipboard (passwords, files) needs the same on-device grant as live clipboard sync
        if (!consent.HasActiveGrant(KeyOf(context)))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active grant. Start screen sharing first."));
        var data = RunSta(() =>
        {
            var res = new ClipboardData();
            if (Clipboard.ContainsFileDropList())
            {
                long total = 0;
                foreach (string? path in Clipboard.GetFileDropList())
                {
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                    var fi = new FileInfo(path);
                    if (total + fi.Length > 25 * 1024 * 1024) break;
                    total += fi.Length;
                    res.Files.Add(new ClipboardFile
                    {
                        FileName = fi.Name,
                        Data = Google.Protobuf.ByteString.CopyFrom(File.ReadAllBytes(path))
                    });
                }
            }
            if (res.Files.Count == 0 && Clipboard.ContainsText())
                res.Text = Clipboard.GetText();
            return res;
        }) ?? new ClipboardData();

        log.Write(data.Files.Count > 0
            ? $"[clipboard] '{op}' copied {data.Files.Count} file(s) from this computer"
            : $"[clipboard] '{op}' copied clipboard text from this computer ({data.Text.Length} chars)");
        return Task.FromResult(data);
    }

    public override Task<ClipboardAck> SetClipboard(ClipboardData request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        if (request.Files.Count > 0)
        {
            var stageDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HomeRMS", "ClipboardStaging", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(stageDir);

            var paths = new System.Collections.Specialized.StringCollection();
            foreach (var f in request.Files)
            {
                var safeName = Path.GetFileName(f.FileName);
                if (string.IsNullOrWhiteSpace(safeName)) continue;
                var dest = Path.Combine(stageDir, safeName);
                File.WriteAllBytes(dest, f.Data.ToByteArray());
                paths.Add(dest);
            }

            var filesOk = paths.Count > 0 && RunSta(() =>
            {
                Clipboard.SetFileDropList(paths);
                return true;
            });
            log.Write($"[clipboard] '{op}' pasted {paths.Count} file(s) to this computer's clipboard (CF_HDROP)");
            return Task.FromResult(new ClipboardAck { Success = filesOk });
        }

        var text = request.Text ?? "";
        if (text.Length > 1024 * 1024)
            text = text[..(1024 * 1024)];

        var ok = RunSta(() =>
        {
            if (string.IsNullOrEmpty(text))
                Clipboard.Clear();
            else
                Clipboard.SetText(text);
            return true;
        });

        if (ok) Volatile.Write(ref _lastClipboardFromOperator, text);
        log.Write($"[clipboard] '{op}' pasted clipboard text to this computer ({text.Length} chars)");
        return Task.FromResult(new ClipboardAck { Success = ok });
    }

    // Text the operator last put on this PC's clipboard — not echoed back by WatchClipboard
    private static string? _lastClipboardFromOperator;

    /// <summary>
    /// Live clipboard: sends text to the operator every time something is copied on this PC
    /// (Ctrl+C, right-click → Copy, any app). Only while the operator holds an active grant;
    /// every transfer is written to the visible activity log.
    /// </summary>
    public override async Task WatchClipboard(Empty request, IServerStreamWriter<ClipboardData> responseStream, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var key = KeyOf(context);
        if (!consent.HasActiveGrant(key) || !consent.IsViewing(key))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No active viewing session. Start screen sharing first."));

        log.Write($"[clipboard] live copy/paste sync started for '{op}'");
        var lastSeq = GetClipboardSequenceNumber();
        string? lastSent = null;
        var lastViewing = Stopwatch.StartNew();
        try
        {
            while (!context.CancellationToken.IsCancellationRequested && consent.HasActiveGrant(key))
            {
                await Task.Delay(250, context.CancellationToken);

                // Only while the banner is up (short grace for a display / preset switch)
                if (consent.IsViewing(key)) lastViewing.Restart();
                else if (lastViewing.Elapsed > TimeSpan.FromSeconds(5)) break;
                else continue;

                var seq = GetClipboardSequenceNumber();
                if (seq == lastSeq) continue;
                lastSeq = seq;

                var text = RunSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
                if (string.IsNullOrEmpty(text) || text == lastSent || text == Volatile.Read(ref _lastClipboardFromOperator))
                    continue;
                if (text.Length > 1024 * 1024)
                    text = text[..(1024 * 1024)];

                lastSent = text;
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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    // Rate-limited (per peer address) TOTP pairing; see ControllerPairing.
    public override Task<PairResult> PairWith2Fa(PairRequest request, ServerCallContext context) =>
        Task.FromResult(pairing.PairWith2Fa(request, context));

    // ---------------- Winget ----------------
    public override Task RunWinget(WingetRequest request, IServerStreamWriter<WingetProgress> responseStream, ServerCallContext context) =>
        WingetRunner.RunAsync(request, responseStream, context, OperatorOf(context), log.Write);

    public override Task UpgradeAll(UpgradeAllRequest request, IServerStreamWriter<WingetProgress> responseStream, ServerCallContext context) =>
        PackageUpgrader.RunAsync(request, responseStream, context, OperatorOf(context), log.Write);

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
        TelemetryStreamer.RunAsync(new TelemetrySampler(), request, responseStream, context, OperatorOf(context), log.Write);

    // ---------------- Hosts file & website blocker ----------------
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

    public override Task<ClipboardAck> SetPrivacyMode(PrivacyModeRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var key = KeyOf(context);
        if (!request.Enabled)
        {
            // Turning the curtain OFF never needs a prompt
            PrivacyCurtain.Disable();
            log.Write($"[privacy] '{op}' set Privacy Mode = False");
            return Task.FromResult(new ClipboardAck { Success = true });
        }

        if (!consent.RequestGrant(key, op, "enable privacy mode (blank screen & lock input)", context.CancellationToken, PeerOf(context)))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Privacy mode was declined."));

        var generation = PrivacyCurtain.Enable(PrivacyCurtain.BuildBannerText(op, request.BannerText), onLocalEscape: () =>
        {
            log.Write("[privacy] curtain removed with the local escape hotkey — stopping the session");
            consent.RevokeAll();
        });
        StartCurtainWatchdog(key, op, generation);
        log.Write($"[privacy] '{op}' set Privacy Mode = True");
        return Task.FromResult(new ClipboardAck { Success = true });
    }

    /// <summary>Grace for a curtain without an open viewing stream (enable before viewing, display switch).</summary>
    private static readonly TimeSpan CurtainNoViewerGrace = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The curtain lives only as long as the session: it is lifted on Stop session, when the grant
    /// expires, and when the controller has had no viewing stream open for a short while (call ended /
    /// controller disconnected).
    /// </summary>
    private void StartCurtainWatchdog(string key, string op, long generation)
    {
        var revocation = consent.RegisterRevocable(() =>
        {
            if (PrivacyCurtain.Generation == generation) PrivacyCurtain.Disable();
        });
        _ = Task.Run(async () =>
        {
            try
            {
                var lastViewing = Stopwatch.StartNew();
                while (PrivacyCurtain.Generation == generation)
                {
                    await Task.Delay(1000);
                    if (PrivacyCurtain.Generation != generation) break;
                    string? reason = null;
                    if (!consent.HasActiveGrant(key)) reason = "the grant expired or was revoked";
                    else if (consent.IsViewing(key)) lastViewing.Restart();
                    else if (lastViewing.Elapsed > CurtainNoViewerGrace) reason = "the remote session ended";
                    if (reason is null) continue;
                    PrivacyCurtain.Disable();
                    log.Write($"[privacy] curtain of '{op}' lifted: {reason}");
                    break;
                }
            }
            finally { revocation.Dispose(); }
        });
    }

    public override async Task<SystemOpResult> SystemOp(SystemOpRequest request, ServerCallContext context)
    {
        var op = OperatorOf(context);
        var detail = string.IsNullOrWhiteSpace(request.Target) ? "" : $" target='{Trunc(request.Target)}'";
        var extra = string.IsNullOrWhiteSpace(request.Extra) ? "" : $" extra='{Trunc(request.Extra)}'";
        log.Write($"[system] '{op}' requested {request.Area}/{request.Action}{detail}{extra}");

        var result = await SystemOps.RunAsync(request, context.CancellationToken, updater);
        log.Write($"[system] {request.Area}/{request.Action} -> {(result.Success ? "OK" : "FAILED: " + Trunc(result.Message.Split('\n')[0]))}");
        return result;

        static string Trunc(string s) => s.Length <= 120 ? s : s[..120] + "…";
    }

    private static T? RunSta<T>(Func<T> func)
    {
        T? result = default;
        var thread = new Thread(() =>
        {
            try { result = func(); }
            catch { }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(2000);
        return result;
    }
}
