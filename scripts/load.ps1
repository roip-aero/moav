#!/usr/bin/env pwsh
# Load, endurance and overload harness. Options: --smoke, --duration hh:mm:ss, --microbench, or none for the benchmark.
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- @args
exit $LASTEXITCODE
