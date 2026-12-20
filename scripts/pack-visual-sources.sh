#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec bash "$root/scripts/pack-modules.sh" visual-sources "${1:-$root/obj/visual-sources/feed}" "${2:-}"
