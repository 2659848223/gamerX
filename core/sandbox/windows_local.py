"""DXGI observations and relative Win32 input for the Windows game desktop."""

from __future__ import annotations

import asyncio
import logging
import sys
import time
from collections.abc import Awaitable, Callable
from concurrent.futures import ThreadPoolExecutor
from contextlib import suppress
from dataclasses import dataclass
from importlib import import_module
from importlib.util import find_spec
from typing import Protocol, cast

import numpy as np

from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionSlice
from core.protocol.keymap import WINDOWS_INPUT_BY_KEY, WindowsMouseButton, WindowsScanCode
from core.sandbox._win32 import (
    KEYEVENTF_EXTENDEDKEY,
    KEYEVENTF_KEYUP,
    KEYEVENTF_SCANCODE,
    MOUSEEVENTF_LEFTDOWN,
    MOUSEEVENTF_LEFTUP,
    MOUSEEVENTF_MIDDLEDOWN,
    MOUSEEVENTF_MIDDLEUP,
    MOUSEEVENTF_MOVE,
    MOUSEEVENTF_MOVE_NOCOALESCE,
    MOUSEEVENTF_RIGHTDOWN,
    MOUSEEVENTF_RIGHTUP,
    MOUSEEVENTF_WHEEL,
    Input,
    Win32Input,
)
from core.sandbox.base import Frame, GameSandbox, ManualInputEvent, PreflightCheck, PreflightReport

_logger = logging.getLogger(__name__)
_MODIFIERS = frozenset({"Shift", "Ctrl", "Alt", "RShift", "RCtrl", "RAlt"})
_BUTTON_FLAGS = {
    WindowsMouseButton.LEFT: (MOUSEEVENTF_LEFTUP, MOUSEEVENTF_LEFTDOWN),
    WindowsMouseButton.RIGHT: (MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_RIGHTDOWN),
    WindowsMouseButton.MIDDLE: (MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_MIDDLEDOWN),
}


class _Hook(Protocol):
    def start(self) -> None: ...
    def stop(self) -> None: ...


class _NativeInput(Protocol):
    def display(self) -> tuple[int, int, int]: ...
    def pointer_acceleration(self) -> bool: ...
    def send_input(self, events: list[Input]) -> tuple[int, int]: ...
    def emergency_hook(self, callback: Callable[[], None]) -> _Hook: ...


class _Camera(Protocol):
    @property
    def is_capturing(self) -> bool: ...

    def start(self, *, target_fps: int, video_mode: bool) -> None: ...
    def grab(self, *, copy: bool) -> Frame | None: ...
    def release(self) -> None: ...


class _MSSCamera:
    def __init__(self) -> None:
        self._capture = import_module("mss").MSS()
        self.is_capturing = False
        self._monitor: object | None = None

    def start(self, *, target_fps: int, video_mode: bool) -> None:
        self._monitor = self._capture.primary_monitor
        self.is_capturing = True

    def grab(self, *, copy: bool) -> Frame:
        if self._monitor is None:
            raise RuntimeError("MSS capture is not running")
        shot = self._capture.grab(self._monitor)
        bgra = np.frombuffer(shot.bgra, dtype=np.uint8).reshape(shot.height, shot.width, 4)
        return bgra[:, :, 2::-1].copy()

    def release(self) -> None:
        self.is_capturing = False
        self._capture.close()


class _CaptureStream:
    """Keep capture lifetimes on one worker, independently of Win32 input."""

    def __init__(self, factories: list[tuple[str, Callable[[], _Camera]]]) -> None:
        self._factories = iter(factories)
        self._worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix="Windows capture")
        self._camera: _Camera | None = None
        self._errors: list[Exception] = []
        self._no_frame_since: float | None = None
        self.backend_name: str | None = None

    async def open(self) -> None:
        await asyncio.get_running_loop().run_in_executor(self._worker, self._start_next)

    def _start_next(self) -> None:
        for name, factory in self._factories:
            try:
                self._camera = factory()
                self._camera.start(target_fps=60, video_mode=True)
            except Exception as error:
                self._record_failure(name, error)
                continue
            self.backend_name = name
            self._no_frame_since = None
            return
        if self._errors:
            raise ExceptionGroup("Windows capture backends unavailable", self._errors)
        raise RuntimeError("no Windows capture backend is installed")

    def _record_failure(self, name: str, error: Exception) -> None:
        error.add_note(f"Windows capture backend: {name}")
        self._errors.append(error)
        _logger.warning("%s capture failed: %s", name, error)
        try:
            self._close()
        except Exception as cleanup_error:
            self._errors.append(cleanup_error)
        self.backend_name = None

    async def capture(self) -> Frame:
        async with asyncio.timeout(0.75):
            loop = asyncio.get_running_loop()
            while True:
                frame = await loop.run_in_executor(self._worker, self._grab)
                if frame is not None:
                    return frame
                await asyncio.sleep(0.01)

    def _grab(self) -> Frame | None:
        while self._camera is not None and self.backend_name is not None:
            try:
                if not self._camera.is_capturing:
                    raise RuntimeError("capture stream stopped")
                frame = self._camera.grab(copy=True)
                if frame is not None:
                    if frame.shape != (FRAME_HEIGHT, FRAME_WIDTH, 3) or frame.dtype != np.uint8:
                        raise RuntimeError(f"unexpected frame shape or dtype: {frame.shape}")
                    self._no_frame_since = None
                    return frame
                now = time.monotonic()
                if self._no_frame_since is None:
                    self._no_frame_since = now
                elif now - self._no_frame_since > 0.25:
                    raise TimeoutError("capture stream produced no frame in 250 ms")
                return None
            except Exception as error:
                self._record_failure(self.backend_name, error)
                self._start_next()
        raise RuntimeError("Windows capture is not running")

    async def close(self) -> None:
        try:
            await asyncio.get_running_loop().run_in_executor(self._worker, self._close)
        finally:
            self._worker.shutdown(wait=False)

    def _close(self) -> None:
        camera, self._camera = self._camera, None
        if camera is not None:
            camera.release()


