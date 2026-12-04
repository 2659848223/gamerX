"""Physical input maps for the 85 canonical Lumine 2 keys."""

from collections.abc import Mapping
from dataclasses import dataclass
from enum import Enum
from types import MappingProxyType


@dataclass(frozen=True, slots=True)
class WindowsScanCode:
    """Set 1 make code with the E0 prefix represented as an extended flag."""

    code: int
    extended: bool = False


class WindowsMouseButton(Enum):
    LEFT = "left"
    RIGHT = "right"
    MIDDLE = "middle"


type WindowsInput = WindowsScanCode | WindowsMouseButton

# Windows uses Set 1 make codes. The evdev names resolve through evdev.ecodes
# on Linux, so the shared protocol can also be imported on Windows.
_KEY_BINDINGS: tuple[tuple[str, WindowsInput, str], ...] = (
    ("LB", WindowsMouseButton.LEFT, "BTN_LEFT"),
    ("RB", WindowsMouseButton.RIGHT, "BTN_RIGHT"),
    ("MB", WindowsMouseButton.MIDDLE, "BTN_MIDDLE"),
    ("A", WindowsScanCode(0x1E), "KEY_A"),
    ("B", WindowsScanCode(0x30), "KEY_B"),
    ("C", WindowsScanCode(0x2E), "KEY_C"),
    ("D", WindowsScanCode(0x20), "KEY_D"),
    ("E", WindowsScanCode(0x12), "KEY_E"),
    ("F", WindowsScanCode(0x21), "KEY_F"),
    ("G", WindowsScanCode(0x22), "KEY_G"),
    ("H", WindowsScanCode(0x23), "KEY_H"),
    ("I", WindowsScanCode(0x17), "KEY_I"),
    ("J", WindowsScanCode(0x24), "KEY_J"),
    ("K", WindowsScanCode(0x25), "KEY_K"),
    ("L", WindowsScanCode(0x26), "KEY_L"),
    ("M", WindowsScanCode(0x32), "KEY_M"),
    ("N", WindowsScanCode(0x31), "KEY_N"),
    ("O", WindowsScanCode(0x18), "KEY_O"),
    ("P", WindowsScanCode(0x19), "KEY_P"),
    ("Q", WindowsScanCode(0x10), "KEY_Q"),
    ("R", WindowsScanCode(0x13), "KEY_R"),
    ("S", WindowsScanCode(0x1F), "KEY_S"),
    ("T", WindowsScanCode(0x14), "KEY_T"),
    ("U", WindowsScanCode(0x16), "KEY_U"),
    ("V", WindowsScanCode(0x2F), "KEY_V"),
    ("W", WindowsScanCode(0x11), "KEY_W"),
    ("X", WindowsScanCode(0x2D), "KEY_X"),
    ("Y", WindowsScanCode(0x15), "KEY_Y"),
    ("Z", WindowsScanCode(0x2C), "KEY_Z"),
    ("Zero", WindowsScanCode(0x0B), "KEY_0"),
    ("One", WindowsScanCode(0x02), "KEY_1"),
    ("Two", WindowsScanCode(0x03), "KEY_2"),
    ("Three", WindowsScanCode(0x04), "KEY_3"),
    ("Four", WindowsScanCode(0x05), "KEY_4"),
    ("Five", WindowsScanCode(0x06), "KEY_5"),
    ("Six", WindowsScanCode(0x07), "KEY_6"),
    ("Seven", WindowsScanCode(0x08), "KEY_7"),
    ("Eight", WindowsScanCode(0x09), "KEY_8"),
    ("Nine", WindowsScanCode(0x0A), "KEY_9"),
    ("F1", WindowsScanCode(0x3B), "KEY_F1"),
    ("F2", WindowsScanCode(0x3C), "KEY_F2"),
    ("F3", WindowsScanCode(0x3D), "KEY_F3"),
    ("F4", WindowsScanCode(0x3E), "KEY_F4"),
    ("F5", WindowsScanCode(0x3F), "KEY_F5"),
    ("F6", WindowsScanCode(0x40), "KEY_F6"),
    ("F7", WindowsScanCode(0x41), "KEY_F7"),
    ("F8", WindowsScanCode(0x42), "KEY_F8"),
    ("F9", WindowsScanCode(0x43), "KEY_F9"),
    ("F10", WindowsScanCode(0x44), "KEY_F10"),
    ("F11", WindowsScanCode(0x57), "KEY_F11"),
    ("F12", WindowsScanCode(0x58), "KEY_F12"),
    ("Esc", WindowsScanCode(0x01), "KEY_ESC"),
    ("Tab", WindowsScanCode(0x0F), "KEY_TAB"),
    ("Caps", WindowsScanCode(0x3A), "KEY_CAPSLOCK"),
    ("Shift", WindowsScanCode(0x2A), "KEY_LEFTSHIFT"),
    ("Ctrl", WindowsScanCode(0x1D), "KEY_LEFTCTRL"),
    ("Alt", WindowsScanCode(0x38), "KEY_LEFTALT"),
    ("RShift", WindowsScanCode(0x36), "KEY_RIGHTSHIFT"),
    ("RCtrl", WindowsScanCode(0x1D, extended=True), "KEY_RIGHTCTRL"),
    ("RAlt", WindowsScanCode(0x38, extended=True), "KEY_RIGHTALT"),
    ("Space", WindowsScanCode(0x39), "KEY_SPACE"),
    ("Enter", WindowsScanCode(0x1C), "KEY_ENTER"),
    ("Backspace", WindowsScanCode(0x0E), "KEY_BACKSPACE"),
    ("Insert", WindowsScanCode(0x52, extended=True), "KEY_INSERT"),
    ("Delete", WindowsScanCode(0x53, extended=True), "KEY_DELETE"),
    ("Home", WindowsScanCode(0x47, extended=True), "KEY_HOME"),
    ("End", WindowsScanCode(0x4F, extended=True), "KEY_END"),
    ("PageUp", WindowsScanCode(0x49, extended=True), "KEY_PAGEUP"),
    ("PageDown", WindowsScanCode(0x51, extended=True), "KEY_PAGEDOWN"),
    ("Up", WindowsScanCode(0x48, extended=True), "KEY_UP"),
    ("Down", WindowsScanCode(0x50, extended=True), "KEY_DOWN"),
    ("Left", WindowsScanCode(0x4B, extended=True), "KEY_LEFT"),
    ("Right", WindowsScanCode(0x4D, extended=True), "KEY_RIGHT"),
    ("PrintScreen", WindowsScanCode(0x37, extended=True), "KEY_SYSRQ"),
    (";", WindowsScanCode(0x27), "KEY_SEMICOLON"),
    ("=", WindowsScanCode(0x0D), "KEY_EQUAL"),
    (",", WindowsScanCode(0x33), "KEY_COMMA"),
    ("-", WindowsScanCode(0x0C), "KEY_MINUS"),
    (".", WindowsScanCode(0x34), "KEY_DOT"),
    ("/", WindowsScanCode(0x35), "KEY_SLASH"),
    ("`", WindowsScanCode(0x29), "KEY_GRAVE"),
    ("[", WindowsScanCode(0x1A), "KEY_LEFTBRACE"),
    ("\\", WindowsScanCode(0x2B), "KEY_BACKSLASH"),
    ("]", WindowsScanCode(0x1B), "KEY_RIGHTBRACE"),
    ("'", WindowsScanCode(0x28), "KEY_APOSTROPHE"),
)

