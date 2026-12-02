<#
.SYNOPSIS
    Publishes and packages DroidForge for Windows (portable ZIP + optional WiX v5 MSI + optional Authenticode signing).
.EXAMPLE
    .\scripts\package-windows.ps1 -Runtime win-x64 -Version 1.0.0
#>
[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Version = "1.0.0",
    [switch]$SelfContained = $true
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

Write-Host "Publishing DroidForge $Version for $Runtime..."
& $DotNet publish (Join-Path $RepoRoot "src\DroidForge.Desktop\DroidForge.Desktop.csproj") `
    -c Release -r $Runtime --self-contained:$SelfContained `
    -p:PublishSingleFile=false `
    -p:Version=$Version `
    -o $PublishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Optional Authenticode signing of DroidForge.exe
$ExePath = Join-Path $PublishDir "DroidForge.exe"
if ($env:SIGN_CERT_THUMBPRINT -and (Get-Command signtool -ErrorAction SilentlyContinue)) {
    Write-Host "Signing $ExePath via Authenticode..."
    & signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 $env:SIGN_CERT_THUMBPRINT $ExePath
    if ($LASTEXITCODE -ne 0) { throw "signtool failed." }
}

# Portable ZIP package (uses .NET ZipFile directly to avoid non-interactive Write-Progress issues)
$ZipPath = Join-Path $OutRoot "DroidForge-$Version-$Runtime-portable.zip"
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($PublishDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# Optional WiX Toolset v5 MSI installer
if (Get-Command wix -ErrorAction SilentlyContinue) {
    $MsiPath = Join-Path $OutRoot "DroidForge-$Version-$Runtime.msi"
    Write-Host "Building MSI installer ($MsiPath)..."
    & wix build (Join-Path $RepoRoot "tools\packaging\windows\Package.wxs") `
        -d "ProductVersion=$Version" `
        -d "PublishDir=$PublishDir" `
        -d "IconPath=$(Join-Path $RepoRoot 'tools\packaging\icons\droidforge.ico')" `
        -o $MsiPath
    if ($LASTEXITCODE -ne 0) { throw "wix build failed." }

    if ($env:SIGN_CERT_THUMBPRINT -and (Get-Command signtool -ErrorAction SilentlyContinue)) {
        & signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 $env:SIGN_CERT_THUMBPRINT $MsiPath
    }
} else {
    Write-Host "WiX Toolset v5 not found on PATH; skipping .msi creation (portable .zip created)."
}

# Generate SHA256SUMS.txt
$Checksums = Get-ChildItem -Path $OutRoot -File | Where-Object { $_.Extension -in ".zip", ".msi", ".msix" } | ForEach-Object {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash.ToLowerInvariant()
    "$hash  $($_.Name)"
}
$Checksums | Set-Content -Encoding UTF8 (Join-Path $OutRoot "SHA256SUMS.txt")
Write-Host "Packaging complete. Artifacts in: $OutRoot"
