#!/usr/bin/env pwsh
[CmdletBinding()]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$CakeArguments = @()
)

$ErrorActionPreference = 'Stop'
$RepoRoot = $PSScriptRoot
Set-Location -LiteralPath $RepoRoot

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
}

function Read-RequiredSdk {
    $defaultVersion = '10.0.100'
    $configPath = Join-Path $RepoRoot 'build.config'
    if (-not (Test-Path -LiteralPath $configPath)) { return $defaultVersion }
    $match = Select-String -Path $configPath -Pattern '^\s*DOTNET_VERSION=(.+?)\s*$' | Select-Object -First 1
    if ($match -and $match.Matches[0].Groups[1].Value) { return $match.Matches[0].Groups[1].Value.Trim() }
    return $defaultVersion
}

function Get-DotNetVersion {
    param([string]$Executable = 'dotnet')
    try {
        $lines = & $Executable --version 2>$null
        if ($LASTEXITCODE -eq 0 -and $lines) {
            $line = ($lines | Select-Object -First 1).ToString().Trim()
            return [version]$line
        }
    } catch {
    }
    return $null
}

function Ensure-DotNet {
    param([string]$RequiredVersion)

    $required = [version]$RequiredVersion
    $current = Get-DotNetVersion
    if ($current -and $current.CompareTo($required) -ge 0) { return }

    Write-Host "Installing .NET SDK $RequiredVersion into $RepoRoot\.dotnet ..."
    $installDir = Join-Path $RepoRoot '.dotnet'
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    $installer = Join-Path $installDir 'dotnet-install.ps1'
    if (-not (Test-Path -LiteralPath $installer)) {
        $webClient = New-Object System.Net.WebClient
        $webClient.DownloadFile('https://dot.net/v1/dotnet-install.ps1', $installer)
    }

    & $installer -Version $RequiredVersion -InstallDir $installDir -NoPath

    $dotnetExe = if ($env:OS -eq 'Windows_NT') { Join-Path $installDir 'dotnet.exe' } else { Join-Path $installDir 'dotnet' }
    $installedVersion = if (Test-Path -LiteralPath $dotnetExe) { Get-DotNetVersion -Executable $dotnetExe } else { $null }
    if (-not $installedVersion -or $installedVersion.CompareTo($required) -lt 0) {
        throw "Failed to install .NET SDK $RequiredVersion into $installDir."
    }

    $env:DOTNET_ROOT = $installDir
    $separator = [IO.Path]::PathSeparator
    $env:PATH = "$installDir$separator$env:PATH"
}

function Invoke-Checked {
    param([string[]]$Command)
    Write-Host "> dotnet $($Command -join ' ')"
    & dotnet @Command
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Ensure-DotNet -RequiredVersion (Read-RequiredSdk)

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Invoke-Checked @('tool', 'restore')
Invoke-Checked @('tool', 'run', 'dotnet-cake', '--', './build.cake', '--bootstrap')
Invoke-Checked (@('tool', 'run', 'dotnet-cake', '--', './build.cake') + $CakeArguments)
