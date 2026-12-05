#!/usr/bin/env bash
set -euo pipefail

: "${LUMINE_API_TOKEN:?Set LUMINE_API_TOKEN to protect the remote WebUI}"
if [[ -n "${LUMINE_WEBRTC_HOSTS:-}" ]]; then
    export MTX_WEBRTCADDITIONALHOSTS="$LUMINE_WEBRTC_HOSTS"
fi
if ! gst-inspect-1.0 nvh264enc >/dev/null 2>&1; then
    echo 'NVENC unavailable. Check NVIDIA video capability and driver support.' >&2
    exit 1
fi

children=()
cleanup() {
    trap - EXIT
    kill "${children[@]}" 2>/dev/null || true
    wait "${children[@]}" 2>/dev/null || true
}
trap cleanup EXIT
trap 'exit 143' TERM INT

mediamtx /etc/mediamtx.yml &
children+=("$!")
python -m backend --host "${LUMINE_HOST:-0.0.0.0}" --port "${LUMINE_PORT:-8765}" &
children+=("$!")
wait -n "${children[@]}"
