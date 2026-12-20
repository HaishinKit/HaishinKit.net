#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec bash "$root/scripts/pack-modules.sh" streaming "${1:-$root/obj/streaming/feed}" "${2:-}"
