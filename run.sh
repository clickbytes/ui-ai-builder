#!/usr/bin/env bash
# Alive launcher for bash: builds and starts with alive.json; options override it.
#   ./run.sh [start|build|test] [--frontend js] [--planner rules|opencode|claude] [--model id[,id]] [--urls URL] [--config FILE]
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cmd="start"
case "${1:-}" in start|build|test) cmd="$1"; shift ;; esac
cfg="$root/alive.json"
args=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --config) cfg="$2"; shift 2 ;;
    *) args+=("$1"); shift ;;
  esac
done
case "$cmd" in
  build) exec dotnet build "$root/src/Alive.Launcher" -c Release --nologo -v quiet ;;
  test)  exec dotnet test "$root/Alive.slnx" -c Release --nologo ;;
esac
dotnet build "$root/src/Alive.Launcher" -c Release --nologo -v quiet
exe="$root/src/Alive.Launcher/bin/Release/net10.0/Alive"
[[ -f "$exe.exe" ]] && exe="$exe.exe"
cd "$root"
[[ -f "$cfg" ]] && args=(--config "$cfg" "${args[@]}")
exec "$exe" "${args[@]}"
