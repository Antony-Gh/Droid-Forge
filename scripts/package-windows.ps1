<#
.SYNOPSIS
    Publishes and packages DroidForge for Windows (portable ZIP + optional WiX v5 MSI + optional Authenticode signing).
.EXAMPLE
    .\scripts\package-windows.ps1 -Runtime win-x64 -Version 8.5.0
#>
[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Version = "8.5.0",
    [switch]$SelfContained = $true,
    [switch]$NoRestore = $false
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$DotNet = if (Test-Path (Join-Path $RepoRoot ".dotnet\dotnet.exe")) { Join-Path $RepoRoot ".dotnet\dotnet.exe" } else { "dotnet" }
$OutRoot = Join-Path $RepoRoot "artifacts\release\$Runtime"
$PublishDir = Join-Path $OutRoot "publish"

if (Test-Path $OutRoot) { Remove-Item -Recurse -Force $OutRoot }
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

Write-Host "Publishing DroidForge $Version for $Runtime (SelfContained=$SelfContained, NoRestore=$NoRestore)..."
$PublishArgs = @(
    "publish", (Join-Path $RepoRoot "src\DroidForge.Desktop\DroidForge.Desktop.csproj"),
    "-c", "Release",
    "-p:PublishSingleFile=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:Version=$Version",
    "--disable-build-servers",
    "-m:1",
    "-o", $PublishDir
)
if ($SelfContained) {
    $PublishArgs += @("-r", $Runtime, "--self-contained", "true")
}
if ($NoRestore) {
    $PublishArgs += "--no-restore"
}
& $DotNet @PublishArgs

if ($LASTEXITCODE -ne 0) { throw "dotnet publish (Desktop) failed with exit code $LASTEXITCODE" }

Write-Host "Publishing droidforge-cli $Version for $Runtime..."
$CliPublishArgs = @(
    "publish", (Join-Path $RepoRoot "src\DroidForge.Cli\DroidForge.Cli.csproj"),
    "-c", "Release",
    "-p:PublishSingleFile=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:Version=$Version",
    "-p:ErrorOnDuplicatePublishOutputFiles=false",
    "--disable-build-servers",
    "-m:1",
    "-o", $PublishDir
)
if ($SelfContained) {
    $CliPublishArgs += @("-r", $Runtime, "--self-contained", "true")
}
if ($NoRestore) {
    $CliPublishArgs += "--no-restore"
}
& $DotNet @CliPublishArgs

if ($LASTEXITCODE -ne 0) { throw "dotnet publish (CLI) failed with exit code $LASTEXITCODE" }

# Strip any symbol files (.pdb) from release distributions to reduce archive/installer bloat
Get-ChildItem -Path $PublishDir -Recurse -Filter "*.pdb" -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

# Include license and third-party attribution notices in all Windows artifacts (portable ZIP & MSI)
foreach ($noticeFile in @("LICENSE", "THIRD-PARTY-NOTICES.md")) {
    $srcNotice = Join-Path $RepoRoot $noticeFile
    if (Test-Path $srcNotice) {
        Copy-Item -Force $srcNotice (Join-Path $PublishDir $noticeFile)
    }
}

# Optional Authenticode signing of DroidForge.exe and droidforge-cli.exe
foreach ($binName in @("DroidForge.exe", "droidforge-cli.exe")) {
    $BinPath = Join-Path $PublishDir $binName
    if ((Test-Path $BinPath) -and $env:SIGN_CERT_THUMBPRINT -and (Get-Command signtool -ErrorAction SilentlyContinue)) {
        Write-Host "Signing $BinPath via Authenticode..."
        & signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 $env:SIGN_CERT_THUMBPRINT $BinPath
        if ($LASTEXITCODE -ne 0) { throw "signtool failed for $BinPath." }
    }
}

# Portable ZIP package (uses .NET ZipFile directly to avoid non-interactive Write-Progress issues)
$ZipPath = Join-Path $OutRoot "DroidForge-$Version-$Runtime-portable.zip"
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($PublishDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# Optional WiX Toolset v5 MSI installer
# Map pre-release semver versions (e.g. 1.0.0-rc.1 -> 0.99.901, 1.1.0-alpha.1 -> 1.0.701, 1.1.0-beta.1 -> 1.0.801)
# strictly below GA so Windows Installer MajorUpgrade upgrades cleanly without downgrades.
function Resolve-MsiProductVersion([string]$SemVer) {
    if ($SemVer -match '^(\d+)\.(\d+)\.(\d+)-(alpha|beta|rc)\.(\d+)$') {
        $maj = [int]$Matches[1]; $min = [int]$Matches[2]; $pat = [int]$Matches[3]
        $preKind = $Matches[4].ToLowerInvariant()
        $preNum = [int]$Matches[5]
        $offset = switch ($preKind) {
            "alpha" { 700 }
            "beta"  { 800 }
            "rc"    { 900 }
        }
        if ($pat -gt 0) {
            return "$maj.$min.$($pat - 1).$($offset + $preNum)"
        } elseif ($min -gt 0) {
            return "$maj.$($min - 1).$($offset + $preNum)"
        } elseif ($maj -gt 0) {
            return "$($maj - 1).99.$($offset + $preNum)"
        }
        return "0.0.$preNum"
    }
    if ($SemVer -match '^(\d+\.\d+\.\d+)') {
        return $Matches[1]
    }
    throw "Unsupported version format for MSI ProductVersion: $SemVer"
}

function Resolve-WixExecutable {
    $cmd = Get-Command wix -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        (Join-Path $RepoRoot ".dotnet\tools\wix.exe")
    )
    if ($env:USERPROFILE) { $candidates += (Join-Path $env:USERPROFILE ".dotnet\tools\wix.exe") }
    if ($HOME) { $candidates += (Join-Path $HOME ".dotnet\tools\wix.exe") }
    if ($env:DOTNET_CLI_HOME) { $candidates += (Join-Path $env:DOTNET_CLI_HOME ".dotnet\tools\wix.exe") }
    if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT "tools\wix.exe") }

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) {
            return $candidate
        }
    }
    return $null
}

