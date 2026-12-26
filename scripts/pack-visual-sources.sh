#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec bash "$root/scripts/pack-screen-objects.sh" "${1:-$root/obj/visual-sources/feed}" "${2:-}"
