#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
exec dotnet run --project scripts/history-load/Moav.HistoryLoad.csproj -c Release -- "${@}"