function Ensure-WixExtension([string]$WixExePath, [string]$ExtensionSpec, [string]$ExtensionId) {
    $installed = (& $WixExePath extension list -g 2>$null | Out-String)
    if ($installed -notmatch [regex]::Escape($ExtensionId)) {
        Write-Host "Installing global WiX extension $ExtensionSpec..."
        & $WixExePath extension add -g $ExtensionSpec | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Failed to install WiX extension $ExtensionSpec." }
    }
}

$WixExe = Resolve-WixExecutable
if ($WixExe) {
    $MsiVersion = Resolve-MsiProductVersion $Version
    $WixArch = if ($Runtime -eq "win-arm64") { "arm64" } else { "x64" }
    Ensure-WixExtension -WixExePath $WixExe -ExtensionSpec "WixToolset.UI.wixext/5.0.2" -ExtensionId "WixToolset.UI.wixext"
    Ensure-WixExtension -WixExePath $WixExe -ExtensionSpec "WixToolset.Util.wixext/5.0.2" -ExtensionId "WixToolset.Util.wixext"
    $MsiPath = Join-Path $OutRoot "DroidForge-$Version-$Runtime.msi"
    Write-Host "Building MSI installer ($MsiPath, MSI ProductVersion $MsiVersion, Arch $WixArch) using $WixExe..."
    & $WixExe build (Join-Path $RepoRoot "tools\packaging\windows\Package.wxs") `
        -arch $WixArch `
        -ext WixToolset.UI.wixext `
        -ext WixToolset.Util.wixext `
        -d "ProductVersion=$MsiVersion" `
        -d "PublishDir=$PublishDir" `
        -d "IconPath=$(Join-Path $RepoRoot 'tools\packaging\icons\droidforge.ico')" `
        -o $MsiPath
    if ($LASTEXITCODE -ne 0) { throw "wix build failed." }

    if ($env:SIGN_CERT_THUMBPRINT -and (Get-Command signtool -ErrorAction SilentlyContinue)) {
        & signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 $env:SIGN_CERT_THUMBPRINT $MsiPath
    }
} else {
    Write-Host "WiX Toolset v5 not found on PATH or in .dotnet\tools; skipping .msi creation (portable .zip created)."
}

# Generate SHA256SUMS.txt
$Checksums = Get-ChildItem -Path $OutRoot -File | Where-Object { $_.Extension -in ".zip", ".msi", ".msix" } | ForEach-Object {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash.ToLowerInvariant()
    "$hash  $($_.Name)"
}
$Checksums | Set-Content -Encoding UTF8 (Join-Path $OutRoot "SHA256SUMS.txt")
Write-Host "Packaging complete. Artifacts in: $OutRoot"
