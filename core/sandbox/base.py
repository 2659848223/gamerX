"""Platform-neutral contract for capture and keyboard/mouse injection."""

from abc import ABC, abstractmethod
from asyncio import CancelledError, current_task, get_running_loop, sleep
from typing import Self

import numpy as np
from numpy.typing import NDArray
from pydantic import BaseModel, ConfigDict, model_validator

from core.protocol import LUMINE_KEYS, SLICE_SECONDS, STEP_SECONDS, ActionChunk, ActionSlice

type Frame = NDArray[np.uint8]


class PreflightCheck(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True, extra="forbid")

    name: str
    passed: bool
    detail: str = ""


class PreflightReport(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True, extra="forbid")

    checks: tuple[PreflightCheck, ...]

    @property
    def ready(self) -> bool:
        return all(check.passed for check in self.checks)


class ManualInputEvent(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True, extra="forbid")

    key: str | None = None
    pressed: bool | None = None
    dx: int = 0
    dy: int = 0
    wheel: int = 0

    @model_validator(mode="after")
    def validate_key_transition(self) -> Self:
        if (self.key is None) != (self.pressed is None):
            raise ValueError("key and pressed must be supplied together")
        if self.key is not None and self.key not in LUMINE_KEYS:
            raise ValueError("key must be a canonical Lumine key")
        return self


class GameSandbox(ABC):
    """Capture RGB uint8 1920×1080 frames and inject relative input.

    Input methods must yield promptly during I/O. A cancelled injection must
    never commit input after cancellation, and release must run independently
    of any capture or injection I/O. Release and stop must be idempotent.
    """

    @abstractmethod
    async def start(self) -> None:
        """Prepare the sandbox for frame capture and input injection."""

    @abstractmethod
    async def stop(self) -> None:
        """Release resources and input state, including after a partial start."""

    @abstractmethod
    async def preflight_check(self) -> PreflightReport:
        """Report whether the sandbox can be started."""

    @abstractmethod
    async def capture_frame(self) -> Frame:
        """Return a stable RGB frame of shape (1080, 1920, 3)."""

    async def execute_action_chunk(self, chunk: ActionChunk) -> None:
        """Apply each slice on an absolute deadline and hold the last slice."""
        loop = get_running_loop()
        task = current_task()
        started_at = loop.time()
        for index, action in enumerate(chunk.slices):
            if index:
                deadline = started_at + index * SLICE_SECONDS
                await sleep(max(0.0, deadline - loop.time()))
                if loop.time() >= deadline + SLICE_SECONDS:
                    raise TimeoutError("action slice missed its input window")
            await self.execute_action_slice(action)
            if task is not None and task.cancelling():
                raise CancelledError
        await sleep(max(0.0, started_at + STEP_SECONDS - loop.time()))

    @abstractmethod
    async def execute_action_slice(self, action: ActionSlice) -> None:
        """Apply the target held keys, relative motion, and wheel delta."""

    @abstractmethod
    async def release_all_keys(self) -> None:
        """Immediately release all pressed keys and mouse buttons."""

    @abstractmethod
    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        """Apply one manual key transition or relative mouse event."""
