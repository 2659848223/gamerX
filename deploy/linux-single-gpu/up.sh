#!/usr/bin/env bash
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
: "${LUMINE_API_TOKEN:?Set LUMINE_API_TOKEN before starting the remote WebUI}"
if [[ -n "${LUMINE_MODEL_DIR:-}" ]] && [[ "$LUMINE_MODEL_DIR" != /* || ! -f "$LUMINE_MODEL_DIR/config.json" ]]; then
    echo 'LUMINE_MODEL_DIR must be an absolute path to a complete checkpoint.' >&2
    exit 1
fi

if (( EUID == 0 )); then
    bash "$here/init_uinput.sh" start
else
    sudo -n bash "$here/init_uinput.sh" start
fi
exec docker compose -f "$here/docker-compose.yml" --env-file "$here/.uinput.env" up -d --build "$@"
