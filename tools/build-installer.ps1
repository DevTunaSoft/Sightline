<#
.SYNOPSIS
    Build the Sightline per-user installer (v1) with Inno Setup.

.DESCRIPTION
    Order of operations (fail-fast):
      1. node tools/release-audit.mjs
      2. Parse package.json version and derive the numeric Inno version
         (0.2.0-alpha.0 -> 0.2.0.0). This is the ONLY place the numeric
         version is derived; windows/installer/Sightline.iss refuses to
         compile without the /DMyAppVersion the derive step supplies.
      3. dotnet publish (framework-dependent, win-x64) the Sightline.App
         project into dist\publish-fxdep (skip with -SkipPublish).
      4. Stage a clean copy of extension\ into dist\extension-stage.
      5. Locate ISCC.exe (PATH, then common Inno Setup 6 locations).
         If absent, print BLOCKED_NOT_RUN with the exact install
         instruction and exit 3 -- never fake a compiled installer.
      6. Compile windows\installer\Sightline.iss into dist\ and write
         dist\SHA256SUMS.txt next to the installer.

    All outputs are under dist\ (git-ignored). The installer itself is
    unsigned in v1 (alpha): trust comes from the published SHA-256 hashes
    plus the publication channel, not from a publisher signature.

.PARAMETER SkipPublish
    Reuse an existing dist\publish-fxdep payload instead of republishing.
    The extension staging and release-audit steps still run.

.EXAMPLE
    powershell -File tools\build-installer.ps1
    powershell -File tools\build-installer.ps1 -SkipPublish
