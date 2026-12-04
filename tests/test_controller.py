import asyncio
from time import perf_counter

import numpy as np
import pytest
from pydantic import ValidationError

from core.agent.base import HealthReport
from core.orchestrator import ControlLoop, ControlState, ControlStateError
from core.protocol import (
    FRAME_HEIGHT,
    FRAME_WIDTH,
    SLICE_COUNT,
    SLICE_SECONDS,
    STEP_SECONDS,
    ActionChunk,
    ActionSlice,
)
from core.sandbox import Frame, InputEventKind, ManualInputEvent, MockSandbox, PreflightReport
from core.sandbox import base


def held_action(key: str = "W") -> ActionChunk:
    return ActionChunk(slices=(ActionSlice(keys=frozenset({key})),) * SLICE_COUNT)


class StubAgent:
    async def health(self) -> HealthReport:
        return HealthReport(status="ok")

    async def reset(self) -> None:
        return None

    async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
        return held_action()


class ObservedSandbox(MockSandbox):
    def __init__(self) -> None:
        super().__init__()
        self.first_slice = asyncio.Event()
        self.second_capture = asyncio.Event()
        self.released = asyncio.Event()
        self.release_time = 0.0

    async def capture_frame(self) -> Frame:
        frame = await super().capture_frame()
        if self.capture_count == 2:
            self.second_capture.set()
        return frame

    async def execute_action_slice(self, action: ActionSlice) -> None:
        await super().execute_action_slice(action)
        self.first_slice.set()

    async def release_all_keys(self) -> None:
        self.release_time = perf_counter()
        await super().release_all_keys()
        self.released.set()


async def within_test_deadline(event: asyncio.Event) -> None:
    async with asyncio.timeout(3):
        await event.wait()


class SliceClock:
    def __init__(self) -> None:
        self.now = 100.0

    def time(self) -> float:
        return self.now

    async def sleep(self, delay: float) -> None:
        self.now += delay