@dataclass(frozen=True, slots=True)
class _Transition:
    key: str
    pressed: bool

    def as_input(self) -> Input:
        binding = WINDOWS_INPUT_BY_KEY[self.key]
        if isinstance(binding, WindowsScanCode):
            flags = KEYEVENTF_SCANCODE
            if binding.extended:
                flags |= KEYEVENTF_EXTENDEDKEY
            if not self.pressed:
                flags |= KEYEVENTF_KEYUP
            return Input.keyboard(binding.code, flags)
        return Input.mouse(_BUTTON_FLAGS[binding][self.pressed])


class WindowsLocalSandbox(GameSandbox):
    """Capture the Windows primary monitor and inject into the foreground desktop."""

    def __init__(
        self,
        on_emergency_stop: Callable[[], Awaitable[None]] | None = None,
        *,
        device_index: int = 0,
        _native: _NativeInput | None = None,
        _camera_factory: Callable[[], _Camera] | None = None,
        _fallback_factory: Callable[[], _Camera] | None = None,
    ) -> None:
        self.device_index = device_index
        self._on_emergency_stop = on_emergency_stop
        self._native = _native
        self._camera_factory = _camera_factory
        self._fallback_factory = _fallback_factory
        self._lifecycle = asyncio.Lock()
        self._held: set[str] = set()
        self._stream: _CaptureStream | None = None
        self._hook: _Hook | None = None
        self._running = False
        self._emergency = False
        self._generation: object | None = None
        self._emergency_task: asyncio.Task[None] | None = None

    @property
    def capture_backend(self) -> str | None:
        return None if self._stream is None else self._stream.backend_name

    def bind_emergency_stop(self, callback: Callable[[], Awaitable[None]]) -> None:
        self._on_emergency_stop = callback

    def _win32(self) -> _NativeInput:
        if self._native is None:
            self._native = Win32Input()
        return self._native

    async def preflight_check(self) -> PreflightReport:
        if self._native is None and sys.platform != "win32":
            return PreflightReport(
                checks=(PreflightCheck(name="windows", passed=False, detail="Windows is required"),)
            )
        try:
            native = self._win32()
        except OSError as error:
            return PreflightReport(
                checks=(PreflightCheck(name="windows", passed=False, detail=str(error)),)
            )
        checks: list[PreflightCheck] = []
        try:
            width, height, dpi = native.display()
            checks.extend((
                PreflightCheck(
                    name="resolution",
                    passed=(width, height) == (FRAME_WIDTH, FRAME_HEIGHT),
                    detail=f"{width}x{height} primary monitor (expected 1920x1080)",
                ),
                PreflightCheck(name="dpi", passed=dpi == 96, detail=f"{dpi} DPI (expected 96)"),
            ))
        except OSError as error:
            checks.append(PreflightCheck(name="display", passed=False, detail=str(error)))
        try:
            acceleration = native.pointer_acceleration()
            checks.append(
                PreflightCheck(
                    name="pointer_precision",
                    passed=not acceleration,
                    detail="Enhanced pointer precision is on" if acceleration else "Off",
                )
            )
        except OSError as error:
            checks.append(PreflightCheck(name="pointer_precision", passed=False, detail=str(error)))
        available = ", ".join(name for name, _ in self._capture_factories())
        checks.append(
            PreflightCheck(
                name="capture",
                passed=bool(available),
                detail=available or "Install the Windows capture extra",
            )
        )
        return PreflightReport(checks=tuple(checks))

    def _capture_factories(self) -> list[tuple[str, Callable[[], _Camera]]]:
        factories: list[tuple[str, Callable[[], _Camera]]] = []
        if self._camera_factory is not None:
            factories.append(("DXGI", self._camera_factory))
        elif find_spec("dxcam") is not None:
            factories.append(("DXGI", self._make_dxcam))
        if self._fallback_factory is not None:
            factories.append(("MSS", self._fallback_factory))
        elif self._camera_factory is None and find_spec("mss") is not None:
            factories.append(("MSS", _MSSCamera))
        return factories

    def _make_dxcam(self) -> _Camera:
        dxcam = import_module("dxcam")
        return cast(
            _Camera,
            dxcam.create(
                device_idx=self.device_index,
                output_idx=None,
                output_color="RGB",
                max_buffer_len=4,
                backend="dxgi",
                processor_backend="numpy",
            ),
        )

    async def start(self) -> None:
        async with self._lifecycle:
            if self._running:
                return
            preflight = await self.preflight_check()
            if not preflight.ready:
                issues = ", ".join(check.detail for check in preflight.checks if not check.passed)
                raise RuntimeError(f"Windows sandbox preflight failed: {issues}")
            self._emergency = False
            generation = object()
            self._generation = generation
            loop = asyncio.get_running_loop()

            def notify_hotkey() -> None:
                with suppress(RuntimeError):
                    loop.call_soon_threadsafe(self._dispatch_emergency, generation)

            self._hook = self._win32().emergency_hook(notify_hotkey)
            self._stream = _CaptureStream(self._capture_factories())
            try:
                await asyncio.to_thread(self._hook.start)
                await self._stream.open()
                if self._emergency:
                    raise RuntimeError("Ctrl+F12 pressed during Windows sandbox startup")
                self._running = True
            except BaseException:
                try:
                    await self._close()
                except Exception:
                    _logger.exception("Windows sandbox startup rollback failed")
                raise

    async def stop(self) -> None:
        async with self._lifecycle:
            await self._close()

    async def _close(self) -> None:
        self._running = False
        self._generation = None
        hook, self._hook = self._hook, None
        stream, self._stream = self._stream, None
        try:
            await self.release_all_keys()
        finally:
            operations: list[Awaitable[None]] = []
            if hook is not None:
                operations.append(asyncio.to_thread(hook.stop))
            if stream is not None:
                operations.append(stream.close())
            errors = [
                outcome for outcome in await asyncio.gather(*operations, return_exceptions=True)
                if isinstance(outcome, BaseException)
            ]
            if errors:
                raise BaseExceptionGroup("Windows sandbox cleanup failed", errors)

    def _dispatch_emergency(self, generation: object) -> None:
        if self._generation is not generation or self._emergency:
            return
        self._emergency = True
        self._emergency_task = asyncio.create_task(self._finish_emergency(), name="windows-estop")

    async def _finish_emergency(self) -> None:
        try:
            await self.release_all_keys()
        except Exception:
            _logger.exception("Ctrl+F12 first release attempt failed")
        if self._on_emergency_stop is not None:
            try:
                await self._on_emergency_stop()
            except Exception:
                _logger.exception("Ctrl+F12 control loop notification failed")

    def _require_running(self) -> None:
        if self._emergency:
            raise RuntimeError("Windows emergency stop is latched")
        if not self._running:
            raise RuntimeError("Windows sandbox is not running")

    async def capture_frame(self) -> Frame:
        self._require_running()
        stream = self._stream
        if stream is None:
            raise RuntimeError("Windows capture is unavailable")
        return await stream.capture()

    async def execute_action_slice(self, action: ActionSlice) -> None:
        self._require_running()
        self._apply(action.keys, action.dx, action.dy, action.wheel)

    async def release_all_keys(self) -> None:
        self._apply(frozenset(), 0, 0, 0)

    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        self._require_running()
        keys = frozenset(self._held)
        if event.key is not None:
            keys = keys | {event.key} if event.pressed else keys - {event.key}
        self._apply(keys, event.dx, event.dy, event.wheel)

    def _apply(self, keys: frozenset[str], dx: int, dy: int, wheel: int) -> None:
        releases = sorted(self._held - keys, key=lambda key: (key in _MODIFIERS, key))
        presses = sorted(keys - self._held, key=lambda key: (key not in _MODIFIERS, key))
        changes = [_Transition(key, False) for key in releases]
        changes.extend(_Transition(key, True) for key in presses)
        batch = [change.as_input() for change in changes]
        if not all(-(1 << 31) <= delta < (1 << 31) for delta in (dx, dy, wheel)):
            raise ValueError("Windows mouse input exceeds the signed 32-bit range")
        if dx or dy:
            batch.append(Input.mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_MOVE_NOCOALESCE, dx, dy))
        if wheel:
            batch.append(Input.mouse(MOUSEEVENTF_WHEEL, data=wheel))
        if not batch:
            return

        # All writes are synchronous on the controller's loop, so cancellation
        # or release cannot interleave with the syscall and its bookkeeping.
        count, error = self._win32().send_input(batch)
        for change in changes[:count]:
            if change.pressed:
                self._held.add(change.key)
            else:
                self._held.discard(change.key)
        if count != len(batch):
            raise OSError(error, f"SendInput accepted {count}/{len(batch)} events")
