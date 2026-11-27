<#
.SYNOPSIS
  Publishes HomeRms.Agent.Linux and HomeRms.Controller.Mac for Linux (linux-x64 and linux-arm64) into
  self-contained archives in dist/:
    HomeRmsAgent-linux-<rid>.tar.gz       agent + homerms-agent.service + install-linux-agent.sh (exec bits kept)
    HomeRmsController-linux-<rid>.tar.gz  controller + launcher + .desktop entry
  (.zip copies are kept for compatibility; zip has no Unix modes, so prefer the .tar.gz.)
  dist/checksums.sha256 is updated with the SHA-256 of every archive written.
.PARAMETER Rids
  Runtime identifiers to build (default: linux-x64, linux-arm64).
.PARAMETER AgentOnly
  Skip the Linux controller.
#>
param(
    [string[]]$Rids = @('linux-x64', 'linux-arm64'),
    [switch]$AgentOnly
)
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$agentProj = Join-Path $root 'src/HomeRms.Agent.Linux/HomeRms.Agent.Linux.csproj'
$ctrlProj = Join-Path $root 'src/HomeRms.Controller.Mac/HomeRms.Controller.Mac.csproj'
$iconPng = Join-Path $root 'src/HomeRms.Controller/Assets/controller.png'
$linuxDir = Join-Path $PSScriptRoot 'linux'
$distDir = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$exec = [IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute' # 0755
$plain = [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead'                                         # 0644

function Write-Lf([string]$Path, [string]$Text) {
    [IO.File]::WriteAllText($Path, ($Text -replace "`r`n", "`n"), [Text.UTF8Encoding]::new($false))
}

<#
  Writes a .tar.gz from a staging folder with explicit Unix modes (System.Formats.Tar), so executables
  stay executable no matter which OS built the archive. $ExecNames: file names that get 0755.
#>
function New-TarGz([string]$StageDir, [string]$TarPath, [string[]]$ExecNames) {
    if (Test-Path $TarPath) { Remove-Item -Force $TarPath }
    $fs = [IO.File]::Create($TarPath)
    try {
        $gz = [IO.Compression.GZipStream]::new($fs, [IO.Compression.CompressionLevel]::Optimal)
        $tw = [System.Formats.Tar.TarWriter]::new($gz, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
        try {
            $base = (Resolve-Path $StageDir).Path.TrimEnd('\', '/')
            Get-ChildItem -Path $base -Recurse | Sort-Object FullName | ForEach-Object {
                $rel = $_.FullName.Substring($base.Length + 1).Replace('\', '/')
                if ($_.PSIsContainer) {
                    $e = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, "$rel/")
                    $e.Mode = $exec
                    $tw.WriteEntry($e)
                } else {
                    $e = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $rel)
                    $e.Mode = if ($ExecNames -contains $_.Name) { $exec } else { $plain }
                    $e.ModificationTime = $_.LastWriteTimeUtc
                    $src = [IO.File]::OpenRead($_.FullName)
                    try { $e.DataStream = $src; $tw.WriteEntry($e) } finally { $src.Dispose() }
                }
            }
        } finally { $tw.Dispose(); $gz.Dispose() }
    } finally { $fs.Dispose() }
}

$written = New-Object System.Collections.Generic.List[string]

foreach ($rid in $Rids) {
    # 1. Linux Agent
    Write-Host "Publishing Linux Agent for $rid..." -ForegroundColor Cyan
    $agentStage = Join-Path ([IO.Path]::GetTempPath()) ("homerms-linux-agent-$rid-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $agentStage | Out-Null

    dotnet publish $agentProj -c Release -r $rid --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o $agentStage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for the agent ($rid)." }
    Get-ChildItem $agentStage -Filter *.pdb | Remove-Item -Force

    Write-Lf (Join-Path $agentStage 'run-agent.sh') @'
#!/usr/bin/env bash
# Foreground run (testing). For a permanent install use: sudo ./install-linux-agent.sh
DIR="$(cd "$(dirname "$0")" && pwd)"
exec "$DIR/HomeRmsAgent" "$@"
'@
    Write-Lf (Join-Path $agentStage 'install-linux-agent.sh') (Get-Content -Raw (Join-Path $linuxDir 'install-linux-agent.sh'))
    Write-Lf (Join-Path $agentStage 'homerms-agent.service') (Get-Content -Raw (Join-Path $linuxDir 'homerms-agent.service'))

    $agentTar = Join-Path $distDir "HomeRmsAgent-$rid.tar.gz"
    New-TarGz $agentStage $agentTar @('HomeRmsAgent', 'run-agent.sh', 'install-linux-agent.sh')
    $agentZip = Join-Path $distDir "HomeRmsAgent-$rid.zip"
    if (Test-Path $agentZip) { Remove-Item -Force $agentZip }
    Compress-Archive -Path "$agentStage\*" -DestinationPath $agentZip -Force
    Remove-Item -Recurse -Force $agentStage -ErrorAction SilentlyContinue
    $written.Add($agentTar); $written.Add($agentZip)
    Write-Host "Created: $agentTar" -ForegroundColor Green

    if ($AgentOnly) { continue }

    # 2. Linux Controller
    Write-Host "Publishing Linux Controller for $rid..." -ForegroundColor Cyan
    $ctrlStage = Join-Path ([IO.Path]::GetTempPath()) ("homerms-linux-ctrl-$rid-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $ctrlStage | Out-Null

    dotnet publish $ctrlProj -c Release -r $rid --self-contained true -p:PublishSingleFile=false -o $ctrlStage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for the controller ($rid)." }
    Copy-Item $iconPng (Join-Path $ctrlStage 'controller.png')

    Write-Lf (Join-Path $ctrlStage 'launch-controller.sh') @'
#!/usr/bin/env bash
DIR="$(cd "$(dirname "$0")" && pwd)"
chmod +x "$DIR/HomeRmsController"
exec "$DIR/HomeRmsController" "$@"
'@
    Write-Lf (Join-Path $ctrlStage 'HomeRmsController.desktop') @'
[Desktop Entry]
Name=Home RMS Controller
Comment=Consent-Based LAN Remote Management Console
Exec=bash -c 'DIR="$(dirname "%k")"; chmod +x "$DIR/HomeRmsController"; exec "$DIR/HomeRmsController"'
Icon=controller
Terminal=false
Type=Application
Categories=System;Network;RemoteAccess;
'@

    $ctrlTar = Join-Path $distDir "HomeRmsController-$rid.tar.gz"
    New-TarGz $ctrlStage $ctrlTar @('HomeRmsController', 'launch-controller.sh', 'createdump')
    $ctrlZip = Join-Path $distDir "HomeRmsController-$rid.zip"
    if (Test-Path $ctrlZip) { Remove-Item -Force $ctrlZip }
    Compress-Archive -Path "$ctrlStage\*" -DestinationPath $ctrlZip -Force
    Remove-Item -Recurse -Force $ctrlStage -ErrorAction SilentlyContinue
    $written.Add($ctrlTar); $written.Add($ctrlZip)
    Write-Host "Created: $ctrlTar" -ForegroundColor Green
}

# checksums.sha256 (sha256sum format), merged with entries for archives this run did not rebuild
$sumFile = Join-Path $distDir 'checksums.sha256'
$sums = [ordered]@{}
if (Test-Path $sumFile) {
    foreach ($line in Get-Content $sumFile) {
        if ($line -match '^([0-9a-fA-F]{64})  (.+)$') { $sums[$Matches[2]] = $Matches[1].ToLowerInvariant() }
    }
}
foreach ($p in $written) { $sums[(Split-Path $p -Leaf)] = (Get-FileHash -Algorithm SHA256 $p).Hash.ToLowerInvariant() }
Write-Lf $sumFile ((($sums.Keys | Sort-Object | ForEach-Object { "$($sums[$_])  $_" }) -join "`n") + "`n")
Write-Host "Updated: $sumFile" -ForegroundColor Green
