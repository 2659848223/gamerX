#!/usr/bin/env bash
set -euo pipefail

export PIPEWIRE_RUNTIME_DIR=${PIPEWIRE_RUNTIME_DIR:-/run/lumine-media}
export XDG_RUNTIME_DIR=${XDG_RUNTIME_DIR:-/run/lumine-gamescope}
export PULSE_RUNTIME_PATH=${PULSE_RUNTIME_PATH:-$PIPEWIRE_RUNTIME_DIR/pulse}
export PULSE_SERVER=${PULSE_SERVER:-unix:$PULSE_RUNTIME_PATH/native}
export HOME=/home/lumine
export USER=lumine

if (( EUID == 0 )); then
    install -d -m 0700 -o 1000 -g 1000 "$HOME" "$XDG_RUNTIME_DIR" \
        "$PIPEWIRE_RUNTIME_DIR" "$PULSE_RUNTIME_PATH"
    exec setpriv --reuid=1000 --regid=1000 --keep-groups dbus-run-session -- "$0" "$@"
fi

for manifest in /etc/vulkan/icd.d/nvidia_icd.json /usr/share/vulkan/icd.d/nvidia_icd.json; do
    if [[ -f "$manifest" ]]; then
        export VK_DRIVER_FILES="$manifest"
        break
    fi
done
if [[ -z "${VK_DRIVER_FILES:-}" ]] || ! vulkaninfo --summary | grep -E 'vendorID.*0x10de' >/dev/null; then
    echo 'NVIDIA Vulkan unavailable. Check Container Toolkit graphics/compat32 access.' >&2
    exit 1
fi

children=()
cleanup() {
    trap - EXIT
    rm -f -- "$PIPEWIRE_RUNTIME_DIR/game-input.ready"
    if (( ${#children[@]} )); then
        kill "${children[@]}" 2>/dev/null || true
        wait "${children[@]}" 2>/dev/null || true
    fi
}
trap cleanup EXIT
trap 'exit 143' TERM INT

rm -f -- "$PIPEWIRE_RUNTIME_DIR/game-input.ready"
pipewire &
pipewire_pid=$!
children+=("$pipewire_pid")
for ((attempt=0; attempt < 100; attempt++)); do
    [[ ! -S "$PIPEWIRE_RUNTIME_DIR/pipewire-0" ]] || break
    kill -0 "$pipewire_pid" 2>/dev/null || break
    sleep 0.1
done
if [[ ! -S "$PIPEWIRE_RUNTIME_DIR/pipewire-0" ]]; then
    echo 'The private PipeWire video socket did not become ready.' >&2
    exit 1
fi
wireplumber &
children+=("$!")
pipewire-pulse &
children+=("$!")
for ((attempt=0; attempt < 100; attempt++)); do
    if [[ -S "$PIPEWIRE_RUNTIME_DIR/pipewire-0" ]] && pactl info >/dev/null 2>&1; then
        break
    fi
    sleep 0.1
done
if ! pactl info >/dev/null 2>&1; then
    echo 'The private PipeWire audio session did not become ready.' >&2
    exit 1
fi
pactl load-module module-null-sink sink_name=lumine sink_properties=device.description=LuminePilot >/dev/null
pactl set-default-sink lumine

gamescope --backend headless -W 1920 -H 1080 -w 1920 -h 1080 -r 60 \
    -- /usr/local/bin/game-session "$@" &
children+=("$!")
wait -n "${children[@]}"
