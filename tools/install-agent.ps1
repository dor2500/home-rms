<#
.SYNOPSIS
  One-line Windows Endpoint Agent installer: downloads HomeRmsAgent.exe from the latest
  GitHub Release (dor2500/home-rms) and installs it with Windows Startup + auto-updates.
.EXAMPLE
  irm https://raw.githubusercontent.com/dor2500/home-rms/master/tools/install-agent.ps1 | iex
#>
$ErrorActionPreference = 'Stop'
# Verify the download against the release's checksums.sha256 before running anything.
function Assert-ReleaseChecksum($Release, [string]$AssetName, [string]$Path) {
    $sumAsset = $Release.assets | Where-Object { $_.name -eq 'checksums.sha256' } | Select-Object -First 1
    if (-not $sumAsset) { Remove-Item -Force $Path -ErrorAction SilentlyContinue; throw "checksums.sha256 is missing from release $($Release.tag_name); refusing to run an unverified download." }
    $sums = (Invoke-WebRequest -UseBasicParsing -Uri $sumAsset.browser_download_url -Headers @{ "User-Agent" = "HomeRMS-Installer" }).Content
    if ($sums -is [byte[]]) { $sums = [Text.Encoding]::UTF8.GetString($sums) }
    $line = ($sums -split "`r?`n") | Where-Object { $_ -match "^([0-9a-fA-F]{64})\s+\*?$([regex]::Escape($AssetName))$" } | Select-Object -First 1
    if (-not $line) { Remove-Item -Force $Path -ErrorAction SilentlyContinue; throw "No checksum listed for $AssetName; refusing to run it." }
    $expected = ($line -split '\s+')[0].ToLowerInvariant()
    $actual = (Get-FileHash -Algorithm SHA256 $Path).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { Remove-Item -Force $Path -ErrorAction SilentlyContinue; throw "SHA-256 mismatch for $AssetName (expected $expected, got $actual). The download was deleted." }
    Write-Host "SHA-256 verified ($AssetName)." -ForegroundColor Green
}
Write-Host "Fetching latest Home RMS Agent release from GitHub..." -ForegroundColor Cyan

$release = Invoke-RestMethod -Uri "https://api.github.com/repos/dor2500/home-rms/releases/latest" -Headers @{ "User-Agent" = "HomeRMS-Installer" }
$asset = $release.assets | Where-Object { $_.name -eq "HomeRmsAgent.exe" } | Select-Object -First 1
if (-not $asset) { throw "HomeRmsAgent.exe not found in latest release $($release.tag_name)." }

$tmp = Join-Path $env:TEMP "HomeRmsAgent-$($release.tag_name)-$([Guid]::NewGuid().ToString('N').Substring(0,6)).exe"
Write-Host "Downloading $($release.tag_name) ($($asset.name))..." -ForegroundColor Cyan
$ProgressPreference = 'SilentlyContinue'
if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fL --progress-bar $asset.browser_download_url -o $tmp
    if ($LASTEXITCODE -ne 0) { throw "Download failed with exit code $LASTEXITCODE." }
} else {
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tmp
}

Assert-ReleaseChecksum $release $asset.name $tmp
Write-Host "Installing Home RMS Agent (Startup + Firewall + Auto-Update)..." -ForegroundColor Green
Start-Process -FilePath $tmp -ArgumentList "--install --silent" -Wait
Write-Host "Home RMS Agent installed and running!" -ForegroundColor Green
