#requires -Version 5.1
<#
.SYNOPSIS
  Full local verification for SE2-ProtoBridge-Core (Windows only).
.DESCRIPTION
  1. Runs the pure unit tests.
  2. Builds the sample SE2 plugin against the local Steam install (Private=false Keen references).
  3. Fails if any Keen/VRage/Game2/SpaceEngineers2 binary ended up in the sample output.
.PARAMETER SE2InstallDir
  Override the Steam SE2 install folder (default comes from build/SE2ProtoBridgeCore.props).
.PARAMETER SkipSample
  Run unit tests only (no game install required).
#>
param(
    [string]$SE2InstallDir = "",
    [switch]$SkipSample
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

function Invoke-Step([string]$name, [scriptblock]$action) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $action
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit code $LASTEXITCODE)." }
}

Invoke-Step "run unit tests (Release)" {
    dotnet run --project tests/SE2ProtoBridgeCore.Tests/SE2ProtoBridgeCore.Tests.csproj -c Release
}

if (-not $SkipSample) {
    $extra = @()
    if ($SE2InstallDir) { $extra += "-p:SE2InstallDir=$SE2InstallDir" }
    Invoke-Step "build sample plugin (Release)" {
        dotnet build samples/SampleSe2Plugin/SampleSe2Plugin.csproj -c Release @extra
    }

    $out = Join-Path $root "samples/SampleSe2Plugin/bin/Release/net9.0"
    $files = Get-ChildItem $out -File -ErrorAction Stop
    $forbidden = $files | Where-Object { $_.Name -match '^(VRage|Game2|SpaceEngineers2|Keen)' }
    if ($forbidden) {
        throw "Keen binaries found in sample output: $($forbidden.Name -join ', ')"
    }

    $dlls = @($files | Where-Object { $_.Extension -eq '.dll' } | Select-Object -ExpandProperty Name)
    if ($dlls.Count -ne 1 -or $dlls[0] -ne 'SampleSe2Plugin.dll') {
        throw "Unexpected runtime DLLs in sample output (expected only SampleSe2Plugin.dll): $($dlls -join ', ')"
    }

    Write-Host "Output hygiene OK: $($files.Name -join ', ')" -ForegroundColor Green
}

Write-Host "All checks passed." -ForegroundColor Green
