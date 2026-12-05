<#
.SYNOPSIS
  Builds the two Windows setup programs:
    dist\installers\HomeRmsController-Setup-<version>.exe
    dist\installers\HomeRmsAgent-Setup-<version>.exe
  (<version> = <Version> in Directory.Build.props), plus dist\installers\checksums.sha256.

.DESCRIPTION
  1. Publishes HomeRmsController.exe and HomeRmsAgent.exe into dist\ (Release, win-x64, self-contained,
     single file: the same command as "Building from Source" in README.md, so dist\ also holds the plain exes
     that the GitHub auto-updaters download).
  2. Publishes HomeRms.Controller.Setup and HomeRms.Agent.Setup, which embed those fresh exes as their payload
     (see the EmbeddedResource items in their .csproj), and copies them to dist\installers\ under versioned names.

.PARAMETER SkipPayload
  Reuse dist\HomeRmsController.exe and dist\HomeRmsAgent.exe as they are (only rebuild the setups).

.EXAMPLE
  ./tools/Build-Installers.ps1
#>
param(
    [switch]$SkipPayload,
    [string]$Runtime = 'win-x64'
)
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$out = Join-Path $dist 'installers'
New-Item -ItemType Directory -Force -Path $dist, $out | Out-Null

[xml]$props = Get-Content -Raw (Join-Path $root 'Directory.Build.props')
$version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }

function Invoke-Publish([string]$Project, [string]$OutDir, [string[]]$Extra = @()) {
    Write-Host "==> dotnet publish $Project ($Runtime)" -ForegroundColor Cyan
    dotnet publish (Join-Path $root $Project) -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true @Extra -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Project." }
}

# 1. Payloads
$payloads = @(
    @{ Project = 'src/HomeRms.Controller/HomeRms.Controller.csproj'; Exe = 'HomeRmsController.exe' },
    @{ Project = 'src/HomeRms.Agent/HomeRms.Agent.csproj';           Exe = 'HomeRmsAgent.exe' }
)
foreach ($p in $payloads) {
    if (-not $SkipPayload) { Invoke-Publish $p.Project $dist }
    if (-not (Test-Path (Join-Path $dist $p.Exe))) { throw "dist\$($p.Exe) is missing (run without -SkipPayload)." }
}

# 2. Setups (each embeds its payload from dist\ at compile time)
$setups = @(
    @{ Project = 'src/HomeRms.Controller.Setup/HomeRms.Controller.Setup.csproj'; Exe = 'HomeRmsController-Setup.exe'; Name = "HomeRmsController-Setup-$version.exe"; Payload = 'HomeRmsController.exe' },
    @{ Project = 'src/HomeRms.Agent.Setup/HomeRms.Agent.Setup.csproj';           Exe = 'HomeRmsAgent-Setup.exe';      Name = "HomeRmsAgent-Setup-$version.exe";      Payload = 'HomeRmsAgent.exe' }
)
$stage = Join-Path ([IO.Path]::GetTempPath()) ("hrms-installers-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
try {
    foreach ($s in $setups) {
        $payload = Get-Item (Join-Path $dist $s.Payload)
        $setupStage = Join-Path $stage ([IO.Path]::GetFileNameWithoutExtension($s.Exe))
        Invoke-Publish $s.Project $setupStage @('-p:DebugType=none')
        $built = Get-Item (Join-Path $setupStage $s.Exe)
        # Even compressed, the setup stays well above 30 % of its payload; a smaller file means the payload was not embedded.
        if ($built.Length -lt $payload.Length * 0.3) { throw "$($s.Exe) ($([math]::Round($built.Length / 1MB)) MB) looks like it has no embedded $($s.Payload)." }
        Copy-Item $built.FullName (Join-Path $out $s.Name) -Force
    }
} finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}

# 3. Checksums (same "<sha256>  <name>" format as the release checksums.sha256)
$lines = foreach ($s in $setups) {
    $f = Join-Path $out $s.Name
    "{0}  {1}" -f (Get-FileHash -Algorithm SHA256 $f).Hash.ToLowerInvariant(), $s.Name
}
[IO.File]::WriteAllText((Join-Path $out 'checksums.sha256'), ($lines -join "`n") + "`n")

Write-Host ''
Write-Host "Installers ($version):" -ForegroundColor Green
foreach ($s in $setups) {
    $f = Get-Item (Join-Path $out $s.Name)
    Write-Host ("  {0}  {1:N1} MB" -f $f.FullName, ($f.Length / 1MB))
}