WINDOWS_INPUT_BY_KEY: Mapping[str, WindowsInput] = MappingProxyType(
    {key: win for key, win, _ in _KEY_BINDINGS}
)
KEY_BY_WINDOWS_INPUT: Mapping[WindowsInput, str] = MappingProxyType(
    {win: key for key, win, _ in _KEY_BINDINGS}
)
EVDEV_CODE_BY_KEY: Mapping[str, str] = MappingProxyType(
    {key: evdev for key, _, evdev in _KEY_BINDINGS}
)
KEY_BY_EVDEV_CODE: Mapping[str, str] = MappingProxyType(
    {evdev: key for key, _, evdev in _KEY_BINDINGS}
)
LUMINE_KEYS = frozenset(WINDOWS_INPUT_BY_KEY)

_KEY_SPELLINGS = {
    **{key.casefold(): key for key in LUMINE_KEYS},
    "0": "Zero",
    "1": "One",
    "2": "Two",
    "3": "Three",
    "4": "Four",
    "5": "Five",
    "6": "Six",
    "7": "Seven",
    "8": "Eight",
    "9": "Nine",
    "lmb": "LB",
    "rmb": "RB",
    "mmb": "MB",
    "escape": "Esc",
    "capslock": "Caps",
    "lalt": "Alt",
    "lctrl": "Ctrl",
    "lshift": "Shift",
    "altright": "RAlt",
    "ctrlright": "RCtrl",
    "shiftright": "RShift",
}


def canonical_key(name: str) -> str:
    """Normalize a wire key or an alias recognized by the official client."""
    try:
        return _KEY_SPELLINGS[name.casefold()]
    except KeyError as exc:
        raise ValueError(f"Unsupported Lumine 2 key: {name!r}") from exc
