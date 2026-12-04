"""Start the Windows desktop shell and its local control backend."""

from __future__ import annotations

import argparse
import logging
import os
import subprocess
import sys
import time
import webbrowser
from pathlib import Path

import httpx
from pydantic import ValidationError

from desktop.hud import HudTelemetry, WindowsHud

_logger = logging.getLogger(__name__)


def _server_url(value: str) -> str:
    try:
        url = httpx.URL(value)
    except httpx.InvalidURL as error:
        raise argparse.ArgumentTypeError(str(error)) from error
    if (
        url.scheme not in ("http", "https") or not url.host or url.userinfo
        or url.query or url.fragment
    ):
        raise argparse.ArgumentTypeError("provide an HTTP(S) console URL without embedded credentials")
    return str(url).rstrip("/")


def _load_telemetry(client: httpx.Client, server: str) -> HudTelemetry:
    response = client.get(f"{server}/api/telemetry")
    response.raise_for_status()
    return HudTelemetry.model_validate_json(response.content)


def _wait_ready(client: httpx.Client, server: str, process: subprocess.Popen[bytes]) -> None:
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"local backend exited with status {process.returncode}")
        try:
            _load_telemetry(client, server)
        except (httpx.HTTPError, ValidationError):
            time.sleep(0.15)
        else:
            return
    raise TimeoutError("local backend did not become ready in 20 seconds")


def _close_backend(
    client: httpx.Client, server: str, process: subprocess.Popen[bytes], ready: bool
) -> None:
    if process.poll() is not None:
        return
    if ready:
        try:
            response = client.post(f"{server}/api/emergency-stop", timeout=3)
            response.raise_for_status()
        except httpx.HTTPError:
            _logger.error("后台未确认急停，后台进程仍在运行。可用 Ctrl+F12 急停。")
            return
    process.terminate()
    process.wait(timeout=5)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="python -m desktop", description="Lumine Pilot Windows launcher")
    parser.add_argument("--port", type=int, default=8765, help="port for the local control backend")
    parser.add_argument("--url", type=_server_url, help="attach to a running control backend")
    parser.add_argument("--no-hud", action="store_true", help="start with the overlay hidden")
    args = parser.parse_args(argv)
    if sys.platform != "win32":
        parser.exit(1, "The desktop launcher requires Windows. Use the web control panel.\n")
    if not 1 <= args.port <= 65535:
        parser.error("port must be between 1 and 65535")

    server = args.url or f"http://127.0.0.1:{args.port}"
    token = os.environ.get("LUMINE_API_TOKEN")
    headers = {"Authorization": f"Bearer {token}"} if token else {}
    process: subprocess.Popen[bytes] | None = None
    hud: WindowsHud | None = None
    ready = False

    def open_console() -> None:
        webbrowser.open(server)

    logging.basicConfig(level=logging.INFO)
    with httpx.Client(headers=headers, timeout=0.4, trust_env=False) as client:
        try:
            if args.url is None:
                # Keep the launcher and owned server free of an extra console window.
                executable = Path(sys.executable)
                if executable.name.casefold() == "pythonw.exe":
                    executable = executable.with_name("python.exe")
                process = subprocess.Popen(
                    [str(executable), "-m", "backend", "--host", "127.0.0.1", "--port", str(args.port)],
                    creationflags=subprocess.CREATE_NO_WINDOW,
                )
                _wait_ready(client, server, process)
                ready = True
            hud = WindowsHud(open_console, visible=not args.no_hud)
            open_console()
            hud.run(lambda: _load_telemetry(client, server))
        except KeyboardInterrupt:
            return 0
        except (OSError, RuntimeError, ImportError) as error:
            _logger.error("%s", error)
            return 1
        finally:
            try:
                if hud is not None:
                    hud.close()
            finally:
                if process is not None:
                    _close_backend(client, server, process, ready)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
