#!/usr/bin/env bash
# Container health check without curl: exits 0 when GET <path> on the local port 8080 answers 200.
set -eu
exec 3<>/dev/tcp/127.0.0.1/8080
printf 'GET %s HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' "$1" >&3
IFS= read -r status <&3
case "$status" in
  *' 200 '*) exit 0 ;;
  *) exit 1 ;;
esac
