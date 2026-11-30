<#
.SYNOPSIS
    Installs a repository-local .NET 10 SDK into .dotnet/ without modifying machine-wide state.
#>
[CmdletBinding()]
param(
    [string]$Channel = '10.0'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$installDir = Join-Path $repoRoot '.dotnet'
$installScript = Join-Path $repoRoot 'dotnet-install.ps1'

try {
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installScript -UseBasicParsing
    & $installScript -Channel $Channel -InstallDir $installDir -NoPath
    Write-Host "Installed .NET SDK into $installDir"
}
finally {
    if (Test-Path $installScript) {
        Remove-Item $installScript -Force
    }
}
