#!/usr/bin/env python3
"""Own two dedicated Linux input devices and one local writer lease."""

import argparse
import asyncio
import json
import os
import signal
import subprocess
from pathlib import Path
from time import monotonic_ns
from typing import Any

KEYBOARD_NAME = "lumine-pilot keyboard"
POINTER_NAME = "lumine-pilot pointer"
BUTTONS = frozenset({"BTN_LEFT", "BTN_RIGHT", "BTN_MIDDLE"})
KEYS = frozenset(
    ["KEY_" + letter for letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"]
    + [f"KEY_F{i}" for i in range(1, 13)]
    + ["KEY_" + name for name in (
        "ESC TAB CAPSLOCK LEFTSHIFT LEFTCTRL LEFTALT RIGHTSHIFT RIGHTCTRL RIGHTALT SPACE ENTER "
        "BACKSPACE INSERT DELETE HOME END PAGEUP PAGEDOWN UP DOWN LEFT RIGHT SYSRQ SEMICOLON "
        "EQUAL COMMA MINUS DOT SLASH GRAVE LEFTBRACE BACKSLASH RIGHTBRACE APOSTROPHE"
    ).split()]
)


def normalize_update(data: object) -> tuple[frozenset[str], int, int, int]:
    if not isinstance(data, dict):
        raise ValueError("invalid input message")
    keys = data.get("keys")
    if not isinstance(keys, list) or len(keys) > len(KEYS | BUTTONS) or any(
        not isinstance(key, str) or key not in (KEYS | BUTTONS) for key in keys
    ):
        raise ValueError("invalid input key")
    dx, dy, wheel, deadline = (data.get(key) for key in ("dx", "dy", "wheel", "deadline_ns"))
    if any(type(value) is not int for value in (dx, dy, wheel, deadline)):
        raise ValueError("relative events must be integers")
    if not (-10000 <= dx <= 10000 and -10000 <= dy <= 10000 and -120 <= wheel <= 120):
        raise ValueError("relative input is out of range")
    if not 0 < deadline - monotonic_ns() <= 100_000_000:
        raise ValueError("input window expired")
    return frozenset(keys), dx, dy, wheel


class Inputs:
    def __init__(self, ecodes: Any, keyboard: Any, pointer: Any) -> None:
        self.ecodes, self.keyboard, self.pointer = ecodes, keyboard, pointer
        self.held: frozenset[str] = frozenset()

    def update(self, keys: frozenset[str], dx: int, dy: int, wheel: int) -> None:
        for group, state in ((self.held - keys, 0), (keys - self.held, 1)):
            for key in sorted(group):
                device = self.pointer if key in BUTTONS else self.keyboard
                device.write(self.ecodes.EV_KEY, self.ecodes.ecodes[key], state)
                self.held = (self.held | {key}) if state else (self.held - {key})
        for axis, delta in ((self.ecodes.REL_X, dx), (self.ecodes.REL_Y, dy), (self.ecodes.REL_WHEEL, wheel)):
            if delta:
                self.pointer.write(self.ecodes.EV_REL, axis, delta)
        self.keyboard.syn()
        self.pointer.syn()

    def release(self) -> None:
        self.update(frozenset(), 0, 0, 0)


class InputServer:
    def __init__(self, inputs: Inputs) -> None:
        self.inputs = inputs
        self.owner: asyncio.StreamWriter | None = None

    async def serve(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            while line := await reader.readline():
                packet = json.loads(line)
                if not isinstance(packet, dict):
                    raise ValueError("invalid packet")
                operation = packet.get("op")
                if operation == "state" and self.owner in (None, writer):
                    update = normalize_update(packet)
                    self.owner = writer
                    self.inputs.update(*update)
                elif operation == "release" and self.owner in (None, writer):
                    self.inputs.release()
                elif operation != "ping":
                    raise ValueError("unrecognized operation or another writer owns the lease")
                writer.write(b"ok\n")
                await writer.drain()
        except (ValueError, OSError):
            writer.write(b"error\n")
        finally:
            try:
                if self.owner is writer:
                    self.owner = None
                    self.inputs.release()
            finally:
                writer.close()
                try:
                    await writer.wait_closed()
                except OSError:
                    return


async def main(args: argparse.Namespace) -> None:
    from evdev import UInput, ecodes

    keyboard_caps = {ecodes.EV_KEY: [ecodes.ecodes[key] for key in sorted(KEYS)]}
    pointer_caps = {
        ecodes.EV_KEY: [ecodes.ecodes[key] for key in sorted(BUTTONS)],
        ecodes.EV_REL: [ecodes.REL_X, ecodes.REL_Y, ecodes.REL_WHEEL],
    }
    stopped = asyncio.Event()
    for signum in (signal.SIGTERM, signal.SIGINT):
        asyncio.get_running_loop().add_signal_handler(signum, stopped.set)
    with UInput(keyboard_caps, name=KEYBOARD_NAME) as keyboard, UInput(pointer_caps, name=POINTER_NAME) as pointer:
        inputs = Inputs(ecodes, keyboard, pointer)
        paths = (Path(keyboard.device.path), Path(pointer.device.path))
        if any(path.parent != Path("/dev/input") or not path.name.startswith("event") for path in paths):
            raise RuntimeError("uinput did not create dedicated event devices")
        subprocess.run(["udevadm", "settle", "--timeout=5"], check=True, timeout=6)
        for path in paths:
            os.chown(path, 0, args.gid)
            path.chmod(0o640)
        if args.socket.is_socket():
            args.socket.unlink()
        server = await asyncio.start_unix_server(InputServer(inputs).serve, args.socket, limit=4096)
        try:
            os.chown(args.socket, 0, args.gid)
            args.socket.chmod(0o660)
            temporary = args.device_env.with_suffix(".tmp")
            temporary.write_text(
                f"LUMINE_KEYBOARD_DEVICE={paths[0]}\nLUMINE_MOUSE_DEVICE={paths[1]}\nLUMINE_INPUT_GID={args.gid}\n",
                encoding="ascii",
            )
            temporary.chmod(0o644)
            temporary.replace(args.device_env)
            async with server:
                await stopped.wait()
        finally:
            inputs.release()
            args.socket.unlink(missing_ok=True)
            args.device_env.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--socket", type=Path, required=True)
    parser.add_argument("--device-env", type=Path, required=True)
    parser.add_argument("--gid", type=int, required=True)
    asyncio.run(main(parser.parse_args()))
