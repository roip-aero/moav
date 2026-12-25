#!/usr/bin/env bash
# Load, endurance and overload harness. Options: --smoke, --duration hh:mm:ss, --microbench, or none for the benchmark.
set -euo pipefail
cd "$(dirname "$0")/.."
exec dotnet run --project scripts/load/Moav.Load.csproj -c Release -- "$@"