#>
param(
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $root "dist"
$publishDir = Join-Path $distDir "publish-fxdep"
$extensionStageDir = Join-Path $distDir "extension-stage"
$extensionSourceDir = Join-Path $root "extension"
$appProject = Join-Path $root "windows/src/Sightline.App/Sightline.App.csproj"
$installerScript = Join-Path $root "windows/installer/Sightline.iss"

function Assert-NativeSuccess {
    param(
        [Parameter(Mandatory = $true)][string]$Step,
        [Parameter(Mandatory = $true)][int]$ExitCode
    )
    if ($ExitCode -ne 0) {
        throw "$Step failed with exit code $ExitCode."
    }
}

# --- 1. Release audit first (fail fast) ------------------------------------
Write-Host "==> Release audit (tools/release-audit.mjs)"
$nodeCommand = Get-Command node -ErrorAction SilentlyContinue
$nodeExe = $null
if ($null -ne $nodeCommand) {
    $nodeExe = $nodeCommand.Source
}
else {
    foreach ($candidate in @(
        (Join-Path $env:ProgramFiles "nodejs\node.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\nodejs\node.exe")
    )) {
        if (Test-Path -LiteralPath $candidate) { $nodeExe = $candidate; break }
    }
}
if ($null -eq $nodeExe) {
    throw "node was not found on PATH or in the common nodejs install locations; the release audit cannot run."
}
& $nodeExe (Join-Path $root "tools/release-audit.mjs")
Assert-NativeSuccess -Step "Release audit" -ExitCode $LASTEXITCODE
Write-Host "PASS: release audit."

# --- 2. Version single-source: package.json -> derived numeric version -----
Write-Host "==> Deriving installer version from package.json"
$pkg = Get-Content -Raw (Join-Path $root "package.json") | ConvertFrom-Json
$displayVersion = [string]$pkg.version
if ([string]::IsNullOrWhiteSpace($displayVersion)) {
    throw "package.json has no version to derive the installer version from."
}
$numericCore = ($displayVersion -split '-')[0]
$parts = $numericCore -split '\.'
if ($parts.Count -gt 4) {
    throw "package.json version '$displayVersion' has more than 4 numeric parts; cannot derive an Inno version."
}
$numericParts = @()
foreach ($part in $parts) {
    if ($part -notmatch '^\d+$') {
        throw "package.json version '$displayVersion' is not numeric before the '-' suffix; cannot derive an Inno version."
    }
    $numericParts += [string][int]$part
}
while ($numericParts.Count -lt 4) { $numericParts += "0" }
$numericVersion = ($numericParts -join '.')
Write-Host "    package.json version : $displayVersion"
Write-Host "    derived Inno version : $numericVersion"

# --- 3. Framework-dependent publish ----------------------------------------
function Remove-DistSubdir {
    param([Parameter(Mandatory = $true)][string]$Path)
    $distFull = [IO.Path]::GetFullPath($distDir)
    $targetFull = [IO.Path]::GetFullPath($Path)
    if (-not $targetFull.StartsWith($distFull, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clear a path outside dist\: $targetFull"
    }
    if (Test-Path -LiteralPath $targetFull) {
        Remove-Item -LiteralPath $targetFull -Recurse -Force
    }
}

if ($SkipPublish) {
    Write-Host "==> -SkipPublish: reusing existing publish payload in dist\publish-fxdep"
    $appExe = Join-Path $publishDir "Sightline.App.exe"
    if (-not (Test-Path -LiteralPath $appExe)) {
        throw "dist\publish-fxdep\Sightline.App.exe not found; run without -SkipPublish first."
    }
}
else {
    Write-Host "==> Publishing framework-dependent win-x64 payload (dist\publish-fxdep)"
    Remove-DistSubdir -Path $publishDir
    New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
    & dotnet publish $appProject -c Release -r win-x64 --self-contained false -o $publishDir
    Assert-NativeSuccess -Step "dotnet publish" -ExitCode $LASTEXITCODE
    $appExe = Join-Path $publishDir "Sightline.App.exe"
    if (-not (Test-Path -LiteralPath $appExe)) {
        throw "Publish did not produce Sightline.App.exe in dist\publish-fxdep."
    }
}

# --- 4. Stage extension (clean; no test artifacts) -------------------------
Write-Host "==> Staging extension copy (dist\extension-stage)"
Remove-DistSubdir -Path $extensionStageDir
New-Item -ItemType Directory -Force -Path $extensionStageDir | Out-Null
$excludedDirs = @("node_modules", "TestResults", "bin", "obj", ".git")
$excludedExtensions = @(".map", ".trx", ".user")
$stagedCount = 0
foreach ($file in (Get-ChildItem -LiteralPath $extensionSourceDir -Recurse -File)) {
    $relative = $file.FullName.Substring($extensionSourceDir.Length).TrimStart('\', '/')
    $segments = $relative -split '[\\/]'
    $skip = $false
    if ($segments.Count -gt 1) {
        foreach ($segment in $segments[0..($segments.Count - 2)]) {
            if ($excludedDirs -contains $segment) { $skip = $true }
        }
    }
    if ($excludedExtensions -contains $file.Extension.ToLowerInvariant()) { $skip = $true }
    if ($skip) { continue }
    $destination = Join-Path $extensionStageDir $relative
    $destinationDir = Split-Path -Parent $destination
    if (-not (Test-Path -LiteralPath $destinationDir)) {
        New-Item -ItemType Directory -Force -Path $destinationDir | Out-Null
    }
    Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
    $stagedCount++
}
if ($stagedCount -eq 0) {
    throw "Extension staging copied no files from $extensionSourceDir."
}
Write-Host "    staged $stagedCount extension file(s)."

# --- 5. Locate Inno Setup compiler -----------------------------------------
Write-Host "==> Locating Inno Setup compiler (ISCC.exe)"
$iscc = $null
$isccCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($null -ne $isccCommand) {
    $iscc = $isccCommand.Source
}
else {
    $candidates = @(
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 5\ISCC.exe")
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            $iscc = $candidate
            break
        }
    }
}
if ($null -eq $iscc) {
    Write-Host "BLOCKED_NOT_RUN: Inno Setup compiler ISCC.exe was not found on PATH or in the common Inno Setup 6 install locations, so the installer was NOT compiled."
    Write-Host "Install Inno Setup 6 with: winget install JRSoftware.InnoSetup"
    Write-Host "Then re-run: powershell -File tools\build-installer.ps1"
    exit 3
}
Write-Host "    ISCC: $iscc"

# --- 6. Compile + hashes ----------------------------------------------------
Write-Host "==> Compiling installer (windows\installer\Sightline.iss)"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
& $iscc "/DMyAppVersion=$numericVersion" "/DMyAppDisplayVersion=$displayVersion" $installerScript
Assert-NativeSuccess -Step "Inno Setup compile (ISCC)" -ExitCode $LASTEXITCODE

$installerName = "Sightline-$numericVersion-win-x64-setup.exe"
$installerPath = Join-Path $distDir $installerName
if (-not (Test-Path -LiteralPath $installerPath)) {
    throw "Inno compile reported success but $installerPath was not produced."
}
$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
$hashesPath = Join-Path $distDir "SHA256SUMS.txt"
"$hash  $installerName" | Set-Content -Encoding ascii $hashesPath

$sizeBytes = (Get-Item -LiteralPath $installerPath).Length
Write-Host "PASS: installer compiled."
Write-Host "    installer : $installerPath"
Write-Host "    size      : $sizeBytes bytes"
Write-Host "    sha256    : $hash"
Write-Host "    sums file : $hashesPath"
