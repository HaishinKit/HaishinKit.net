#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$(mktemp -d "${TMPDIR:-/tmp}/hkmacaudio-tests.XXXXXX")"
trap 'rm -rf "$out"' EXIT
cat "$root/Mixer/Devices/MacOS/audio/Audio.swift" "$root/validation/macos-audio-io/AudioTests.swift" > "$out/AudioTests.swift"
xcrun swiftc -O -parse-as-library "$out/AudioTests.swift" -o "$out/tests"
"$out/tests"
