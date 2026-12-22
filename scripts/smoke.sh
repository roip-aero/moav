#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
npm run build --workspace @moav/client
dotnet run -c Release --file scripts/smoke.cs
