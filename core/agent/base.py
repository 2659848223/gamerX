from __future__ import annotations

from typing import Literal, Protocol

import numpy as np
from numpy.typing import NDArray
from pydantic import BaseModel, ConfigDict

from core.protocol import ActionChunk


class HealthReport(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True)

    status: Literal["ok"]
    rtt_ms: float = 0.0
    busy: bool | None = None
    engine: str | None = None
    reasoning_rounds: int | None = None
    action_frames: int | None = None
    director_inject_supported: bool = False


class AgentAdapter(Protocol):
    """A single stateful game session."""

    async def health(self) -> HealthReport: ...

    async def reset(self) -> None: ...

    async def infer(self, system_prompt: str, frame: NDArray[np.uint8]) -> ActionChunk:
        """Infer actions from one RGB capture of the current game frame."""
        ...
