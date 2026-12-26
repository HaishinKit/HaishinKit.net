#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec bash "$root/scripts/pack-modules.sh" screen-objects "${1:-$root/obj/screen-objects/feed}" "${2:-}"
