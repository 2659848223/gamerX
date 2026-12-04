"""Parse a complete Lumine 2 reply before any input reaches the sandbox."""

import re

from .keymap import canonical_key
from .models import SLICE_COUNT, ActionChunk, ActionSlice

ACTION_START = "<|action_start|>"
ACTION_SEP = "<|action_sep|>"
ACTION_END = "<|action_end|>"
THOUGHT_START = "<|thought_start|>"
THOUGHT_END = "<|thought_end|>"
MAX_MOUSE_DELTA = 10_000
MAX_WHEEL_DELTA = 120

_INTEGER = re.compile(r"[+-]?[0-9]+")
_MARKER = re.compile(r"<\|(?:thought_(?:start|end)|action_(?:start|sep|end))\|>")


class ActionParseError(ValueError):
    """The reply cannot be safely interpreted as a complete action."""


def parse_action(text: str) -> ActionChunk:
    """Normalize an upstream reply with one to six key fields into six ticks.

    The upstream validator permits omitted trailing key fields. Those ticks
    hold no keys. X/Y are split over all six ticks, and wheel input is split
    over the supplied ticks as in the upstream client. Each total is conserved.
    """
    if not isinstance(text, str):
        raise ActionParseError("Lumine 2 output must be text")
    prefix, action_start, action = text.strip().partition(ACTION_START)
    if not action_start or not action.endswith(ACTION_END):
        raise ActionParseError("Expected one complete Lumine 2 action block")

    thought = _parse_thought(prefix.strip())
    mouse_field, *key_fields = action.removesuffix(ACTION_END).split(ACTION_SEP)
    if not 1 <= len(key_fields) <= SLICE_COUNT:
        raise ActionParseError(f"Expected between 1 and {SLICE_COUNT} key fields")
    dx, dy, wheel = _parse_mouse(mouse_field)

    try:
        keys = [frozenset(canonical_key(key) for key in field.split()) for field in key_fields]
    except ValueError as exc:
        raise ActionParseError(str(exc)) from exc

    omitted = SLICE_COUNT - len(keys)
    wheel_parts = _split(wheel, len(keys)) + (0,) * omitted
    keys.extend([frozenset()] * omitted)
    slices = tuple(
        ActionSlice(keys=held, dx=x, dy=y, wheel=scroll)
        for held, x, y, scroll in zip(
            keys, _split(dx, SLICE_COUNT), _split(dy, SLICE_COUNT), wheel_parts, strict=True
        )
    )
    return ActionChunk(slices=slices, thought=thought)


def _parse_thought(prefix: str) -> str | None:
    if not prefix:
        return None
    if not prefix.startswith(THOUGHT_START) or not prefix.endswith(THOUGHT_END):
        raise ActionParseError("Expected an optional delimited thought before the action")
    thought = prefix.removeprefix(THOUGHT_START).removesuffix(THOUGHT_END).strip()
    if not thought or _MARKER.search(thought):
        raise ActionParseError("Expected one nonempty thought block")
    return thought


def _parse_mouse(field: str) -> tuple[int, int, int]:
    words = field.split()
    if len(words) != 3 or any(_INTEGER.fullmatch(word) is None for word in words):
        raise ActionParseError("Mouse field must contain exactly three ASCII integers: dx dy wheel")
    try:
        dx, dy, wheel = (int(word) for word in words)
    except ValueError as exc:
        raise ActionParseError("Invalid mouse integer") from exc
    if abs(dx) > MAX_MOUSE_DELTA or abs(dy) > MAX_MOUSE_DELTA or abs(wheel) > MAX_WHEEL_DELTA:
        raise ActionParseError("Mouse input exceeds the Lumine 2 protocol limits")
    return dx, dy, wheel


def _split(total: int, count: int) -> tuple[int, ...]:
    magnitude, remainder = divmod(abs(total), count)
    sign = -1 if total < 0 else 1
    return tuple(sign * (magnitude + (index < remainder)) for index in range(count))
