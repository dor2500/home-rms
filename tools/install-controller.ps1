<#
.SYNOPSIS
  One-line Windows Controller installer: downloads HomeRmsController-Setup.exe from
  the latest GitHub Release (dor2500/home-rms) and runs the installer.
.EXAMPLE
  irm https://raw.githubusercontent.com/dor2500/home-rms/master/tools/install-controller.ps1 | iex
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
Write-Host "Fetching latest Home RMS Controller release from GitHub..." -ForegroundColor Cyan

$release = Invoke-RestMethod -Uri "https://api.github.com/repos/dor2500/home-rms/releases/latest" -Headers @{ "User-Agent" = "HomeRMS-Installer" }
# Prefer the versioned setup (tools/Build-Installers.ps1: HomeRmsController-Setup-<version>.exe), then the older names.
$versionedAsset = $release.assets | Where-Object { $_.name -match '^HomeRmsController-Setup-\d+\.\d+\.\d+\.exe$' } | Select-Object -First 1
$zipAsset = $release.assets | Where-Object { $_.name -eq "HomeRmsController-Setup-win-x64.zip" } | Select-Object -First 1
$exeAsset = $release.assets | Where-Object { $_.name -eq "HomeRmsController-Setup.exe" } | Select-Object -First 1
$asset = if ($versionedAsset) { $versionedAsset } elseif ($zipAsset) { $zipAsset } else { $exeAsset }
if (-not $asset) { throw "HomeRmsController-Setup not found in latest release $($release.tag_name)." }

$uid = [Guid]::NewGuid().ToString('N').Substring(0,6)
$tmp = Join-Path $env:TEMP "$($release.tag_name)-$uid-$($asset.name)"
Write-Host "Downloading $($release.tag_name) ($($asset.name))..." -ForegroundColor Cyan
$ProgressPreference = 'SilentlyContinue'
if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fL --progress-bar $asset.browser_download_url -o $tmp
    if ($LASTEXITCODE -ne 0) { throw "Download failed with exit code $LASTEXITCODE." }
} else {
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tmp
}

Assert-ReleaseChecksum $release $asset.name $tmp

$setupExe = $tmp
if ($tmp.EndsWith(".zip", [StringComparison]::OrdinalIgnoreCase)) {
    $extractDir = Join-Path $env:TEMP "HomeRmsSetup-$uid"
    Expand-Archive -Path $tmp -DestinationPath $extractDir -Force
    $setupExe = Join-Path $extractDir "HomeRmsController-Setup.exe"
}

Write-Host "Launching Home RMS Controller Setup..." -ForegroundColor Green
Start-Process -FilePath $setupExe
