"""Validate saved task queues and drive their ordered phases or Cron schedule."""

import asyncio
from datetime import UTC, datetime
from typing import Literal, Self
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError

import yaml
from croniter import croniter
from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator

from core.orchestrator.controller import ControlLoop, ControlState, ControlStateError
from core.orchestrator.watcher import FrameProvider, WatchCondition, Watcher, WatchInterrupted

_INSTRUCTION = "<instruction>"
type RunState = Literal["idle", "queued", "scheduled", "running", "succeeded", "failed", "cancelled"]


class TaskStage(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, hide_input_in_errors=True, str_strip_whitespace=True)

    name: str = Field(min_length=1, max_length=96)
    instruction: str = Field(min_length=1, max_length=4000)
    timeout_s: float = Field(default=180, gt=0, le=3600)
    watch: WatchCondition


class TaskDefinition(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, hide_input_in_errors=True, str_strip_whitespace=True)

    version: Literal[1] = 1
    name: str = Field(min_length=1, max_length=96)
    cron: str | None = None
    timezone: str = "UTC"
    system_prompt: str = Field(default=_INSTRUCTION, max_length=16000)
    stages: tuple[TaskStage, ...] = Field(min_length=1, max_length=64)

    @classmethod
    def from_yaml(cls, text: str) -> Self:
        return cls.model_validate(_load_yaml(text))

    @field_validator("system_prompt")
    @classmethod
    def one_instruction_placeholder(cls, value: str) -> str:
        if value.count(_INSTRUCTION) != 1:
            raise ValueError("system_prompt must contain one <instruction> placeholder")
        return value

    @field_validator("cron")
    @classmethod
    def standard_cron(cls, value: str | None) -> str | None:
        if value is not None and (len(value.split()) != 5 or not croniter.is_valid(value)):
            raise ValueError("cron must be a valid five-field schedule")
        return value

    @field_validator("timezone")
    @classmethod
    def iana_timezone(cls, value: str) -> str:
        try:
            ZoneInfo(value)
        except (ZoneInfoNotFoundError, ValueError):
            raise ValueError("timezone must be a valid IANA timezone name") from None
        return value

    @model_validator(mode="after")
    def unique_stages(self) -> Self:
        if len({phase.name for phase in self.stages}) != len(self.stages):
            raise ValueError("stage names must be unique within a task")
        return self

    def next_trigger(self, now: datetime) -> datetime:
        if self.cron is None:
            raise ValueError("task has no Cron schedule")
        if now.tzinfo is None:
            raise ValueError("Cron reference time must be timezone-aware")
        local_time = now.astimezone(ZoneInfo(self.timezone))
        return croniter(self.cron, local_time).get_next(datetime)


def _load_yaml(text: str) -> object:
    if len(text) > 65536:
        raise ValueError("task YAML must be 64 KiB or smaller")
    try:
        return yaml.safe_load(text)
    except yaml.YAMLError:
        raise ValueError("invalid task YAML") from None


def parse_task_queue(text: str) -> tuple[TaskDefinition, ...]:
    """Load a single task, a top-level list, or a named tasks collection."""
    document = _load_yaml(text)
    if document is None:
        return ()
    if isinstance(document, dict) and set(document) == {"tasks"}:
        document = document["tasks"]
        if not isinstance(document, list):
            raise ValueError("tasks must be a YAML list")
    items = document if isinstance(document, list) else [document]
    if len(items) > 32:
        raise ValueError("task queue must contain at most 32 tasks")
    tasks = tuple(TaskDefinition.model_validate(item) for item in items)
    if len({task.name for task in tasks}) != len(tasks):
        raise ValueError("task names must be unique within a queue")
    return tasks


class TaskStatus(BaseModel):
    model_config = ConfigDict(frozen=True)

    state: RunState = "idle"
    name: str | None = None
    stage: str | None = None
    completed_stages: tuple[str, ...] = ()
    next_run_at: datetime | None = None
    error: str | None = None


