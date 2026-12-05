"""A Gamescope PipeWire capture and a dedicated host uinput connection."""

import asyncio
import json
import os
import sys
from pathlib import Path
from time import monotonic, monotonic_ns

import numpy as np
from pydantic import BaseModel, ConfigDict, Field

from core.protocol import EVDEV_CODE_BY_KEY, FRAME_HEIGHT, FRAME_WIDTH, ActionSlice

from .base import Frame, GameSandbox, ManualInputEvent, PreflightCheck, PreflightReport

_FRAME_BYTES = FRAME_WIDTH * FRAME_HEIGHT * 3


class ContainerConfig(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    input_socket: Path = Path("/run/lumine-input/uinput.sock")
    pipewire_runtime_dir: Path = Path("/run/lumine-media")
    pipewire_target: str = "gamescope"
    audio_target: str | None = None
    rtsp_url: str | None = None
    capture_timeout_s: float = Field(default=8.0, gt=0, allow_inf_nan=False)


def input_update(keys: frozenset[str], dx: int, dy: int, wheel: int) -> bytes:
    return _message(
        op="state", keys=sorted(EVDEV_CODE_BY_KEY[key] for key in keys),
        dx=dx, dy=dy, wheel=wheel, deadline_ns=monotonic_ns() + 25_000_000,
    )


def _message(**fields: object) -> bytes:
    return (json.dumps(fields, separators=(",", ":")) + "\n").encode()


def gstreamer_command(config: ContainerConfig) -> list[str]:
    command = [
        "gst-launch-1.0", "-q", "pipewiresrc", f"target-object={config.pipewire_target}", "!",
        f"video/x-raw,width={FRAME_WIDTH},height={FRAME_HEIGHT}", "!", "tee", "name=frames",
        "frames.", "!", "queue", "max-size-buffers=2", "leaky=downstream", "!", "videorate",
        "drop-only=true", "!", "video/x-raw,framerate=5/1", "!", "videoconvert", "!",
        "video/x-raw,format=RGB", "!", "fdsink", "fd=1", "sync=false",
    ]
    if config.rtsp_url:
        command += [
            "rtspclientsink", "name=publisher", f"location={config.rtsp_url}", "protocols=tcp",
            "frames.", "!", "queue", "max-size-buffers=3", "leaky=downstream", "!",
            "videoconvert", "!", "video/x-raw,format=NV12", "!", "nvh264enc", "zerolatency=true",
            "bframes=0", "gop-size=60", "bitrate=6000", "!", "video/x-h264,profile=constrained-baseline",
            "!", "h264parse", "config-interval=-1", "!", "publisher.sink_0",
        ]
        if config.audio_target:
            command += [
                "pulsesrc", f"device={config.audio_target}", "!", "queue", "!", "audioconvert",
                "!", "audioresample", "!", "opusenc", "!", "publisher.sink_1",
            ]
    return command


class ContainerSandbox(GameSandbox):
    def __init__(self, config: ContainerConfig | None = None) -> None:
        self.config = config or ContainerConfig()
        self._media_lock = asyncio.Lock()
        self._process: asyncio.subprocess.Process | None = None
        self._frames: asyncio.Task[None] | None = None
        self._logs: asyncio.Task[None] | None = None
        self._latest: Frame | None = None
        self._frame_time = 0.0
        self._new_frame = asyncio.Event()
        self._current_error: str | None = None
        self._reader: asyncio.StreamReader | None = None
        self._writer: asyncio.StreamWriter | None = None
        self._held: frozenset[str] = frozenset()
        self._running = False
        self._preview = False

    async def preflight_check(self) -> PreflightReport:
        if sys.platform != "linux":
            return PreflightReport(checks=(PreflightCheck(name="linux", passed=False),))
        ready = (self.config.pipewire_runtime_dir / "pipewire-0").is_socket()
        try:
            async with asyncio.timeout(0.25):
                await self._request(_message(op="ping"))
            input_ready = True
        except (OSError, RuntimeError, TimeoutError):
            input_ready = False
        finally:
            if not self._running:
                self._disconnect_input()
        return PreflightReport(checks=(
            PreflightCheck(name="pipewire", passed=ready, detail=str(self.config.pipewire_runtime_dir)),
            PreflightCheck(name="uinput", passed=input_ready, detail=str(self.config.input_socket)),
        ))

    async def start(self) -> None:
        await self._start_media()
        self._running = True

    async def stop(self) -> None:
        self._running = False
        try:
            await self.release_all_keys()
        finally:
            self._disconnect_input()
            if not self._preview:
                await self._stop_media()

    async def start_media(self) -> None:
        await self._start_media()
        self._preview = True

    async def stop_media(self) -> None:
        self._preview = False
        if not self._running:
            await self._stop_media()

    async def _start_media(self) -> None:
        async with self._media_lock:
            if self._process is not None and self._process.returncode is None and self._latest is not None:
                return
            await self._clear_media()
            self._current_error = None
            self._process = await asyncio.create_subprocess_exec(
                *gstreamer_command(self.config), stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.PIPE,
                env={**os.environ, "PIPEWIRE_RUNTIME_DIR": str(self.config.pipewire_runtime_dir)},
            )
            assert self._process.stdout is not None and self._process.stderr is not None
            self._frames = asyncio.create_task(self._read_frames(self._process.stdout))
            self._logs = asyncio.create_task(self._read_logs(self._process.stderr))
            try:
                async with asyncio.timeout(self.config.capture_timeout_s):
                    await self._new_frame.wait()
                await self.capture_frame()
            except BaseException:
                await self._clear_media()
                raise

    async def _stop_media(self) -> None:
        async with self._media_lock:
            await self._clear_media()

    async def _clear_media(self) -> None:
        if self._process is not None:
            if self._process.returncode is None:
                try:
                    self._process.terminate()
                except ProcessLookupError:
                    await self._process.wait()
                try:
                    async with asyncio.timeout(2):
                        await self._process.wait()
                except TimeoutError:
                    self._process.kill()
                    await self._process.wait()
            self._process = None
        tasks = [task for task in (self._frames, self._logs) if task is not None]
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        self._frames = self._logs = None
        self._latest = None
        self._new_frame.clear()

    async def _read_frames(self, stream: asyncio.StreamReader) -> None:
        try:
            while True:
                data = await stream.readexactly(_FRAME_BYTES)
                self._latest = np.frombuffer(data, dtype=np.uint8).reshape(FRAME_HEIGHT, FRAME_WIDTH, 3)
                self._frame_time = monotonic()
                self._new_frame.set()
        except asyncio.IncompleteReadError:
            self._latest = None
            self._new_frame.set()

    async def _read_logs(self, stream: asyncio.StreamReader) -> None:
        while line := await stream.readline():
            self._current_error = line.decode(errors="replace").strip()[:240]

    async def capture_frame(self) -> Frame:
        if self._latest is None:
            raise RuntimeError(self._current_error or "Gamescope frame stream is unavailable")
        if monotonic() - self._frame_time > self.config.capture_timeout_s:
            raise RuntimeError("Gamescope frame stream stopped updating")
        return self._latest

    async def execute_action_slice(self, action: ActionSlice) -> None:
        if not self._running:
            raise RuntimeError("Container input session is inactive")
        await self._request(input_update(action.keys, action.dx, action.dy, action.wheel))
        self._held = action.keys

    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        held = self._held
        if event.key is not None:
            held = (held | {event.key}) if event.pressed else (held - {event.key})
        await self.execute_action_slice(ActionSlice(keys=held, dx=event.dx, dy=event.dy, wheel=event.wheel))

    async def release_all_keys(self) -> None:
        self._held = frozenset()
        if self._writer is not None:
            await self._request(_message(op="release"))

    async def _request(self, data: bytes) -> None:
        if sys.platform == "win32":
            raise RuntimeError("The uinput daemon connection requires Linux")
        try:
            async with asyncio.timeout(0.035):
                if self._writer is None or self._reader is None:
                    self._reader, self._writer = await asyncio.open_unix_connection(self.config.input_socket)
                self._writer.write(data)
                await self._writer.drain()
                if await self._reader.readline() != b"ok\n":
                    raise RuntimeError("The host uinput daemon rejected or lost the input transaction")
        except BaseException:
            # EOF releases the daemon lease even when the action was sent but its reply was lost.
            self._disconnect_input()
            raise

    def _disconnect_input(self) -> None:
        if self._writer is not None:
            self._writer.close()
        self._writer = self._reader = None
