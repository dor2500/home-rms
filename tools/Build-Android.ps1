<#
.SYNOPSIS
  Builds the signed release APK of Home RMS for Android into dist/android/HomeRms-<version>.apk.

.DESCRIPTION
  - Version comes from <HomeRmsAndroidVersion> in the Android csproj (else Directory.Build.props <Version>);
    versionCode = MAJOR*10000 + MINOR*100 + PATCH.
  - Signing material lives OUTSIDE the repo and is never committed:
        %USERPROFILE%\.android\homerms-release.jks   (PKCS12 keystore, alias "homerms")
        %USERPROFILE%\.android\homerms-release.pass  (store/key password, one line)
    Use -CreateKeystore once on a new machine to generate both (random 32-char password).
    The password reaches MSBuild only through an environment variable (env: syntax), never the
    command line, and is not printed.
  - The Android SDK is auto-detected (ANDROID_HOME, ANDROID_SDK_ROOT, C:\Android\Sdk,
    %LOCALAPPDATA%\Android\Sdk) unless -AndroidSdk is given; JDK 17 likewise (-JavaHome).
  - Verifies the result with apksigner and aapt (versionName must equal the app version).

.EXAMPLE
  pwsh tools/Build-Android.ps1
  pwsh tools/Build-Android.ps1 -CreateKeystore
#>
[CmdletBinding()]
param(
    [string]$AndroidSdk,
    [string]$JavaHome,
    [string]$KeyStore = (Join-Path $env:USERPROFILE '.android\homerms-release.jks'),
    [string]$PasswordFile = (Join-Path $env:USERPROFILE '.android\homerms-release.pass'),
    [string]$KeyAlias = 'homerms',
    [switch]$CreateKeystore
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\HomeRms.Mobile.Android\HomeRms.Mobile.Android.csproj'
$res = Join-Path $repo 'src\HomeRms.Mobile.Android\Resources'

# --- version -----------------------------------------------------------------------------------
# The app's own <HomeRmsAndroidVersion> (csproj) wins; older trees fall back to the repo <Version>.
[xml]$proj = Get-Content $project
$version = ($proj.Project.PropertyGroup | ForEach-Object { $_.HomeRmsAndroidVersion } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) {
    [xml]$props = Get-Content (Join-Path $repo 'Directory.Build.props')
    $version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
}
if (-not $version) { throw 'No <HomeRmsAndroidVersion> in the Android csproj and no <Version> in Directory.Build.props' }
Write-Host "Home RMS Android $version" -ForegroundColor Cyan

# --- Hebrew resources: values-he must mirror values-iw ----------------------------------------
$iw = Join-Path $res 'values-iw\strings.xml'; $he = Join-Path $res 'values-he\strings.xml'
if ((Get-FileHash $iw).Hash -ne (Get-FileHash $he).Hash) {
    throw "values-he/strings.xml differs from values-iw/strings.xml. Copy values-iw over values-he."
}

# --- toolchain ---------------------------------------------------------------------------------
function Test-Sdk([string]$p) { $p -and (Test-Path (Join-Path $p 'build-tools')) -and (Test-Path (Join-Path $p 'platforms')) }
if (-not $AndroidSdk) {
    $AndroidSdk = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, 'C:\Android\Sdk', (Join-Path $env:LOCALAPPDATA 'Android\Sdk')) |
        Where-Object { Test-Sdk $_ } | Select-Object -First 1
}
if (-not (Test-Sdk $AndroidSdk)) { throw 'Android SDK not found. Pass -AndroidSdk <path>.' }
if (-not $JavaHome) {
    $JavaHome = @($env:JAVA_HOME) + @(Get-ChildItem 'C:\Program Files\Microsoft' -Directory -Filter 'jdk-17*' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | ForEach-Object FullName) | Where-Object { $_ -and (Test-Path (Join-Path $_ 'bin\keytool.exe')) } | Select-Object -First 1
}
if (-not $JavaHome) { throw 'JDK 17 not found. Pass -JavaHome <path>.' }
$buildTools = Get-ChildItem (Join-Path $AndroidSdk 'build-tools') -Directory | Sort-Object { [version]($_.Name -replace '[^0-9.].*$', '') } -Descending | Select-Object -First 1
Write-Host "SDK: $AndroidSdk  (build-tools $($buildTools.Name))"
Write-Host "JDK: $JavaHome"

