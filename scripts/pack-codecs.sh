#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec bash "$root/scripts/pack-modules.sh" codecs "${1:-$root/obj/codecs/feed}" "${2:-}"
