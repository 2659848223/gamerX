from __future__ import annotations

import asyncio
import ctypes as ct
from collections.abc import Callable
from time import perf_counter
from types import SimpleNamespace

import numpy as np
import pytest

from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionSlice
from core.sandbox import Frame, ManualInputEvent
from core.sandbox import windows_local
from core.sandbox._win32 import (
    INPUT_KEYBOARD,
    INPUT_MOUSE,
    KEYEVENTF_EXTENDEDKEY,
    KEYEVENTF_KEYUP,
    KEYEVENTF_SCANCODE,
    MOUSEEVENTF_LEFTDOWN,
    MOUSEEVENTF_LEFTUP,
    MOUSEEVENTF_MOVE,
    MOUSEEVENTF_WHEEL,
    Input,
    _EmergencyChord,
)
from core.sandbox.windows_local import WindowsLocalSandbox


class FakeHook:
    def __init__(self, callback: Callable[[], None]) -> None:
        self.callback = callback
        self.started = False

    def start(self) -> None:
        self.started = True

    def stop(self) -> None:
        self.started = False


class FakeWindows:
    def __init__(self) -> None:
        self.size_and_dpi = (1920, 1080, 96)
        self.acceleration = False
        self.batches: list[list[Input]] = []
        self.partial: int | None = None
        self.hook: FakeHook | None = None
        self.last_send_at = 0.0

    def display(self) -> tuple[int, int, int]:
        return self.size_and_dpi

    def pointer_acceleration(self) -> bool:
        return self.acceleration

    def send_input(self, events: list[Input]) -> tuple[int, int]:
        self.last_send_at = perf_counter()
        self.batches.append(events)
        if self.partial is not None:
            count, self.partial = self.partial, None
            return count, 5
        return len(events), 0

    def emergency_hook(self, callback: Callable[[], None]) -> FakeHook:
        self.hook = FakeHook(callback)
        return self.hook


class FakeCamera:
    def __init__(self, failure: str | None = None) -> None:
        self.failure = failure
        self.is_capturing = False
        self.released = False

    def start(self, *, target_fps: int, video_mode: bool) -> None:
        assert target_fps == 60 and video_mode
        if self.failure == "startup":
            raise PermissionError("DuplicateOutput denied")
        self.is_capturing = True

    def grab(self, *, copy: bool) -> Frame | None:
        assert copy
        if self.failure == "stream":
            raise OSError("capture lost")
        if self.failure == "no_frame":
            return None
        return np.zeros((FRAME_HEIGHT, FRAME_WIDTH, 3), dtype=np.uint8)

    def release(self) -> None:
        self.released = True
        self.is_capturing = False


@pytest.mark.asyncio
async def test_windows_preflight_lists_each_failed_requirement() -> None:
    native = FakeWindows()
    native.size_and_dpi = (2560, 1440, 120)
    native.acceleration = True
    sandbox = WindowsLocalSandbox(_native=native, _camera_factory=FakeCamera)
    report = await sandbox.preflight_check()
    assert not report.ready
    assert {check.name for check in report.checks if not check.passed} == {
        "resolution", "dpi", "pointer_precision",
    }
    with pytest.raises(RuntimeError, match="preflight failed"):
        await sandbox.start()
    assert native.hook is None