# --- keystore ----------------------------------------------------------------------------------
if ($CreateKeystore -and -not (Test-Path $KeyStore)) {
    New-Item -ItemType Directory -Force (Split-Path $KeyStore) | Out-Null
    $bytes = New-Object byte[] 24
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    [IO.File]::WriteAllText($PasswordFile, (([Convert]::ToBase64String($bytes)) -replace '[+/=]', 'x'))
    $env:HOMERMS_KS_PASS = [IO.File]::ReadAllText($PasswordFile).Trim()
    try {
        & (Join-Path $JavaHome 'bin\keytool.exe') -genkeypair -keystore $KeyStore -storetype PKCS12 -alias $KeyAlias `
            -keyalg RSA -keysize 4096 -validity 10000 -storepass:env HOMERMS_KS_PASS -keypass:env HOMERMS_KS_PASS `
            -dname 'CN=Home RMS, O=Home RMS' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'keytool failed' }
    } finally { Remove-Item Env:HOMERMS_KS_PASS -ErrorAction SilentlyContinue }
    Write-Host "Created keystore $KeyStore (password in $PasswordFile - back both up, never commit them)" -ForegroundColor Yellow
}
if (-not (Test-Path $KeyStore) -or -not (Test-Path $PasswordFile)) {
    throw "Release keystore missing ($KeyStore / $PasswordFile). Run with -CreateKeystore once."
}
if ((Resolve-Path $KeyStore).Path.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing to use a keystore inside the repository.'
}

# --- build -------------------------------------------------------------------------------------
$env:HOMERMS_KS_PASS = [IO.File]::ReadAllText($PasswordFile).Trim()
try {
    dotnet publish $project -c Release -f net11.0-android `
        "-p:AndroidSdkDirectory=$AndroidSdk" "-p:JavaSdkDirectory=$JavaHome" `
        -p:AndroidPackageFormat=apk -p:AndroidKeyStore=true `
        "-p:AndroidSigningKeyStore=$KeyStore" "-p:AndroidSigningKeyAlias=$KeyAlias" `
        -p:AndroidSigningStorePass=env:HOMERMS_KS_PASS -p:AndroidSigningKeyPass=env:HOMERMS_KS_PASS `
        -nologo -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
} finally { Remove-Item Env:HOMERMS_KS_PASS -ErrorAction SilentlyContinue }

$signed = Get-ChildItem (Join-Path $repo 'src\HomeRms.Mobile.Android\bin\Release\net11.0-android') -Recurse -Filter '*-Signed.apk' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $signed) { throw 'Signed APK not found in bin\Release.' }

$dist = Join-Path $repo 'dist\android'
New-Item -ItemType Directory -Force $dist | Out-Null
$out = Join-Path $dist "HomeRms-$version.apk"
Copy-Item $signed.FullName $out -Force

# --- verify ------------------------------------------------------------------------------------
$apksigner = Join-Path $buildTools.FullName 'apksigner.bat'
$aapt = Join-Path $buildTools.FullName 'aapt.exe'
$env:JAVA_HOME = $JavaHome
& $apksigner verify --verbose $out
if ($LASTEXITCODE -ne 0) { throw 'apksigner verify failed' }
& $apksigner verify --print-certs $out | Select-String 'Signer #1 certificate (DN|SHA-256)'

$badging = & $aapt dump badging $out
$pkg = $badging | Select-String '^package:' | Select-Object -First 1
Write-Host $pkg
if ($pkg -notmatch "versionName='$([regex]::Escape($version))'") { throw "versionName mismatch (expected $version)" }
$badging | Select-String "^(sdkVersion|targetSdkVersion|application-label|native-code):"

$size = (Get-Item $out).Length / 1MB
Write-Host ("OK  {0}  ({1:N1} MB)" -f $out, $size) -ForegroundColor Green
