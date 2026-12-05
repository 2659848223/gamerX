#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
runtime=/run/lumine-input
socket=$runtime/uinput.sock
device_env=$here/.uinput.env
runtime_env=$runtime/devices.env
unit=lumine-pilot-uinput.service
gid=${LUMINE_INPUT_GID:-${SUDO_GID:-0}}
[[ $EUID == 0 && $gid =~ ^[0-9]+$ ]] || { echo 'Run as root with a numeric input GID' >&2; exit 1; }

case ${1:-start} in
  start)
    [[ -c /dev/uinput ]] || modprobe uinput
    python3 -c 'import evdev' || { echo 'Install the host package python3-evdev' >&2; exit 1; }
    install -d -m 0750 -o 0 -g "$gid" "$runtime"
    install -m 0644 "$here/97-lumine-pilot-input.rules" /etc/udev/rules.d/97-lumine-pilot-input.rules
    udevadm control --reload-rules
    if ! systemctl is-active --quiet "$unit"; then
      systemctl reset-failed "$unit" 2>/dev/null || true
      systemd-run --unit="$unit" --collect --property=NoNewPrivileges=yes \
        --property=UMask=0077 /usr/bin/python3 "$here/uinput_daemon.py" \
        --socket "$socket" --device-env "$runtime_env" --gid "$gid"
    fi
    for ((i=0; i<100; i++)); do
      if [[ -S $socket && -s $runtime_env ]]; then
        install -m 0644 "$runtime_env" "$device_env"
        exit 0
      fi
      sleep 0.1
    done
    journalctl --no-pager -n 15 -u "$unit" >&2
    exit 1
    ;;
  stop)
    if systemctl is-active --quiet "$unit"; then systemctl stop "$unit"; fi
    ;;
  *) echo 'Usage: init_uinput.sh [start|stop]' >&2; exit 2 ;;
esac
