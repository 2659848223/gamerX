import asyncio
from datetime import UTC, datetime
from pathlib import Path

import numpy as np
import pytest
from pydantic import ValidationError

import core.orchestrator.task_runner as task_runner
from core.agent.base import HealthReport
from core.orchestrator.controller import ControlLoop, ControlState
from core.orchestrator.task_runner import TaskDefinition, TaskOrchestrator, TaskStage, parse_task_queue
from core.orchestrator.watcher import RGBPresence, WatchCondition, Watcher
from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionChunk, ActionSlice
from core.sandbox import MockSandbox
from core.sandbox.base import Frame


def _action(thought: str, *, hold: bool = False) -> ActionChunk:
    keys = frozenset({"W"}) if hold else frozenset()
    return ActionChunk(slices=(ActionSlice(keys=keys),) * 6, thought=thought)


class ScriptAgent:
    def __init__(self) -> None:
        self.events: list[str] = []
        self.first = asyncio.Event()

    async def health(self) -> HealthReport:
        return HealthReport(status="ok")

    async def reset(self) -> None:
        self.events.append("reset")

    async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
        self.events.append(system_prompt)
        self.first.set()
        return _action(f"confirmed: {system_prompt}", hold=True)


def _task(*stages: TaskStage) -> TaskDefinition:
    return TaskDefinition(name="daily", system_prompt="Mission: <instruction>", stages=stages)


def _stage(name: str, pattern: str, timeout_s: float = 2) -> TaskStage:
    return TaskStage(name=name, instruction=name, watch=WatchCondition(thought_pattern=pattern), timeout_s=timeout_s)


def test_sample_queue_and_timezone_are_valid() -> None:
    sample = Path(__file__).resolve().parents[1] / "configs" / "tasks" / "daily_routine_example.yaml"
    text = sample.read_text(encoding="utf-8")
    task = TaskDefinition.from_yaml(text)
    assert parse_task_queue(text) == (task,)
    assert [stage.name for stage in task.stages] == ["进入游戏", "日常签到", "返回安全区"]
    next_time = task.next_trigger(datetime(2026, 12, 5, 2, tzinfo=UTC))
    assert next_time.astimezone(UTC) == datetime(2026, 12, 6, 1, tzinfo=UTC)


def test_invalid_watch_and_duplicate_task_are_rejected() -> None:
    with pytest.raises(ValidationError, match="thought_pattern"):
        WatchCondition(thought_pattern="(")
    with pytest.raises(ValidationError, match="1920"):
        RGBPresence(box=(1910, 1000, 15, 10), color=(255, 0, 0))
    text = "- {name: sample, stages: [{name: phase, instruction: Move, watch: {thought_pattern: home}}]}\n"
    with pytest.raises(ValueError, match="unique"):
        parse_task_queue(text + text)


@pytest.mark.asyncio
async def test_ordered_stages_reset_before_each_prompt_and_release() -> None:
    sandbox = MockSandbox()
    agent = ScriptAgent()
    controller = ControlLoop(sandbox, agent)
    runner = TaskOrchestrator(controller, lambda: None)
    result = await runner.run(_task(_stage("first", "first$"), _stage("second", "second$")))
    assert result.state == "succeeded" and result.completed_stages == ("first", "second")
    assert agent.events == ["reset", "Mission: first", "reset", "Mission: second"]
    assert controller.state is ControlState.IDLE
    assert not sandbox.held_keys


@pytest.mark.asyncio
async def test_timeout_releases_keys_and_latches_emergency_stop() -> None:
    sandbox = MockSandbox()
    controller = ControlLoop(sandbox, ScriptAgent())
    runner = TaskOrchestrator(controller, lambda: None)
    result = await runner.run(_task(_stage("verify", "^unmatched$", timeout_s=0.25)))
    assert result.state == "failed" and result.error == "Stage timed out"
    assert controller.state is ControlState.EMERGENCY_STOP
    assert not sandbox.held_keys
    assert any(event.released == {"W"} for event in sandbox.events)


@pytest.mark.asyncio
async def test_manual_takeover_ends_task_and_preserves_manual_control() -> None:
    agent = ScriptAgent()
    controller = ControlLoop(MockSandbox(), agent)
    runner = TaskOrchestrator(controller, lambda: None)
    result = runner.start(_task(_stage("verify", "^unmatched$")))
    assert result.state == "queued"
    try:
        async with asyncio.timeout(2):
            await agent.first.wait()
            await controller.take_over()
            while runner.active:
                await asyncio.sleep(0.005)
        assert runner.status.state == "cancelled"
        assert controller.state is ControlState.MANUAL_TAKEOVER
    finally:
        await runner.cancel()
        await controller.stop()


@pytest.mark.asyncio
async def test_watch_rejects_stale_thought_and_combines_fresh_vision_signal() -> None:
    action = _action("completed")
    frame = np.zeros((FRAME_HEIGHT, FRAME_WIDTH, 3), dtype=np.uint8)
    frame[10:15, 20:25] = [255, 20, 10]
    condition = WatchCondition(
        thought_pattern="^completed$", match="all", vision_interval_s=3,
        vision=RGBPresence(box=(20, 10, 5, 5), color=(255, 20, 10), min_fraction=1),
    )
    vision_samples: list[float] = []
    clock = asyncio.get_running_loop().time

    def capture() -> Frame:
        vision_samples.append(clock())
        return frame

    watcher = Watcher(lambda: action, capture)
    with pytest.raises(TimeoutError):
        async with asyncio.timeout(0.1):
            await watcher.wait(WatchCondition(thought_pattern="^completed$"), lambda: True, previous_action=action)

    began = clock()
    async with asyncio.timeout(4):
        await watcher.wait(condition, lambda: True)
    assert len(vision_samples) == 1 and vision_samples[0] - began >= 3


@pytest.mark.asyncio
async def test_cron_runner_rearms_and_cancels_without_grabbing_input(monkeypatch: pytest.MonkeyPatch) -> None:
    second_trigger = asyncio.Event()
    triggers: list[datetime] = []

    async def wait_until(trigger: datetime) -> None:
        triggers.append(trigger)
        if len(triggers) > 1:
            second_trigger.set()
            await asyncio.Future[None]()

    monkeypatch.setattr(task_runner, "_wait_until", wait_until)
    controller = ControlLoop(MockSandbox(), ScriptAgent())
    runner = TaskOrchestrator(controller, lambda: None)
    recurring = _task(_stage("first", "first$")).model_copy(update={"cron": "0 9 * * *"})
    assert runner.schedule(recurring).next_run_at is not None
    try:
        await asyncio.wait_for(second_trigger.wait(), timeout=2)
        assert runner.status.state == "scheduled"
        assert runner.status.completed_stages == ("first",)
        assert controller.state is ControlState.IDLE
    finally:
        assert (await runner.cancel()).state == "cancelled"
        assert controller.state is ControlState.IDLE