@pytest.mark.asyncio
async def test_non_windows_preflight_explains_unsupported_platform(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(windows_local, "sys", SimpleNamespace(platform="linux"))
    report = await WindowsLocalSandbox().preflight_check()
    assert not report.ready
    assert report.checks[0].name == "windows"


@pytest.mark.asyncio
async def test_input_uses_extended_scan_codes_relative_motion_and_transition_batches() -> None:
    native = FakeWindows()
    camera = FakeCamera()
    sandbox = WindowsLocalSandbox(_native=native, _camera_factory=lambda: camera)
    await sandbox.start()
    try:
        frame = await sandbox.capture_frame()
        assert frame.shape == (1080, 1920, 3) and frame.dtype == np.uint8
        await sandbox.execute_action_slice(ActionSlice(
            keys=frozenset({"RCtrl", "W", "LB"}), dx=2, dy=-3, wheel=-20,
        ))
        first = native.batches[0]
        assert len(first) == 5
        assert ct.sizeof(Input) == (40 if ct.sizeof(ct.c_void_p) == 8 else 28)
        assert first[0].type == INPUT_KEYBOARD
        assert first[0].payload.ki.wScan == 0x1D
        assert first[0].payload.ki.dwFlags == KEYEVENTF_SCANCODE | KEYEVENTF_EXTENDEDKEY
        assert first[1].type == INPUT_MOUSE
        assert first[1].payload.mi.dwFlags == MOUSEEVENTF_LEFTDOWN
        assert first[2].payload.ki.wScan == 0x11
        assert (first[3].payload.mi.dx, first[3].payload.mi.dy) == (2, -3)
        assert first[3].payload.mi.dwFlags & MOUSEEVENTF_MOVE
        assert not first[3].payload.mi.dwFlags & 0x8000
        assert first[4].payload.mi.dwFlags == MOUSEEVENTF_WHEEL
        assert ct.c_int32(first[4].payload.mi.mouseData).value == -20

        await sandbox.execute_action_slice(ActionSlice(keys=frozenset({"RCtrl", "W"})))
        assert [event.payload.mi.dwFlags for event in native.batches[1]] == [MOUSEEVENTF_LEFTUP]
        await sandbox.inject_manual_event(ManualInputEvent(key="W", pressed=False))
        assert native.batches[2][0].payload.ki.dwFlags & KEYEVENTF_KEYUP
        await sandbox.release_all_keys()
        assert native.batches[3][0].payload.ki.wScan == 0x1D
        assert native.batches[3][0].payload.ki.dwFlags & KEYEVENTF_KEYUP
        await sandbox.release_all_keys()
        assert len(native.batches) == 4
    finally:
        await sandbox.stop()
    assert camera.released


@pytest.mark.asyncio
async def test_sendinput_partial_success_tracks_only_committed_transitions() -> None:
    native = FakeWindows()
    sandbox = WindowsLocalSandbox(_native=native, _camera_factory=FakeCamera)
    await sandbox.start()
    try:
        native.partial = 1
        with pytest.raises(OSError, match="accepted 1/2"):
            await sandbox.execute_action_slice(ActionSlice(keys=frozenset({"W", "D"})))
        await sandbox.release_all_keys()
        assert [event.payload.ki.wScan for event in native.batches[-1]] == [0x20]
        assert native.batches[-1][0].payload.ki.dwFlags & KEYEVENTF_KEYUP
    finally:
        await sandbox.stop()


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["startup", "stream", "no_frame"])
async def test_dxgi_falls_back_to_mss_without_changing_frame_contract(failure: str) -> None:
    dxgi = FakeCamera(failure)
    mss = FakeCamera()
    sandbox = WindowsLocalSandbox(
        _native=FakeWindows(), _camera_factory=lambda: dxgi, _fallback_factory=lambda: mss,
    )
    await sandbox.start()
    try:
        frame = await sandbox.capture_frame()
        assert frame.shape == (1080, 1920, 3)
        assert frame.dtype == np.uint8
        assert sandbox.capture_backend == "MSS"
        assert dxgi.released
    finally:
        await sandbox.stop()
    assert mss.released


@pytest.mark.asyncio
async def test_emergency_hotkey_latches_and_releases_before_controller_callback() -> None:
    native = FakeWindows()
    called = asyncio.Event()

    async def notify() -> None:
        assert native.batches[-1][0].payload.ki.dwFlags & KEYEVENTF_KEYUP
        called.set()

    sandbox = WindowsLocalSandbox(notify, _native=native, _camera_factory=FakeCamera)
    await sandbox.start()
    try:
        await sandbox.execute_action_slice(ActionSlice(keys=frozenset({"W"})))
        assert native.hook is not None
        callback = native.hook.callback

        def fire() -> float:
            triggered_at = perf_counter()
            callback()
            return triggered_at

        triggered_at = await asyncio.to_thread(fire)
        async with asyncio.timeout(1):
            await called.wait()
        assert 0 <= native.last_send_at - triggered_at < 0.050
        with pytest.raises(RuntimeError, match="latched"):
            await sandbox.execute_action_slice(ActionSlice(keys=frozenset({"W"})))
    finally:
        await sandbox.stop()
    assert native.hook is not None and not native.hook.started


def test_emergency_chord_only_recognizes_physical_control_f12_edge() -> None:
    chord = _EmergencyChord()
    assert not chord.feed(0xA2, 0x10, True)
    assert not chord.feed(0x7B, 0, True)
    assert not chord.feed(0x7B, 0, False)
    assert not chord.feed(0xA3, 0, True)
    assert not chord.feed(0x7B, 0x10, True)
    assert chord.feed(0x7B, 0, True)
    assert not chord.feed(0x7B, 0, True)
