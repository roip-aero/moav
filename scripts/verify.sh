#!/usr/bin/env bash
# Fast repository verification: restore, build, format, analyzers, unit tests, npm lint/format/test.
# No distributed infrastructure, no telemetry exporter, no CI-provider coupling.
# Usage: scripts/verify.sh [--skip-npm] [--skip-dotnet]
set -euo pipefail
cd "$(dirname "$0")/.."
SKIP_NPM=0; SKIP_DOTNET=0
for a in "$@"; do case "$a" in --skip-npm) SKIP_NPM=1;; --skip-dotnet) SKIP_DOTNET=1;; *) echo "unknown option $a" >&2; exit 2;; esac; done
step() { printf '\n== %s\n' "$*"; }

if [ "$SKIP_DOTNET" = 0 ]; then
  step "dotnet SDK $(dotnet --version)"
  step "restore";  dotnet restore Moav.slnx
  step "build";    dotnet build Moav.slnx -c Release --no-restore
  step "format";   dotnet format Moav.slnx --verify-no-changes --no-restore
  step "test";     dotnet test --solution Moav.slnx -c Release --no-build
fi
if [ "$SKIP_NPM" = 0 ]; then
  step "node $(node --version), npm $(npm --version)"
  step "npm ci";   npm ci --no-audit --no-fund
  step "lint";     npm run lint
  step "format";   npm run format:check
  step "build";    npm run build
  step "test";     npm test
fi
step "verify passed"
