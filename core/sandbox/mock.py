"""In-memory frame source and input sink for CPU-only testing."""

import asyncio
from enum import StrEnum

import numpy as np
from pydantic import BaseModel, ConfigDict

from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionSlice
from core.sandbox.base import (
    Frame,
    GameSandbox,
    ManualInputEvent,
    PreflightCheck,
    PreflightReport,
)


class InputEventKind(StrEnum):
    SLICE = "slice"
    MANUAL = "manual"
    RELEASE = "release"


class MockInputEvent(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True)

    kind: InputEventKind
    timestamp: float
    keys: frozenset[str]
    pressed: frozenset[str]
    released: frozenset[str]
    dx: int = 0
    dy: int = 0
    wheel: int = 0


class MockSandbox(GameSandbox):
    def __init__(self) -> None:
        self.started = False
        self.capture_count = 0
        self._held_keys: frozenset[str] = frozenset()
        self._events: list[MockInputEvent] = []

    @property
    def held_keys(self) -> frozenset[str]:
        return self._held_keys

    @property
    def events(self) -> tuple[MockInputEvent, ...]:
        return tuple(self._events)

    async def start(self) -> None:
        self.started = True

    async def stop(self) -> None:
        if self._held_keys:
            await self.release_all_keys()
        self.started = False

    async def preflight_check(self) -> PreflightReport:
        return PreflightReport(checks=(PreflightCheck(name="mock", passed=True),))

    async def capture_frame(self) -> Frame:
        self._require_started()
        self.capture_count += 1
        frame = np.zeros((FRAME_HEIGHT, FRAME_WIDTH, 3), dtype=np.uint8)
        left = (self.capture_count * 64) % (FRAME_WIDTH - 128)
        frame[64:192, left : left + 128] = (255, 125, 40)
        return frame

    async def execute_action_slice(self, action: ActionSlice) -> None:
        self._require_started()
        self._record(InputEventKind.SLICE, action.keys, action.dx, action.dy, action.wheel)

    async def release_all_keys(self) -> None:
        self._record(InputEventKind.RELEASE, frozenset())

    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        self._require_started()
        keys = self._held_keys
        if event.key is not None:
            if event.pressed:
                keys = keys | {event.key}
            else:
                keys = keys - {event.key}
        self._record(InputEventKind.MANUAL, keys, event.dx, event.dy, event.wheel)

    def _require_started(self) -> None:
        if not self.started:
            raise RuntimeError("the mock sandbox has not started")

    def _record(
        self,
        kind: InputEventKind,
        keys: frozenset[str],
        dx: int = 0,
        dy: int = 0,
        wheel: int = 0,
    ) -> None:
        self._events.append(
            MockInputEvent(
                kind=kind,
                timestamp=asyncio.get_running_loop().time(),
                keys=keys,
                pressed=keys - self._held_keys,
                released=self._held_keys - keys,
                dx=dx,
                dy=dy,
                wheel=wheel,
            )
        )
        self._held_keys = keys
