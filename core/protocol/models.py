"""Validated action data and timing shared by the adapter and sandboxes."""

from pydantic import BaseModel, ConfigDict, Field, field_validator

from .keymap import LUMINE_KEYS

FRAME_WIDTH = 1920
FRAME_HEIGHT = 1080
OBSERVATION_HZ = 5
ACTION_HZ = 30
SLICE_COUNT = ACTION_HZ // OBSERVATION_HZ
SLICE_SECONDS = 1 / ACTION_HZ
STEP_SECONDS = 1 / OBSERVATION_HZ


class ActionSlice(BaseModel):
    """Keys held during one tick and the signed relative mouse input on that tick."""

    model_config = ConfigDict(frozen=True, strict=True, extra="forbid")

    keys: frozenset[str] = frozenset()
    dx: int = 0
    dy: int = 0
    wheel: int = 0

    @field_validator("keys")
    @classmethod
    def require_canonical_keys(cls, keys: frozenset[str]) -> frozenset[str]:
        unknown = keys - LUMINE_KEYS
        if unknown:
            raise ValueError(f"Unknown canonical Lumine 2 keys: {sorted(unknown)}")
        return keys


class ActionChunk(BaseModel):
    """Exactly six consecutive ticks of input for one inference response."""

    model_config = ConfigDict(frozen=True, strict=True, extra="forbid")

    slices: tuple[ActionSlice, ...] = Field(min_length=SLICE_COUNT, max_length=SLICE_COUNT)
    thought: str | None = None
