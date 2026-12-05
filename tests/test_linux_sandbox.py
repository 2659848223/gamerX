import json
import runpy
from pathlib import Path
from time import monotonic_ns
from types import SimpleNamespace

import pytest

from core.protocol import EVDEV_CODE_BY_KEY
from core.sandbox.linux_container import ContainerConfig, gstreamer_command, input_update

_DAEMON = Path(__file__).resolve().parents[1] / "deploy" / "linux-single-gpu" / "uinput_daemon.py"


def test_dedicated_device_vocab_and_relative_events() -> None:
    daemon = runpy.run_path(str(_DAEMON))
    assert daemon["KEYS"] | daemon["BUTTONS"] == set(EVDEV_CODE_BY_KEY.values())
    message = json.loads(input_update(frozenset({"W", "LB"}), 7, -4, 1))
    message["deadline_ns"] = monotonic_ns() + 70_000_000
    assert daemon["normalize_update"](message) == (frozenset({"KEY_W", "BTN_LEFT"}), 7, -4, 1)
    message["deadline_ns"] = 0
    with pytest.raises(ValueError, match="expired"):
        daemon["normalize_update"](message)

    class Device:
        def __init__(self) -> None:
            self.events: list[tuple[int, int, int]] = []

        def write(self, kind: int, code: int, value: int) -> None:
            self.events.append((kind, code, value))

        def syn(self) -> None:
            self.events.append((0, 0, 0))

    codes = SimpleNamespace(EV_KEY=1, EV_REL=2, REL_X=0, REL_Y=1, REL_WHEEL=8,
                            ecodes={"KEY_W": 17, "BTN_LEFT": 272})
    keyboard, pointer = Device(), Device()
    devices = daemon["Inputs"](codes, keyboard, pointer)
    devices.update(frozenset({"KEY_W", "BTN_LEFT"}), 7, -4, 1)
    devices.update(frozenset({"KEY_W"}), 0, 0, 0)
    devices.release()
    assert [event for event in keyboard.events if event[0]] == [(1, 17, 1), (1, 17, 0)]
    assert [event for event in pointer.events if event[0]] == [
        (1, 272, 1), (2, 0, 7), (2, 1, -4), (2, 8, 1), (1, 272, 0),
    ]


def test_pipewire_capture_and_nvenc_share_one_video_source() -> None:
    command = gstreamer_command(ContainerConfig(rtsp_url="rtsp://127.0.0.1:8554/game", audio_target="lumine.monitor"))
    assert command.count("pipewiresrc") == 1
    assert "target-object=gamescope" in command
    assert "video/x-raw,width=1920,height=1080" in command
    assert "video/x-raw,framerate=5/1" in command
    assert {"fdsink", "nvh264enc", "publisher.sink_0", "publisher.sink_1"} <= set(command)
