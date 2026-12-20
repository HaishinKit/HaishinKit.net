#!/usr/bin/env bash
# Ubuntu 24.04 (WirePlumber 0.4). Pass the command for the built LinuxAudio executable.
set -euo pipefail
if [[ ${1:-} != --private-bus ]]; then
    exec dbus-run-session -- bash "$0" --private-bus "$@"
fi
shift
runner=$(command -v "${1:?expected dotnet and path to LinuxAudio.dll}")
shift
runtime=$(mktemp -d)
cleanup() {
    if [[ -n ${watcher:-} ]]; then kill "$watcher" 2>/dev/null || true; fi
    if [[ -n ${policy:-} ]]; then kill -CONT "$policy" 2>/dev/null || true; kill "$policy" 2>/dev/null || true; fi
    if [[ -n ${daemon:-} ]]; then kill "$daemon" 2>/dev/null || true; fi
    wait || true
    rm -rf -- "$runtime"
}
trap cleanup EXIT
export HOME="$runtime" XDG_RUNTIME_DIR="$runtime" XDG_CONFIG_HOME="$runtime" XDG_STATE_HOME="$runtime"
export PIPEWIRE_RUNTIME_DIR="$runtime" PIPEWIRE_REMOTE=pipewire-0
pw_config=${PIPEWIRE_CONFIG_DIR:-/usr/share/pipewire}
wp_config=${WIREPLUMBER_DATA_DIR:-/usr/share/wireplumber}
export PIPEWIRE_CONFIG_DIR="$runtime/pipewire" WIREPLUMBER_CONFIG_DIR="$runtime/wireplumber"
mkdir -p "$PIPEWIRE_CONFIG_DIR/pipewire.conf.d"
cp "$pw_config"/*.conf "$PIPEWIRE_CONFIG_DIR/"
cp -R "$wp_config" "$WIREPLUMBER_CONFIG_DIR"
# Disable hardware discovery before starting policy. Refuse unknown config layouts.
sed -i '/name = bluetooth.lua/d' "$WIREPLUMBER_CONFIG_DIR/wireplumber.conf"
sed -i '/_monitor\.enable()/d' "$WIREPLUMBER_CONFIG_DIR/main.lua.d/90-enable-all.lua"
cat >"$PIPEWIRE_CONFIG_DIR/pipewire.conf.d/virtual.conf" <<'EOF'
context.modules = [
    { name = libpipewire-module-loopback
      args = {
         audio.position = [ FL FR ]
         capture.props = { node.name = "TestSink" node.description = "Test Output" media.class = "Audio/Sink" }
         playback.props = { node.name = "TestSource" node.description = "Test Input" media.class = "Audio/Source" }
      }
    }
]
EOF

pipewire &
daemon=$!
for attempt in {1..100}; do
    kill -0 "$daemon"
    [[ -S "$runtime/$PIPEWIRE_REMOTE" ]] && break
    sleep 0.05
done
[[ -S "$runtime/$PIPEWIRE_REMOTE" ]]
wireplumber &
policy=$!
sleep 1
kill -0 "$daemon" "$policy"
# Neither enumeration nor streaming may depend on a command-line helper.
# Keep the nodes visible while preventing new streams from linking.
kill -STOP "$policy"
timeout 8 env PATH=/nonexistent "$runner" "$@" --connecting
kill -CONT "$policy"
timeout 35 env PATH=/nonexistent "$runner" "$@" --virtual
(
    until [[ -f "$runtime/hk-stop-server" ]]; do sleep 0.05; done
    kill "$daemon"
) &
watcher=$!
timeout 12 env PATH=/nonexistent "$runner" "$@" --disconnect
wait "$watcher"
watcher=
wait "$daemon" || true
daemon=
