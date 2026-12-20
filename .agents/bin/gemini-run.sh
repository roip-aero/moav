#!/usr/bin/env bash
# Runs Gemini CLI headlessly with API-key auth, isolated from the user's OAuth profile.
# Key is loaded from ~/.gemini/.env into this process only. All args pass through to gemini.
set -euo pipefail
GH="${GEMINI_RUN_HOME:-C:/Users/Research/AppData/Local/Temp/claude/s/501264488129/scratchpad/gemini-home}"
mkdir -p "$GH/.gemini"
[ -f "$GH/.gemini/settings.json" ] || printf '{ "security": { "auth": { "selectedType": "gemini-api-key" } } }\n' > "$GH/.gemini/settings.json"
set -a; . "$HOME/.gemini/.env"; set +a
export GEMINI_CLI_HOME="$GH"
exec gemini --skip-trust "$@"
