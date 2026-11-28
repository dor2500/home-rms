using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HomeRms.Controller.Models;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Services;

public sealed record AgentlessDisk(string Name, double TotalGb, double FreeGb);
public sealed record AgentlessApp(string Name, string Version, string Publisher);
public sealed record AgentlessInventory(string MachineName, string OsVersion, string CpuName, string GpuName, double TotalRamGb, List<AgentlessDisk> Disks, List<AgentlessApp> Apps);
public sealed record AgentlessUpdate(string UpdateId, string Title, string Kb, double SizeMb, bool RebootRequired);

/// <summary>
/// Executes management operations against Agentless Windows endpoints over WinRM (WSMan/CIM),
/// SMB, and embedded/launched RDP with DPAPI-protected credentials.
/// </summary>
public sealed class AgentlessService
{
    public async Task<(bool Ok, string Message, double Cpu, double Ram, string Os, string User, int LatencyMs)> ProbeAsync(
        MachineProfile profile, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(profile.Host, 1200);
            var latency = reply.Status == IPStatus.Success ? (int)reply.RoundtripTime : 0;

            var script = """
                $os = Get-CimInstance Win32_OperatingSystem
                $cpu = (Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
                $total = [double]$os.TotalVisibleMemorySize
                $free = [double]$os.FreePhysicalMemory
                $ram = if ($total -gt 0) { [math]::Round((($total - $free) / $total) * 100, 1) } else { 0 }
                $usr = (Get-CimInstance Win32_ComputerSystem).UserName
                [PSCustomObject]@{
                    Os = "$($os.Caption) ($($os.Version))"
                    User = if ($usr) { $usr } else { $env:USERNAME }
                    Cpu = [double]$cpu
                    Ram = [double]$ram
                } | ConvertTo-Json -Compress
                """;

            var (ok, stdout, stderr) = await InvokeWinRmAsync(profile, script, ct, timeoutMs: 9000);
            sw.Stop();
            if (!ok)
                return (false, string.IsNullOrWhiteSpace(stderr) ? "WinRM unreachable" : stderr.Trim(), 0, 0, "Windows", "", (int)sw.ElapsedMilliseconds);

            using var doc = JsonDocument.Parse(stdout.Trim());
            var root = doc.RootElement;
            return (true, "WinRM Ready",
                root.TryGetProperty("Cpu", out var c) ? c.GetDouble() : 0,
                root.TryGetProperty("Ram", out var r) ? r.GetDouble() : 0,
                root.TryGetProperty("Os", out var o) ? o.GetString() ?? "Windows" : "Windows",
                root.TryGetProperty("User", out var u) ? u.GetString() ?? "" : "",
                latency > 0 ? latency : (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, 0, 0, "Windows", "", (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<(bool Ok, string Output)> RunShellAsync(MachineProfile profile, string command, CancellationToken ct = default, int timeoutMs = 60000)
    {
        var (ok, stdout, stderr) = await InvokeWinRmAsync(profile, command, ct, timeoutMs: timeoutMs);
        var combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout
            : string.IsNullOrWhiteSpace(stdout) ? stderr : $"{stdout.TrimEnd()}\n{stderr}";
        return (ok, combined);
    }

    public async Task<AgentlessInventory?> GetInventoryAsync(MachineProfile profile, CancellationToken ct = default)
    {
        var script = """
            $cs = Get-CimInstance Win32_ComputerSystem
            $os = Get-CimInstance Win32_OperatingSystem
            $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
            $gpu = Get-CimInstance Win32_VideoController | Select-Object -First 1
            $disks = Get-CimInstance Win32_LogicalDisk -Filter "DriveType=3" | ForEach-Object {
                [PSCustomObject]@{
                    Name = $_.DeviceID
                    TotalGb = [math]::Round($_.Size / 1GB, 1)
                    FreeGb = [math]::Round($_.FreeSpace / 1GB, 1)
                }
            }
            $apps = Get-ItemProperty HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*, HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\* -ErrorAction SilentlyContinue |
                Where-Object { $_.DisplayName } |
                Select-Object -First 250 DisplayName, DisplayVersion, Publisher |
                ForEach-Object {
                    [PSCustomObject]@{
                        Name = "$($_.DisplayName)"
                        Version = "$($_.DisplayVersion)"
                        Publisher = "$($_.Publisher)"
                    }
                }
            [PSCustomObject]@{
                Hostname = $cs.Name
                Os = "$($os.Caption) $($os.OSArchitecture)"
                Cpu = "$($cpu.Name)"
                Gpu = "$($gpu.Name)"
                RamGb = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
                Disks = @($disks)
                Apps = @($apps)
            } | ConvertTo-Json -Depth 4 -Compress
            """;

        var (ok, stdout, _) = await InvokeWinRmAsync(profile, script, ct, timeoutMs: 25000);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return null;

        try
        {
            using var doc = JsonDocument.Parse(stdout.Trim());
            var root = doc.RootElement;
            var diskList = new List<AgentlessDisk>();
            var appList = new List<AgentlessApp>();

            if (root.TryGetProperty("Disks", out var disks) && disks.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in disks.EnumerateArray())
                {
                    diskList.Add(new AgentlessDisk(
                        d.TryGetProperty("Name", out var dn) ? dn.GetString() ?? "" : "",
                        d.TryGetProperty("TotalGb", out var dt) ? dt.GetDouble() : 0,
                        d.TryGetProperty("FreeGb", out var df) ? df.GetDouble() : 0));
                }
            }

            if (root.TryGetProperty("Apps", out var apps) && apps.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in apps.EnumerateArray())
                {
                    appList.Add(new AgentlessApp(
                        a.TryGetProperty("Name", out var an) ? an.GetString() ?? "" : "",
                        a.TryGetProperty("Version", out var av) ? av.GetString() ?? "" : "",
                        a.TryGetProperty("Publisher", out var ap) ? ap.GetString() ?? "" : ""));
                }
            }

            return new AgentlessInventory(
                root.TryGetProperty("Hostname", out var hn) ? hn.GetString() ?? profile.Host : profile.Host,
                root.TryGetProperty("Os", out var os) ? os.GetString() ?? "Windows" : "Windows",
                root.TryGetProperty("Cpu", out var cpu) ? cpu.GetString() ?? "" : "",
                root.TryGetProperty("Gpu", out var gpu) ? gpu.GetString() ?? "" : "",
                root.TryGetProperty("RamGb", out var ram) ? ram.GetDouble() : 0,
                diskList,
                appList);
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<AgentlessUpdate>> CheckUpdatesAsync(MachineProfile profile, CancellationToken ct = default)
    {
        var script = """
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            $res = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")
            $items = foreach ($u in $res.Updates) {
                $kb = if ($u.KBArticleIDs.Count -gt 0) { "KB" + $u.KBArticleIDs.Item(0) } else { "" }
                [PSCustomObject]@{
                    Id = $u.Identity.UpdateID
                    Title = $u.Title
                    Kb = $kb
                    SizeMb = [math]::Round($u.MaxDownloadSize / 1MB, 1)
                    IsRebootRequired = [bool]$u.RebootRequired
                }
            }
            @($items) | ConvertTo-Json -Compress
            """;

        var list = new List<AgentlessUpdate>();
        var (ok, stdout, _) = await InvokeWinRmAsync(profile, script, ct, timeoutMs: 45000);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return list;

        try
        {
            using var doc = JsonDocument.Parse(stdout.Trim());
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    AddUpdate(el);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddUpdate(doc.RootElement);
            }
        }
        catch { }

        return list;

        void AddUpdate(JsonElement el)
        {
            list.Add(new AgentlessUpdate(
                el.TryGetProperty("Id", out var id) ? id.GetString() ?? "" : "",
                el.TryGetProperty("Title", out var t) ? t.GetString() ?? "" : "",
                el.TryGetProperty("Kb", out var kb) ? kb.GetString() ?? "" : "",
                el.TryGetProperty("SizeMb", out var sz) ? sz.GetDouble() : 0,
                el.TryGetProperty("IsRebootRequired", out var rb) && rb.GetBoolean()));
        }
    }

    public async Task<(bool Ok, string Message)> InstallAgentRemotelyAsync(
        MachineProfile profile, string controllerFingerprint, Action<string> onLog, CancellationToken ct = default)
    {
        onLog($"Preparing remote Agent deployment on {profile.Host} via WinRM...");
        var pin = HomeRms.Shared.Security.ControllerIdentity.NormalizeFingerprint(controllerFingerprint ?? ""); // hex only: nothing else reaches the script
        var pinArg = pin.Length == 64 ? $" --pin {pin}" : "";
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $dir = 'C:\ProgramData\HomeRmsAgent'
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
            $exe = Join-Path $dir 'HomeRmsAgent.exe'
            Write-Output 'Downloading latest HomeRmsAgent.exe from GitHub Releases...'
            $rel = Invoke-RestMethod 'https://api.github.com/repos/dor2500/home-rms/releases/latest' -Headers @{ 'User-Agent' = 'HomeRms-Deploy' }
            $asset = $rel.assets | Where-Object { $_.name -eq 'HomeRmsAgent.exe' } | Select-Object -First 1
            if (-not $asset) { throw 'HomeRmsAgent.exe asset not found in latest release.' }
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $exe -UseBasicParsing
            Write-Output 'Adding Windows Firewall rule for TCP 7443...'
            netsh advfirewall firewall delete rule name="Home RMS Agent" | Out-Null
            netsh advfirewall firewall add rule name="Home RMS Agent" dir=in action=allow protocol=TCP localport=7443 | Out-Null
            Write-Output 'Installing Home RMS Agent as Windows Service (LocalSystem)...'
            & $exe --install-service{{pinArg}} --auto-consent
            Write-Output 'Agent service installed and started.'
            """;

        var (ok, stdout, stderr) = await InvokeWinRmAsync(profile, script, ct, timeoutMs: 120000);
        if (!string.IsNullOrWhiteSpace(stdout)) onLog(stdout.Trim());
        if (!string.IsNullOrWhiteSpace(stderr)) onLog(stderr.Trim());
        return (ok, ok ? L.T("Agent installed as Windows Service on port 7443.") : L.T("Remote Agent installation failed."));
    }

    public void LaunchRdpSession(MachineProfile profile, bool multimon)
    {
        var user = profile.Username;
        var pass = profile.GetPlainPassword();
        var target = $"TERMSRV/{profile.Host}";
        // Written with CredWrite (never as a cmdkey /pass: command line, which any process can read),
        // session-only, and removed again once mstsc had time to pick it up.
        var stored = !string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(pass) && RdpCredentials.Write(target, user, pass);

        try
        {
            var args = multimon ? $"/v:{profile.Host} /multimon" : $"/v:{profile.Host}";
            Process.Start(new ProcessStartInfo("mstsc.exe", args) { UseShellExecute = true });
        }
        catch
        {
            if (stored) RdpCredentials.Delete(target);
            throw;
        }

        if (stored)
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(15000); }
                finally { RdpCredentials.Delete(target); }
            });
        }
    }

    /// <summary>Generic "TERMSRV/host" credentials via the Windows Credential Manager API (like cmdkey /generic).</summary>
    public static class RdpCredentials
    {
        private const int CredTypeGeneric = 1;
        private const int CredPersistSession = 1;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct Credential
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string? Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string UserName;
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref Credential credential, int flags);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, int type, int flags);

        public static bool Write(string target, string user, string password)
        {
            var blob = Encoding.Unicode.GetBytes(password);
            var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(blob.Length);
            try
            {
                System.Runtime.InteropServices.Marshal.Copy(blob, 0, ptr, blob.Length);
                var cred = new Credential
                {
                    Type = CredTypeGeneric,
                    TargetName = target,
                    UserName = user,
                    CredentialBlob = ptr,
                    CredentialBlobSize = blob.Length,
                    Persist = CredPersistSession,
                };
                return CredWrite(ref cred, 0);
            }
            finally
            {
                // Wipe the plaintext copies we made.
                System.Runtime.InteropServices.Marshal.Copy(new byte[blob.Length], 0, ptr, blob.Length);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
                Array.Clear(blob);
            }
        }

        public static bool Delete(string target)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (CredDelete(target, CredTypeGeneric, 0)) return true;
                if (System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 1168) return true; // ERROR_NOT_FOUND: already gone
                Thread.Sleep(200);
            }
            return false;
        }
    }

    /// <summary>
    /// PowerShell that defines <c>$cred</c> for the given account. User name and password travel as
    /// Base64 (UTF-8) literals, so no character in them (quotes, <c>'@</c>, <c>$</c>, backticks, line
    /// breaks) can end a string early or inject code.
    /// </summary>
    public static string BuildCredentialPrelude(string? user, string? password) => $$"""
        $secPass = ConvertTo-SecureString ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{B64(password)}}'))) -AsPlainText -Force
        $cred = New-Object System.Management.Automation.PSCredential(([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{B64(user)}}'))), $secPass)
        """;

    /// <summary>
    /// The local PowerShell that runs <paramref name="scriptBody"/> on <paramref name="host"/> via
    /// Invoke-Command. The body is decoded from Base64 into a script block, so an unbalanced brace in
    /// it can never close the block early and run the remainder on THIS (controller) machine.
    /// </summary>
    public static string BuildWinRmWrapper(string? user, string? password, string host, string scriptBody) => $$"""
        $ErrorActionPreference = 'Continue'
        {{BuildCredentialPrelude(user, password)}}
        $opt = New-PSSessionOption -SkipCACheck -SkipCNCheck -SkipRevocationCheck
        $sb = [ScriptBlock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{B64(scriptBody)}}')))
        $target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{B64(host)}}'))
        try {
            Invoke-Command -ComputerName $target -Credential $cred -SessionOption $opt -ScriptBlock $sb
        } catch {
            Write-Error $_
            exit 1
        }
        """;

    private static string B64(string? value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));

    public async Task<(bool Ok, string Stdout, string Stderr)> InvokeWinRmAsync(
        MachineProfile profile, string scriptBody, CancellationToken ct, int timeoutMs = 30000)
    {
        var wrapper = BuildWinRmWrapper(profile.Username, profile.GetPlainPassword(), profile.Host, scriptBody);
        if (scriptBody.Length > MaxScriptChars)
            return (false, "", L.T("The script is too large to send over WinRM ({0:N0} characters; the limit is {1:N0}).", scriptBody.Length, MaxScriptChars));
        return await RunLocalPowerShellAsync(wrapper, ct, timeoutMs);
    }

    public const int MaxScriptChars = 1_000_000;
    public const int MaxOutputChars = 4 * 1024 * 1024;

    /// <summary>
    /// Runs <paramref name="script"/> in Windows PowerShell. The script (which embeds WinRM credentials) is
    /// sent on stdin (<c>-Command -</c>) as one Base64 line, never on the command line where any local
    /// process could read it. Each output stream is capped at <see cref="MaxOutputChars"/>.
    /// </summary>
    public static async Task<(bool Ok, string Stdout, string Stderr)> RunLocalPowerShellAsync(string script, CancellationToken ct, int timeoutMs = 30000)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // If the Controller was started from a PowerShell 7 terminal, the inherited PSModulePath points
        // at PS7 modules and Windows PowerShell fails to load its own (e.g. ConvertTo-SecureString).
        psi.Environment.Remove("PSModulePath");

        using var proc = Process.Start(psi);
        if (proc is null) return (false, "", L.T("Failed to start PowerShell."));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        var outTask = ReadCappedAsync(proc.StandardOutput, MaxOutputChars, cts.Token);
        var errTask = ReadCappedAsync(proc.StandardError, MaxOutputChars, cts.Token);
        try
        {
            // One line: the stdin reader never sees a multi-line construct, and the script runs as a
            // whole. 'exit N' sets the exit code; the trailing check keeps -Command semantics (a failing
            // last statement exits 1), as with the former -EncodedCommand invocation.
            var body = script + "\nif (-not $?) { exit 1 }";
            var line = "[Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
                       $". ([ScriptBlock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{B64(body)}'))))";
            await proc.StandardInput.WriteLineAsync(line.AsMemory(), cts.Token);
            proc.StandardInput.Close();

            await proc.WaitForExitAsync(cts.Token);
            var stdout = await outTask;
            var stderr = await errTask;
            return (proc.ExitCode == 0, stdout, stderr);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            try { proc.Kill(true); } catch { }
            return (false, "", ex is IOException ? L.T("PowerShell failed: {0}", ex.Message) : L.T("WinRM command timed out or was cancelled."));
        }
    }

    /// <summary>Reads a stream to the end (so the child never blocks on a full pipe) but keeps at most <paramref name="maxChars"/>.</summary>
    private static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            var room = maxChars - sb.Length;
            if (room > 0) sb.Append(buffer, 0, Math.Min(room, read));
            if (read > room) truncated = true;
        }
        if (truncated) sb.Append("\n[output truncated]");
        return sb.ToString();
    }

}
