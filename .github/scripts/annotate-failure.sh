#!/usr/bin/env bash
# Usage: annotate-failure.sh <log-file>
# Posts the lines that explain a failed run as GitHub Actions error annotations,
# so a failure can be diagnosed without downloading the (authenticated) job log.
set -u
LOG="$1"
[ -f "$LOG" ] || { echo "::error::no log at $LOG"; exit 0; }
enc() { sed -e 's/%/%25/g' | awk 'BEGIN{ORS="%0A"} {print}' | sed -e 's/\r/%0D/g'; }
# 1) Lines that usually name the failure (test runners, compilers, npm, node).
grep -nE "error|failed|FAIL|✖|Assert|Exception|Expected|Received|ERR!|AssertionError|exit code" "$LOG" \
  | grep -vE " 0 Error\(s\)|failed: 0| 0 failed|--no-error-on" | tail -n 120 > "${RUNNER_TEMP:-/tmp}/moav-hits.txt" || true
rm -f "${RUNNER_TEMP:-/tmp}"/moav-chunk.*; split -l 30 "${RUNNER_TEMP:-/tmp}/moav-hits.txt" "${RUNNER_TEMP:-/tmp}/moav-chunk." 2>/dev/null || true
n=0; for f in "${RUNNER_TEMP:-/tmp}"/moav-chunk.*; do [ -s "$f" ] || continue; n=$((n+1)); [ $n -gt 4 ] && break
  echo "::error title=verify failure lines ($n)::$(cut -c1-400 "$f" | enc)"; done
# 2) The tail of the log, for context.
echo "::error title=verify log tail::$(tail -n 60 "$LOG" | cut -c1-300 | enc)"
