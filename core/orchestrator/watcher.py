"""Detect stage completion from a fresh thought or a sampled game frame."""

import asyncio
from collections.abc import Callable
from typing import Annotated, Literal, Self

import numpy as np
import regex
from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator

from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionChunk
from core.sandbox.base import Frame

type RGBChannel = Annotated[int, Field(ge=0, le=255)]
type FrameProvider = Callable[[], Frame | None]
type ActionProvider = Callable[[], ActionChunk | None]


class RGBPresence(BaseModel):
    """Match a configurable fraction of similarly colored pixels in a screen region."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    box: tuple[int, int, int, int]
    color: tuple[RGBChannel, RGBChannel, RGBChannel]
    tolerance: RGBChannel = 16
    min_fraction: float = Field(default=0.35, gt=0, le=1)

    @field_validator("box")
    @classmethod
    def bounded_box(cls, value: tuple[int, int, int, int]) -> tuple[int, int, int, int]:
        x, y, width, height = value
        if not (0 <= x < x + width <= FRAME_WIDTH and 0 <= y < y + height <= FRAME_HEIGHT):
            raise ValueError("vision box must be a non-empty region inside the 1920×1080 frame")
        return value

    def matches(self, frame: Frame) -> bool:
        if frame.shape != (FRAME_HEIGHT, FRAME_WIDTH, 3) or frame.dtype != np.uint8:
            raise ValueError("vision check requires a 1920×1080 RGB frame")
        x, y, width, height = self.box
        region = frame[y:y + height, x:x + width].astype(np.int16)
        difference = np.abs(region - np.asarray(self.color, dtype=np.int16))
        count = np.count_nonzero(np.all(difference <= self.tolerance, axis=-1))
        return bool(count >= self.min_fraction * width * height)


class WatchCondition(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, hide_input_in_errors=True)

    thought_pattern: str | None = Field(default=None, min_length=1, max_length=512)
    vision: RGBPresence | None = None
    vision_interval_s: float = Field(default=4.0, ge=3.0, le=5.0)
    match: Literal["any", "all"] = "any"

    @field_validator("thought_pattern")
    @classmethod
    def compiled_pattern(cls, value: str | None) -> str | None:
        if value is not None:
            try:
                regex.compile(value)
            except regex.error:
                raise ValueError("thought_pattern must be a valid regular expression") from None
        return value

    @model_validator(mode="after")
    def has_signal(self) -> Self:
        if self.thought_pattern is None and self.vision is None:
            raise ValueError("Specify thought_pattern, vision, or both")
        return self


class WatchInterrupted(RuntimeError):
    """Input control was paused, stopped, or disconnected during a watch."""


class Watcher:
    def __init__(self, action_provider: ActionProvider, frame_provider: FrameProvider) -> None:
        self._action = action_provider
        self._frame = frame_provider

    async def wait(
        self,
        condition: WatchCondition,
        is_running: Callable[[], bool],
        *,
        previous_action: ActionChunk | None = None,
        previous_frame: Frame | None = None,
    ) -> None:
        clock = asyncio.get_running_loop().time
        next_vision = clock() + condition.vision_interval_s
        pattern = regex.compile(condition.thought_pattern) if condition.thought_pattern is not None else None
        thought_matched = vision_matched = False
        while is_running():
            if pattern is not None and not thought_matched:
                action = self._action()
                if action is not None and action is not previous_action and action.thought is not None:
                    previous_action = action
                    thought_matched = pattern.search(action.thought, concurrent=True, timeout=0.02) is not None

            if condition.vision is not None and not vision_matched and clock() >= next_vision:
                next_vision = clock() + condition.vision_interval_s
                frame = self._frame()
                if frame is not None and frame is not previous_frame:
                    previous_frame = frame
                    vision_matched = await asyncio.to_thread(condition.vision.matches, frame)

            if not is_running():
                break
            if condition.match == "any" and (thought_matched or vision_matched):
                return
            if condition.match == "all" and (pattern is None or thought_matched) and (
                condition.vision is None or vision_matched
            ):
                return
            await asyncio.sleep(0.04)
        raise WatchInterrupted("Control loop stopped before the phase completed")