@pytest.mark.asyncio
async def test_mock_frames_and_six_slices_use_absolute_deadlines(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    clock = SliceClock()
    starts: list[float] = []

    class TimedSandbox(MockSandbox):
        async def execute_action_slice(self, action: ActionSlice) -> None:
            starts.append(clock.time())
            await super().execute_action_slice(action)
            clock.now += 0.006

    monkeypatch.setattr(base, "get_running_loop", lambda: clock)
    monkeypatch.setattr(base, "sleep", clock.sleep)
    sandbox = TimedSandbox()
    assert (await sandbox.preflight_check()).ready
    await sandbox.start()
    try:
        frame = await sandbox.capture_frame()
        assert frame.shape == (FRAME_HEIGHT, FRAME_WIDTH, 3)
        assert frame.dtype == np.uint8
        assert not np.array_equal(frame, await sandbox.capture_frame())

        first = ActionSlice(keys=frozenset({"W", "LB"}), dx=2, dy=-1)
        held = ActionSlice(keys=frozenset({"W"}), dx=2, dy=-1)
        await sandbox.execute_action_chunk(
            ActionChunk(slices=(first, first, held, held, held, ActionSlice()))
        )

        assert [stamp - 100.0 for stamp in starts] == pytest.approx(
            [tick * SLICE_SECONDS for tick in range(SLICE_COUNT)], abs=1e-12
        )
        assert clock.time() - 100.0 == pytest.approx(STEP_SECONDS, abs=1e-12)
        assert sandbox.events[0].pressed == {"W", "LB"}
        assert not sandbox.events[1].pressed
        assert not sandbox.events[1].released
        assert sandbox.events[2].released == {"LB"}
        assert sandbox.events[5].released == {"W"}
        assert sum(event.dx for event in sandbox.events) == 10
        assert sum(event.dy for event in sandbox.events) == -5
    finally:
        await sandbox.stop()


@pytest.mark.asyncio
async def test_disconnect_releases_while_inference_and_input_are_blocked() -> None:
    block_slice = asyncio.Event()
    block_infer = asyncio.Event()
    slice_started = asyncio.Event()
    inference_started = asyncio.Event()

    class BlockedSandbox(ObservedSandbox):
        async def execute_action_slice(self, action: ActionSlice) -> None:
            if self.first_slice.is_set():
                slice_started.set()
                await block_slice.wait()
            await super().execute_action_slice(action)

    class BlockedAgent(StubAgent):
        def __init__(self) -> None:
            self.calls = 0

        async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
            self.calls += 1
            if self.calls > 1:
                inference_started.set()
                await block_infer.wait()
            return held_action()

    sandbox = BlockedSandbox()
    controller = ControlLoop(sandbox, BlockedAgent())
    await controller.start("Hold forward.")
    try:
        await within_test_deadline(slice_started)
        await within_test_deadline(inference_started)
        assert sandbox.held_keys == {"W"}

        triggered_at = perf_counter()
        await controller.on_disconnect()
        assert sandbox.release_time - triggered_at < 0.050
        assert controller.state is ControlState.EMERGENCY_STOP
        assert not sandbox.held_keys
        assert sandbox.events[-1].released == {"W"}
        recorded = sandbox.events

        block_slice.set()
        block_infer.set()
        await asyncio.sleep(SLICE_SECONDS)
        assert sandbox.events == recorded
        with pytest.raises(ControlStateError):
            await controller.resume()
        with pytest.raises(ControlStateError):
            await controller.start("Do not restart.")
    finally:
        await controller.stop()

    assert controller.state.value == ControlState.IDLE.value
    await controller.start("Explicit restart after stop.")
    await controller.stop()


@pytest.mark.asyncio
async def test_pause_and_manual_takeover_release_previous_keys() -> None:
    sandbox = ObservedSandbox()
    controller = ControlLoop(sandbox, StubAgent())
    await controller.start("Hold forward.")
    try:
        await within_test_deadline(sandbox.first_slice)
        await controller.pause()
        assert controller.state is ControlState.PAUSED
        assert sandbox.events[-1].released == {"W"}

        await controller.take_over()
        await controller.inject_manual_event(ManualInputEvent(key="A", pressed=True, dx=7))
        assert controller.state.value == ControlState.MANUAL_TAKEOVER.value
        assert sandbox.held_keys == {"A"}
        assert sandbox.events[-1].kind is InputEventKind.MANUAL
        assert sandbox.events[-1].dx == 7

        await controller.resume()
        assert controller.state.value == ControlState.RUNNING.value
        assert sandbox.events[-1].released == {"A"}
    finally:
        await controller.stop()


@pytest.mark.asyncio
async def test_emergency_does_not_wait_for_manual_device_io() -> None:
    waiting = asyncio.Event()
    unblock = asyncio.Event()

    class SlowManualSandbox(ObservedSandbox):
        async def inject_manual_event(self, event: ManualInputEvent) -> None:
            if event.key == "D":
                waiting.set()
                await unblock.wait()
            await super().inject_manual_event(event)

    sandbox = SlowManualSandbox()
    controller = ControlLoop(sandbox, StubAgent())
    await controller.start("Wait for takeover.")
    try:
        await controller.take_over()
        await controller.inject_manual_event(ManualInputEvent(key="W", pressed=True))
        pending = asyncio.create_task(
            controller.inject_manual_event(ManualInputEvent(key="D", pressed=True))
        )
        await within_test_deadline(waiting)

        triggered_at = perf_counter()
        await controller.emergency_stop()
        assert sandbox.release_time - triggered_at < 0.050
        assert not sandbox.held_keys
        assert sandbox.events[-1].released == {"W"}
        unblock.set()
        with pytest.raises(asyncio.CancelledError):
            await pending
        assert not any("D" in event.pressed for event in sandbox.events)
    finally:
        await controller.stop()


@pytest.mark.asyncio
async def test_emergency_release_precedes_startup_completion() -> None:
    checking = asyncio.Event()
    finish_check = asyncio.Event()

    class SlowPreflightSandbox(ObservedSandbox):
        async def preflight_check(self) -> PreflightReport:
            checking.set()
            await finish_check.wait()
            return await super().preflight_check()

    sandbox = SlowPreflightSandbox()
    controller = ControlLoop(sandbox, StubAgent())
    starting = asyncio.create_task(controller.start("Start."))
    try:
        await within_test_deadline(checking)
        triggered_at = perf_counter()
        await controller.emergency_stop()
        assert sandbox.release_time - triggered_at < 0.050
        assert not starting.done()
        finish_check.set()
        with pytest.raises(ControlStateError):
            await starting
        assert not sandbox.started
    finally:
        finish_check.set()
        await controller.stop()


@pytest.mark.asyncio
async def test_slow_inference_keeps_capture_alive_without_dispatch_burst() -> None:
    finish_first = asyncio.Event()
    third_dispatch = asyncio.Event()
    dispatched: list[float] = []

    class SlowAgent(StubAgent):
        async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
            dispatched.append(perf_counter())
            if len(dispatched) == 1:
                await finish_first.wait()
            if len(dispatched) == 3:
                third_dispatch.set()
            return held_action()

    sandbox = ObservedSandbox()
    controller = ControlLoop(sandbox, SlowAgent())
    await controller.start("Wait for actions.")
    try:
        await within_test_deadline(sandbox.second_capture)
        assert sandbox.capture_count == 2
        assert len(dispatched) == 1
        await asyncio.sleep(STEP_SECONDS / 2)
        finish_first.set()

        await within_test_deadline(third_dispatch)
        assert dispatched[2] - dispatched[1] >= STEP_SECONDS - 0.020
    finally:
        await controller.stop()


@pytest.mark.asyncio
@pytest.mark.parametrize("fault", ["capture", "infer", "inject"])
async def test_worker_errors_trip_and_release(fault: str) -> None:
    failure = RuntimeError(f"{fault} failed")
    failed_at = 0.0

    def fail() -> None:
        nonlocal failed_at
        failed_at = perf_counter()
        raise failure

    class FailingSandbox(ObservedSandbox):
        async def capture_frame(self) -> Frame:
            if fault == "capture":
                fail()
            return await super().capture_frame()

        async def execute_action_slice(self, action: ActionSlice) -> None:
            if fault == "inject" and self.first_slice.is_set():
                fail()
            await super().execute_action_slice(action)

    class FailingAgent(StubAgent):
        async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
            if fault == "infer":
                fail()
            return held_action()

    sandbox = FailingSandbox()
    controller = ControlLoop(sandbox, FailingAgent())
    await controller.start("Exercise fail-safe.")
    try:
        await within_test_deadline(sandbox.released)
        assert controller.state is ControlState.EMERGENCY_STOP
        assert controller.last_error is failure
        assert sandbox.release_time - failed_at < 0.050
        assert not sandbox.held_keys
        if fault == "inject":
            assert sandbox.events[-1].released == {"W"}
    finally:
        await controller.stop()


def test_manual_key_transition_requires_canonical_key_and_direction() -> None:
    with pytest.raises(ValidationError):
        ManualInputEvent(key="D")
    with pytest.raises(ValidationError):
        ManualInputEvent(pressed=True)
    with pytest.raises(ValidationError):
        ManualInputEvent(key="Invalid", pressed=True)


@pytest.mark.asyncio
async def test_expired_slice_is_never_replayed_in_a_burst(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    clock = SliceClock()

    async def delayed_sleep(delay: float) -> None:
        await clock.sleep(delay + SLICE_SECONDS + 0.001)

    monkeypatch.setattr(base, "get_running_loop", lambda: clock)
    monkeypatch.setattr(base, "sleep", delayed_sleep)
    sandbox = MockSandbox()
    await sandbox.start()
    try:
        with pytest.raises(TimeoutError, match="missed its input window"):
            await sandbox.execute_action_chunk(held_action())
        assert len(sandbox.events) == 1
        assert sandbox.events[0].keys == {"W"}
    finally:
        await sandbox.stop()


@pytest.mark.asyncio
async def test_stop_releases_before_draining_capture_cleanup() -> None:
    capture_started = asyncio.Event()
    cleanup_started = asyncio.Event()
    finish_cleanup = asyncio.Event()

    class CleaningSandbox(ObservedSandbox):
        async def capture_frame(self) -> Frame:
            capture_started.set()
            try:
                await asyncio.Future[None]()
            finally:
                cleanup_started.set()
                await finish_cleanup.wait()
            return await super().capture_frame()

        async def stop(self) -> None:
            assert finish_cleanup.is_set()
            await super().stop()

    sandbox = CleaningSandbox()
    controller = ControlLoop(sandbox, StubAgent())
    await controller.start("Observe.")
    await within_test_deadline(capture_started)
    triggered_at = perf_counter()
    stopping = asyncio.create_task(controller.stop())
    try:
        await within_test_deadline(cleanup_started)
        await within_test_deadline(sandbox.released)
        assert sandbox.release_time - triggered_at < 0.050
        assert sandbox.started
        assert not stopping.done()
    finally:
        finish_cleanup.set()
        await stopping
    assert not sandbox.started
    assert controller.state.value == ControlState.IDLE.value
