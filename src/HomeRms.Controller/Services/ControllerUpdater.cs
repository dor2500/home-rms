using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Services;

public sealed record AvailableUpdate(string Tag, Version Version, string DownloadUrl, bool IsZip = false, string? ChecksumUrl = null, string AssetName = "HomeRmsController.exe");

/// <summary>
/// Checks GitHub Releases (dor2500/home-rms) for newer versions of HomeRmsController
/// and performs a one-click in-place self-update & restart.
/// </summary>
public static class ControllerUpdater
{
    private const string LatestReleaseApi = "https://api.github.com/repos/dor2500/home-rms/releases/latest";
    private const string ZipAssetName = "HomeRmsController-win-x64.zip";
    private const string ExeAssetName = "HomeRmsController.exe";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, v.Build);
        }
    }

    public static async Task<AvailableUpdate?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HomeRmsController-Updater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var json = await http.GetStringAsync(LatestReleaseApi, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        if (!TryParseReleaseVersion(tag, out var remoteVersion))
            return null;

        if (remoteVersion <= CurrentVersion)
            return null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            string? zipUrl = null;
            string? exeUrl = null;
            string? shaUrl = null;
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(url)) continue;

                if (string.Equals(name, ZipAssetName, StringComparison.OrdinalIgnoreCase)) zipUrl = url;
                else if (string.Equals(name, ExeAssetName, StringComparison.OrdinalIgnoreCase)) exeUrl = url;
                else if (string.Equals(name, "checksums.sha256", StringComparison.OrdinalIgnoreCase)) shaUrl = url;
            }
            if (!string.IsNullOrWhiteSpace(zipUrl))
                return new AvailableUpdate(tag, remoteVersion, zipUrl, IsZip: true, ChecksumUrl: shaUrl, AssetName: ZipAssetName);
            if (!string.IsNullOrWhiteSpace(exeUrl))
                return new AvailableUpdate(tag, remoteVersion, exeUrl, IsZip: false, ChecksumUrl: shaUrl, AssetName: ExeAssetName);
        }

        return null;
    }

    public static async Task DownloadAndApplyAsync(AvailableUpdate update, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            throw new InvalidOperationException("Cannot determine current executable path.");

        // Never install without a published checksum: the SHA-256 is the only integrity check of the download.
        if (string.IsNullOrWhiteSpace(update.ChecksumUrl))
            throw new InvalidDataException("This release has no checksums.sha256 asset. Update aborted for security; install it manually.");

        // File names come only from the parsed version (never from the raw release tag).
        var version = $"{update.Version.Major}.{update.Version.Minor}.{Math.Max(0, update.Version.Build)}";
        onProgress?.Invoke($"Downloading {version} (0%)…");

        // The controller runs elevated: stage in an administrators-only folder, so a non-elevated process of
        // this user cannot swap the staged executable between verification and the elevated copy.
        var updateDir = PrepareSecureStagingDirectory();

        var downloadPath = Path.Combine(updateDir, update.IsZip ? $"HomeRmsController_{version}.zip" : $"HomeRmsController_{version}.exe");
        var stagedExe = Path.Combine(updateDir, $"HomeRmsController_{version}.exe");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HomeRmsController-Updater/1.0");

        using (var resp = await http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

            var buffer = new byte[65536];
            long totalRead = 0;
            int lastPct = -1;
            var sw = Stopwatch.StartNew();

            int read;
            while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                totalRead += read;

                if (totalBytes > 0)
                {
                    var pct = (int)(totalRead * 100 / totalBytes);
                    if (pct != lastPct && (pct == 100 || sw.ElapsedMilliseconds >= 150))
                    {
                        lastPct = pct;
                        sw.Restart();
                        onProgress?.Invoke($"Downloading {pct}% ({totalRead / (1024 * 1024)}/{totalBytes / (1024 * 1024)} MB)…");
                    }
                }
                else if (sw.ElapsedMilliseconds >= 250)
                {
                    sw.Restart();
                    onProgress?.Invoke($"Downloading {totalRead / (1024 * 1024)} MB…");
                }
            }
        }

        onProgress?.Invoke("Verifying SHA-256 checksum…");
        var shaText = await http.GetStringAsync(update.ChecksumUrl, ct);
        var expected = ParseExpectedHash(shaText, update.AssetName);
        if (expected is null || expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException($"checksums.sha256 has no valid entry for {update.AssetName}. Update aborted for security.");
        if (!string.Equals(await Sha256OfAsync(downloadPath, ct), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch for {update.AssetName}! Update aborted for security.");

        if (update.IsZip)
        {
            onProgress?.Invoke(L.T("Extracting update…"));
            var extractDir = Path.Combine(updateDir, $"extract_{version}");
            ZipFile.ExtractToDirectory(downloadPath, extractDir, overwriteFiles: true);
            var extracted = Path.Combine(extractDir, ExeAssetName);
            if (!File.Exists(extracted))
                throw new FileNotFoundException("HomeRmsController.exe missing from update archive.");
            File.Move(extracted, stagedExe, overwrite: true);
            try { File.Delete(downloadPath); Directory.Delete(extractDir, recursive: true); } catch { }
        }

        var info = new FileInfo(stagedExe);
        if (!info.Exists || info.Length < 100_000)
            throw new InvalidDataException("Downloaded update file is incomplete.");

        var header = new byte[2];
        await using (var check = File.OpenRead(stagedExe))
            _ = await check.ReadAsync(header, ct);

        if (header[0] != (byte)'M' || header[1] != (byte)'Z')
            throw new InvalidDataException("Downloaded update failed executable header verification.");

        // The apply script re-hashes the staged executable right before copying it over the installed one.
        var stagedHash = await Sha256OfAsync(stagedExe, ct);
        var script = BuildApplyScript(Environment.ProcessId, stagedExe, exePath, stagedHash, update.Version);

        onProgress?.Invoke(L.T("Restarting with new version…"));
        // -EncodedCommand: no script file on disk that could be modified before the elevated run.
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = $"-NoLogo -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))}",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    /// <summary>The elevated apply step: wait for this process to exit, verify the staged hash again, copy with retry, restart.</summary>
    public static string BuildApplyScript(int pid, string stagedExe, string exePath, string sha256Hex, Version version)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var hash = new string(sha256Hex.Where(Uri.IsHexDigit).ToArray());
        var ver = $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        var logFile = Path.Combine(Path.GetDirectoryName(stagedExe) ?? Path.GetTempPath(), "..", "last-update.log");
        return $@"
$ErrorActionPreference = 'Stop'
$log = {Q(Path.GetFullPath(logFile))}
try {{
    for ($i = 0; $i -lt 80; $i++) {{
        if (-not (Get-Process -Id {pid} -ErrorAction SilentlyContinue)) {{ break }}
        if ($i -eq 24) {{ Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue }}
        Start-Sleep -Milliseconds 250
    }}
    $staged = {Q(stagedExe)}
    $dest = {Q(exePath)}
    $actual = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash
    if ($actual -ne '{hash}') {{
        ""Hash mismatch: expected {hash}, got $actual"" | Out-File -FilePath $log -Encoding UTF8
        Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue
        Start-Process -FilePath $dest
        exit 1
    }}
    $copied = $false
    for ($r = 0; $r -lt 15; $r++) {{
        try {{
            Copy-Item -LiteralPath $staged -Destination $dest -Force
            $copied = $true
            break
        }} catch {{
            Start-Sleep -Milliseconds 300
        }}
    }}
    if (-not $copied) {{ throw 'Could not overwrite executable after 15 retries.' }}
    Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue
    $uninstKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HomeRmsController'
    if (Test-Path $uninstKey) {{
        Set-ItemProperty -Path $uninstKey -Name 'DisplayVersion' -Value '{ver}' -ErrorAction SilentlyContinue
    }}
    Start-Process -FilePath $dest -WorkingDirectory (Split-Path -Parent $dest)
}} catch {{
    $_ | Out-String | Out-File -FilePath $log -Encoding UTF8
    Start-Process -FilePath {Q(exePath)} -ErrorAction SilentlyContinue
    exit 1
}}
";
    }

    private static async Task<string> Sha256OfAsync(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct));
    }

    /// <summary>
    /// %ProgramData%\HomeRMS-ControllerUpdate\&lt;random&gt; (directly under ProgramData, whose ACL does not let standard users rename or delete other users' folders), owned by Administrators and a protected
    /// ACL (Administrators + SYSTEM only). A pre-existing folder (possibly created by a standard user) is taken
    /// over and its ACL replaced; the random per-run subfolder inherits that ACL.
    /// </summary>
    private static string PrepareSecureStagingDirectory()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HomeRMS-ControllerUpdate");
        var admins = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var acl = new System.Security.AccessControl.DirectorySecurity();
        acl.SetOwner(admins);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { admins, system })
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));

        var dirInfo = new DirectoryInfo(root);
        if (dirInfo.Exists)
        {
            if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"{root} is a link; update aborted for security.");
            dirInfo.SetAccessControl(acl); // take over: owner Administrators, protected ACL
        }
        else
        {
            System.IO.FileSystemAclExtensions.Create(dirInfo, acl);
        }

        // Earlier runs: remove leftovers (all inside the protected folder now).
        foreach (var old in dirInfo.EnumerateDirectories())
            try { old.Delete(recursive: true); } catch { /* in use: harmless */ }
        foreach (var old in dirInfo.EnumerateFiles())
            try { old.Delete(); } catch { }

        var run = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        return run;
    }

    private static string? ParseExpectedHash(string checksumsText, string fileName)
    {
        foreach (var line in checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[^1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
                return parts[0];
        }
        return null;
    }

    private static bool TryParseReleaseVersion(string tag, out Version version)
    {
        var clean = tag.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        return Version.TryParse(clean, out version!);
    }
}
