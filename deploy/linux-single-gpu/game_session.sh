#!/usr/bin/env bash
set -euo pipefail

if [[ -z "${LIBEI_SOCKET:-}" ]]; then
    echo 'Gamescope did not advertise its emulated input socket.' >&2
    exit 1
fi
if [[ "$LIBEI_SOCKET" = /* ]]; then
    input_socket=$LIBEI_SOCKET
else
    input_socket=$XDG_RUNTIME_DIR/$LIBEI_SOCKET
fi
ready_file=$PIPEWIRE_RUNTIME_DIR/game-input.ready

children=()
cleanup() {
    trap - EXIT
    rm -f -- "$ready_file"
    if (( ${#children[@]} )); then
        kill "${children[@]}" 2>/dev/null || true
        wait "${children[@]}" 2>/dev/null || true
    fi
}
trap cleanup EXIT
trap 'exit 143' TERM INT

evdev-to-eis "$input_socket" /dev/input/lumine-keyboard /dev/input/lumine-pointer "$ready_file" &
bridge=$!
children+=("$bridge")
for ((attempt=0; attempt < 100; attempt++)); do
    [[ ! -f "$ready_file" ]] || break
    kill -0 "$bridge" 2>/dev/null || break
    sleep 0.1
done
if [[ ! -f "$ready_file" ]]; then
    echo 'The dedicated Gamescope input bridge did not become ready.' >&2
    exit 1
fi
"$@" &
children+=("$!")
wait -n "${children[@]}"
