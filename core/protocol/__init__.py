"""Lumine 2 action protocol and platform input identifiers."""

from .action_parser import ActionParseError, parse_action
from .keymap import (
    EVDEV_CODE_BY_KEY,
    KEY_BY_EVDEV_CODE,
    KEY_BY_WINDOWS_INPUT,
    LUMINE_KEYS,
    WINDOWS_INPUT_BY_KEY,
    WindowsInput,
    WindowsMouseButton,
    WindowsScanCode,
    canonical_key,
)
from .models import (
    ACTION_HZ,
    FRAME_HEIGHT,
    FRAME_WIDTH,
    OBSERVATION_HZ,
    SLICE_COUNT,
    SLICE_SECONDS,
    STEP_SECONDS,
    ActionChunk,
    ActionSlice,
)

__all__ = [
    "ACTION_HZ",
    "EVDEV_CODE_BY_KEY",
    "FRAME_HEIGHT",
    "FRAME_WIDTH",
    "KEY_BY_EVDEV_CODE",
    "KEY_BY_WINDOWS_INPUT",
    "LUMINE_KEYS",
    "OBSERVATION_HZ",
    "SLICE_COUNT",
    "SLICE_SECONDS",
    "STEP_SECONDS",
    "WINDOWS_INPUT_BY_KEY",
    "ActionChunk",
    "ActionParseError",
    "ActionSlice",
    "WindowsInput",
    "WindowsMouseButton",
    "WindowsScanCode",
    "canonical_key",
    "parse_action",
]
