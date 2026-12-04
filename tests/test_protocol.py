from string import ascii_uppercase

import pytest
from pydantic import ValidationError

from core.protocol import (
    ACTION_HZ,
    EVDEV_CODE_BY_KEY,
    KEY_BY_EVDEV_CODE,
    KEY_BY_WINDOWS_INPUT,
    LUMINE_KEYS,
    OBSERVATION_HZ,
    SLICE_COUNT,
    SLICE_SECONDS,
    STEP_SECONDS,
    WINDOWS_INPUT_BY_KEY,
    ActionChunk,
    ActionParseError,
    ActionSlice,
    WindowsMouseButton,
    WindowsScanCode,
    parse_action,
)

_SEP = "<|action_sep|>"
_MINIMUM_ACTION = "<|action_start|>0 0 0<|action_sep|><|action_end|>"


def _output(mouse: str, *key_fields: str) -> str:
    return f"<|action_start|>{_SEP.join((mouse, *key_fields))}<|action_end|>"


def test_all_85_official_key_names_have_reversible_platform_bindings() -> None:
    expected = set(ascii_uppercase)
    expected.update(f"F{i}" for i in range(1, 13))
    expected.update("Zero One Two Three Four Five Six Seven Eight Nine".split())
    expected.update("LB RB MB Esc Tab Caps Shift Ctrl Alt RShift RCtrl RAlt Space Enter Backspace".split())
    expected.update("Insert Delete Home End PageUp PageDown Up Down Left Right PrintScreen".split())
    expected.update(";=,-./`[\\]'")
    assert len(LUMINE_KEYS) == 85
    assert LUMINE_KEYS == expected
    assert len(KEY_BY_WINDOWS_INPUT) == len(KEY_BY_EVDEV_CODE) == len(expected)
    for key in expected:
        assert KEY_BY_WINDOWS_INPUT[WINDOWS_INPUT_BY_KEY[key]] == key
        assert KEY_BY_EVDEV_CODE[EVDEV_CODE_BY_KEY[key]] == key
    assert WINDOWS_INPUT_BY_KEY["Ctrl"] == WindowsScanCode(0x1D)
    assert WINDOWS_INPUT_BY_KEY["RCtrl"] == WindowsScanCode(0x1D, extended=True)
    assert WINDOWS_INPUT_BY_KEY["RShift"] == WindowsScanCode(0x36)
    assert WINDOWS_INPUT_BY_KEY["PrintScreen"] == WindowsScanCode(0x37, extended=True)
    assert WINDOWS_INPUT_BY_KEY["MB"] is WindowsMouseButton.MIDDLE
    assert EVDEV_CODE_BY_KEY["Ctrl"] == "KEY_LEFTCTRL"
    assert EVDEV_CODE_BY_KEY["RCtrl"] == "KEY_RIGHTCTRL"
    assert EVDEV_CODE_BY_KEY["PrintScreen"] == "KEY_SYSRQ"
    assert EVDEV_CODE_BY_KEY["LB"] == "BTN_LEFT"
    all_keys_reply = _output("0 0 0", " ".join(sorted(expected)))
    assert parse_action(all_keys_reply).slices[0].keys == expected


def test_thought_held_keys_and_exact_signed_motion() -> None:
    reply = "<|thought_start|>向右走\n保持冲刺<|thought_end|>" + _output(
        "11 -7 5", "w LShift", "W SHIFT", "W ;", "LB 7", "rctrl backspace", ""
    )
    chunk = parse_action(reply)
    assert chunk.thought == "向右走\n保持冲刺"
    assert [action.keys for action in chunk.slices] == [
        {"W", "Shift"}, {"W", "Shift"}, {"W", ";"}, {"LB", "Seven"}, {"RCtrl", "Backspace"}, set()
    ]
    assert [action.dx for action in chunk.slices] == [2, 2, 2, 2, 2, 1]
    assert [action.dy for action in chunk.slices] == [-2, -1, -1, -1, -1, -1]
    assert [action.wheel for action in chunk.slices] == [1, 1, 1, 1, 1, 0]


def test_server_minimum_action_normalizes_to_six_idle_ticks() -> None:
    chunk = parse_action(_MINIMUM_ACTION)
    assert chunk.thought is None
    assert chunk.slices == (ActionSlice(),) * 6
    assert SLICE_COUNT == 6
    assert OBSERVATION_HZ == 5
    assert ACTION_HZ == 30
    assert SLICE_SECONDS == pytest.approx(0.033333333333)
    assert STEP_SECONDS == pytest.approx(SLICE_COUNT * SLICE_SECONDS)


def test_short_reply_clears_omitted_keys_and_preserves_all_mouse_totals() -> None:
    chunk = parse_action(_output("-10000 +10000 -120", "W", "s"))
    assert [action.keys for action in chunk.slices] == [{"W"}, {"S"}, set(), set(), set(), set()]
    assert sum(action.dx for action in chunk.slices) == -10_000
    assert sum(action.dy for action in chunk.slices) == 10_000
    assert max(action.dx for action in chunk.slices) - min(action.dx for action in chunk.slices) == 1
    assert [action.wheel for action in chunk.slices] == [-60, -60, 0, 0, 0, 0]


@pytest.mark.parametrize(
    "reply",
    [
        "plain text",
        _output("0 0 0"),
        _output("0 0 0", "", "", "", "", "", "", ""),
        _MINIMUM_ACTION.removesuffix("<|action_end|>"),
        _MINIMUM_ACTION + _MINIMUM_ACTION,
        _MINIMUM_ACTION + "trailing text",
        "unwrapped thought" + _MINIMUM_ACTION,
        "<|thought_start|>missing end" + _MINIMUM_ACTION,
        "<|thought_start|><|thought_end|>" + _MINIMUM_ACTION,
        "<|thought_start|><|thought_start|>nested<|thought_end|>" + _MINIMUM_ACTION,
        _output("0 0 0", "W", "UnknownKey"),
        _output("0 0 0", "W;A"),
        _output("0 0", ""),
        _output("0.1 0 0", ""),
        _output("1_00 0 0", ""),
        _output("０ 0 0", ""),
        _output("10001 0 0", ""),
        _output("0 -10001 0", ""),
        _output("0 0 121", ""),
    ],
)
def test_malformed_replies_fail_before_creating_any_action(reply: str) -> None:
    with pytest.raises(ActionParseError):
        parse_action(reply)


def test_shared_models_enforce_immutable_six_slice_contract() -> None:
    with pytest.raises(ValidationError, match="Unknown canonical"):
        ActionSlice(keys=frozenset({"UnknownKey"}))
    with pytest.raises(ValidationError, match="at least 6"):
        ActionChunk(slices=(ActionSlice(),))
    action = ActionSlice(keys=frozenset({"W"}))
    with pytest.raises(ValidationError, match="frozen"):
        setattr(action, "dx", 1)