class TaskBusyError(RuntimeError):
    """A task or schedule already owns the orchestrator."""


class TaskOrchestrator:
    def __init__(self, controller: ControlLoop, frame_provider: FrameProvider) -> None:
        self._controller = controller
        self._frame_provider = frame_provider
        self._watcher = Watcher(lambda: controller.last_action, frame_provider)
        self._job: asyncio.Task[object] | None = None
        self.status = TaskStatus()

    @property
    def active(self) -> bool:
        return self._job is not None and not self._job.done()

    def start(self, task: TaskDefinition) -> TaskStatus:
        self._require_available()
        self.status = TaskStatus(state="queued", name=task.name)
        self._job = asyncio.create_task(self._execute(task), name="lumine-task")
        return self.status

    def schedule(self, task: TaskDefinition) -> TaskStatus:
        self._require_available()
        trigger = task.next_trigger(datetime.now(UTC))
        self.status = TaskStatus(state="scheduled", name=task.name, next_run_at=trigger)
        self._job = asyncio.create_task(self._schedule(task, trigger), name="lumine-cron")
        return self.status

    async def run(self, task: TaskDefinition) -> TaskStatus:
        self._require_available()
        self._job = asyncio.current_task()
        try:
            return await self._execute(task)
        finally:
            self._job = None

    async def cancel(self) -> TaskStatus:
        job = self._job
        if job is not None and not job.done():
            job.cancel()
            await asyncio.gather(job, return_exceptions=True)
            if self.status.state in {"queued", "scheduled"}:
                self._update(state="cancelled", next_run_at=None)
        return self.status

    def _require_available(self) -> None:
        if self.active:
            raise TaskBusyError("A task or Cron schedule is already active")

    def _update(self, **changes: object) -> None:
        self.status = self.status.model_copy(update=changes)

    async def _execute(self, task: TaskDefinition) -> TaskStatus:
        controller = self._controller
        self.status = TaskStatus(state="running", name=task.name)
        try:
            for stage in task.stages:
                self._update(stage=stage.name)
                previous_action = controller.last_action
                previous_frame = self._frame_provider()
                prompt = task.system_prompt.replace(_INSTRUCTION, stage.instruction)
                async with asyncio.timeout(stage.timeout_s):
                    await controller.advance_prompt(prompt)
                    await self._watcher.wait(
                        stage.watch, lambda: controller.state is ControlState.RUNNING,
                        previous_action=previous_action, previous_frame=previous_frame,
                    )
                self._update(completed_stages=(*self.status.completed_stages, stage.name))
            await controller.stop()
        except asyncio.CancelledError:
            self._update(state="cancelled")
            await asyncio.shield(self._release())
            raise
        except (WatchInterrupted, ControlStateError):
            state = "failed" if controller.state is ControlState.EMERGENCY_STOP else "cancelled"
            self._update(state=state, error="Control interrupted the task")
        except TimeoutError:
            self._update(state="failed", error="Stage timed out")
            await self._release()
        except Exception:
            self._update(state="failed", error="Stage failed")
            await self._release()
        else:
            self._update(state="succeeded", stage=None)
        return self.status

    async def _release(self) -> None:
        try:
            await self._controller.emergency_stop()
        except Exception:
            self._update(state="failed", error="Emergency input release failed")

    async def _schedule(self, task: TaskDefinition, trigger: datetime) -> None:
        try:
            while True:
                await _wait_until(trigger)
                if self._controller.state is ControlState.IDLE:
                    if (await self._execute(task)).state != "succeeded":
                        return
                trigger = task.next_trigger(datetime.now(UTC))
                self._update(state="scheduled", next_run_at=trigger)
        except asyncio.CancelledError:
            self._update(state="cancelled", next_run_at=None)
            raise


async def _wait_until(trigger: datetime) -> None:
    while (delay := trigger.timestamp() - datetime.now(UTC).timestamp()) > 0:
        await asyncio.sleep(min(delay, 60))
