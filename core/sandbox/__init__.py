"""Interfaces and test implementation for the game sandbox."""

from core.sandbox.base import (
    Frame,
    GameSandbox,
    ManualInputEvent,
    PreflightCheck,
    PreflightReport,
)
from core.sandbox.mock import InputEventKind, MockInputEvent, MockSandbox

__all__ = [
    "Frame",
    "GameSandbox",
    "InputEventKind",
    "ManualInputEvent",
    "MockInputEvent",
    "MockSandbox",
    "PreflightCheck",
    "PreflightReport",
]
