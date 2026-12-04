import argparse
import subprocess
from types import ModuleType
from unittest.mock import MagicMock

import httpx
import pytest

from desktop.__main__ import _close_backend, _load_telemetry, _server_url
from desktop.hud import HudTelemetry, WindowsHud


def test_hud_renders_current_thought_state_and_latency_from_backend() -> None:
    def request(req: httpx.Request) -> httpx.Response:
        assert req.method == "GET"
        assert req.url.path == "/api/telemetry"
        return httpx.Response(200, json={
            "thought": "Turn right.\nOpen the door.",
            "rtt_ms": 21.4,
            "inference_ms": 167.6,
            "state": "RUNNING",
            "hud_visible": True,
        })

    with httpx.Client(transport=httpx.MockTransport(request)) as client:
        telemetry = _load_telemetry(client, "http://localhost:8765")
    assert telemetry.hud_visible is True
    headline, detail = telemetry.display()
    assert headline == "RUNNING   RTT 21 ms   推理 168 ms"
    assert detail == "Turn right. Open the door."
    assert "等待模型思考" in HudTelemetry(state="IDLE").display()


@pytest.mark.parametrize("status", [200, 503])
def test_owned_backend_shutdown_requires_emergency_release_response(status: int) -> None:
    calls: list[str] = []
    process = MagicMock(spec=subprocess.Popen)
    process.poll.return_value = None
    process.terminate.side_effect = lambda: calls.append("terminate")

    def request(req: httpx.Request) -> httpx.Response:
        calls.append(f"{req.method} {req.url.path}")
        return httpx.Response(status)

    with httpx.Client(transport=httpx.MockTransport(request)) as client:
        _close_backend(client, "http://localhost:8765", process, ready=True)
    assert calls == (
        ["POST /api/emergency-stop", "terminate"]
        if status == 200 else ["POST /api/emergency-stop"]
    )


def test_console_url_must_be_http_and_excludes_embedded_credentials() -> None:
    assert _server_url("https://example.com/pilot/") == "https://example.com/pilot"
    with pytest.raises(argparse.ArgumentTypeError):
        _server_url("http://user:secret@example.com/")
    with pytest.raises(argparse.ArgumentTypeError):
        _server_url("file:///C:/Windows/System32")

def test_hud_show_hide_uses_no_activate_window_position_flags() -> None:
    hud = WindowsHud.__new__(WindowsHud)
    gui = MagicMock()
    hud._gui = gui
    hud._con = ModuleType("win32con")
    constants = {
        "HWND_TOPMOST": -1,
        "SWP_NOSIZE": 0x01,
        "SWP_NOMOVE": 0x02,
        "SWP_NOACTIVATE": 0x10,
        "SWP_SHOWWINDOW": 0x40,
        "SWP_HIDEWINDOW": 0x80,
    }
    for name, value in constants.items():
        setattr(hud._con, name, value)
    hud._window = 41

    hud._show(True)
    hud._show(False)

    assert [args.args[-1] for args in gui.SetWindowPos.call_args_list] == [0x53, 0x93]
    gui.ShowWindow.assert_not_called()
