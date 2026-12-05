"""Asynchronous observation, inference, action playback, and fail-safe control."""

import asyncio
from collections.abc import Awaitable, Callable
from enum import StrEnum

from core.agent.base import AgentAdapter
from core.protocol import STEP_SECONDS, ActionChunk
from core.sandbox.base import Frame, GameSandbox, ManualInputEvent


class ControlState(StrEnum):
    IDLE = "IDLE"
    RUNNING = "RUNNING"
    PAUSED = "PAUSED"
    MANUAL_TAKEOVER = "MANUAL_TAKEOVER"
    EMERGENCY_STOP = "EMERGENCY_STOP"


class ControlStateError(RuntimeError):
    """An operation cannot run from the current control state."""


class ControlLoop:
    def __init__(self, sandbox: GameSandbox, agent: AgentAdapter) -> None:
        self.sandbox = sandbox
        self.agent = agent
        self.last_action: ActionChunk | None = None
        self.last_thought: str | None = None
        self.last_error: Exception | None = None
        self._state = ControlState.IDLE
        self._prompt = ""
        self._generation = 0
        self._workers: set[asyncio.Task[None]] = set()
        self._retired: set[asyncio.Task[None]] = set()
        self._release_task: asyncio.Task[Exception | None] | None = None
        self._manual_task: asyncio.Task[None] | None = None
        self._lifecycle = asyncio.Lock()
        self._manual_input = asyncio.Lock()

    @property
    def state(self) -> ControlState:
        return self._state

    async def start(self, system_prompt: str) -> None:
        async with self._lifecycle:
            await self._start_locked(system_prompt)

    async def _start_locked(self, system_prompt: str) -> None:
        self._require_state(ControlState.IDLE)
        generation = self._generation
        try:
            report = await self.sandbox.preflight_check()
            self._check_generation(generation)
            if not report.ready:
                failed = ", ".join(check.name for check in report.checks if not check.passed)
                raise RuntimeError(f"sandbox preflight failed: {failed}")
            await self.sandbox.start()
            self._check_generation(generation)
        except asyncio.CancelledError:
            if self._generation == generation:
                await self._fail(RuntimeError("sandbox startup was cancelled"))
            raise
        except Exception as exc:
            if self._generation == generation:
                await self._fail(exc)
            raise
        self.last_error = None
        self._apply_prompt(system_prompt)

    def _apply_prompt(self, system_prompt: str) -> None:
        self._prompt = system_prompt
        self.last_action = None
        self.last_thought = None
        self._start_workers()

    async def advance_prompt(self, system_prompt: str) -> None:
        """Release the current stage and reset SASH before adopting the next prompt."""
        async with self._lifecycle:
            self._require_state(ControlState.IDLE, ControlState.RUNNING, ControlState.PAUSED)
            initial = self._state is ControlState.IDLE
            if initial:
                generation = self._generation
            else:
                release = self._suspend(ControlState.PAUSED)
                generation = self._generation
                await self._wait_for_release(release)
                self._check_generation(generation)
            try:
                await self.agent.reset()
            except asyncio.CancelledError:
                if self._generation == generation:
                    await self._fail(RuntimeError("stage reset was cancelled"))
                raise
            except Exception as exc:
                if self._generation == generation:
                    await self._fail(exc)
                raise
            self._check_generation(generation)
            if initial:
                await self._start_locked(system_prompt)
            else:
                self._apply_prompt(system_prompt)

    async def pause(self) -> None:
        self._require_state(ControlState.RUNNING, ControlState.PAUSED, ControlState.MANUAL_TAKEOVER)
        await self._wait_for_release(self._suspend(ControlState.PAUSED))

    async def resume(self) -> None:
        self._require_state(ControlState.PAUSED, ControlState.MANUAL_TAKEOVER)
        release = self._suspend(ControlState.PAUSED)
        generation = self._generation
        await self._wait_for_release(release)
        self._check_generation(generation)
        self._start_workers()

    async def take_over(self) -> None:
        self._require_state(ControlState.RUNNING, ControlState.PAUSED, ControlState.MANUAL_TAKEOVER)
        await self._wait_for_release(self._suspend(ControlState.MANUAL_TAKEOVER))

    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        self._require_state(ControlState.MANUAL_TAKEOVER)
        generation = self._generation
        async with self._manual_input:
            self._check_generation(generation)
            if self._release_task is not None:
                await self._wait_for_release(self._release_task)
                self._check_generation(generation)

            task = asyncio.create_task(self.sandbox.inject_manual_event(event))
            self._manual_task = task
            try:
                await task
            except asyncio.CancelledError:
                if self._generation == generation:
                    await self._fail(RuntimeError("manual injection was cancelled"))
                raise
            except Exception as exc:
                if self._generation == generation:
                    await self._fail(exc)
                raise
            finally:
                if self._manual_task is task:
                    self._manual_task = None

    async def emergency_stop(self) -> None:
        """Latch the stop and release inputs before waiting for any other I/O."""
        await self._wait_for_release(self._suspend(ControlState.EMERGENCY_STOP))

    async def on_disconnect(self) -> None:
        await self.emergency_stop()

    async def stop(self) -> None:
        """Release input and close the sandbox. A successful stop clears the latch."""
        release = self._suspend(ControlState.EMERGENCY_STOP)
        generation = self._generation
        async with self._lifecycle:
            await self._wait_for_release(release)
            retired = self._retired - {asyncio.current_task()}
            if retired:
                await asyncio.gather(*retired, return_exceptions=True)
            try:
                await self.sandbox.stop()
            except Exception as exc:
                await self._fail(exc)
                raise
            if self._generation == generation:
                self._state = ControlState.IDLE

    def _require_state(self, *states: ControlState) -> None:
        if self._state not in states:
            raise ControlStateError(f"operation unavailable in {self._state}")

    def _check_generation(self, generation: int) -> None:
        if self._generation != generation:
            raise ControlStateError(f"operation interrupted by transition to {self._state}")

    def _start_workers(self) -> None:
        self._state = ControlState.RUNNING
        self._generation += 1
        generation = self._generation
        frames: asyncio.Queue[Frame] = asyncio.Queue(maxsize=1)
        actions: asyncio.Queue[tuple[float, ActionChunk]] = asyncio.Queue(maxsize=1)
        prompt = self._prompt
        self._workers = {
            asyncio.create_task(
                self._watch(generation, lambda: self._capture(generation, frames)),
                name="lumine-capture",
            ),
            asyncio.create_task(
                self._watch(generation, lambda: self._infer(generation, prompt, frames, actions)),
                name="lumine-infer",
            ),
            asyncio.create_task(
                self._watch(generation, lambda: self._act(generation, actions)),
                name="lumine-actions",
            ),
        }

    def _suspend(self, state: ControlState) -> asyncio.Task[Exception | None]:
        self._state = state
        self._generation += 1
        for worker in self._workers:
            self._retire(worker)
        self._workers.clear()
        if self._manual_task is not None:
            self._retire(self._manual_task)
        if self._release_task is None or self._release_task.done():
            self._release_task = asyncio.create_task(
                self._release_inputs(), name="lumine-release-inputs"
            )
        return self._release_task

    def _retire(self, task: asyncio.Task[None]) -> None:
        if task not in self._retired:
            self._retired.add(task)
            task.add_done_callback(self._retired.discard)
            if task is not asyncio.current_task():
                task.cancel()

    async def _release_inputs(self) -> Exception | None:
        try:
            await self.sandbox.release_all_keys()
        except Exception as exc:
            self._state = ControlState.EMERGENCY_STOP
            self.last_error = exc
            return exc
        return None

    @staticmethod
    async def _wait_for_release(task: asyncio.Task[Exception | None]) -> None:
        error = await asyncio.shield(task)
        if error is not None:
            raise error

    async def _fail(self, error: Exception) -> None:
        self.last_error = error
        await asyncio.shield(self._suspend(ControlState.EMERGENCY_STOP))

    async def _watch(self, generation: int, worker: Callable[[], Awaitable[None]]) -> None:
        try:
            await worker()
        except asyncio.CancelledError:
            if self._generation == generation:
                await self._fail(RuntimeError("control worker was cancelled"))
            raise
        except Exception as exc:
            if self._generation == generation:
                await self._fail(exc)

    async def _capture(self, generation: int, frames: asyncio.Queue[Frame]) -> None:
        loop = asyncio.get_running_loop()
        deadline = loop.time()
        while self._generation == generation:
            frame = await self.sandbox.capture_frame()
            if self._generation != generation:
                return
            _put_latest(frames, frame)
            deadline += STEP_SECONDS
            now = loop.time()
            if deadline <= now:
                deadline = now + STEP_SECONDS
            await asyncio.sleep(deadline - now)

    async def _infer(
        self,
        generation: int,
        prompt: str,
        frames: asyncio.Queue[Frame],
        actions: asyncio.Queue[tuple[float, ActionChunk]],
    ) -> None:
        loop = asyncio.get_running_loop()
        next_dispatch = loop.time()
        while self._generation == generation:
            delay = next_dispatch - loop.time()
            if delay > 0:
                await asyncio.sleep(delay)
            frame = await frames.get()
            frames.task_done()
            next_dispatch = loop.time() + STEP_SECONDS
            chunk = await self.agent.infer(prompt, frame)
            if self._generation != generation:
                return
            _put_latest(actions, (loop.time(), chunk))

    async def _act(
        self,
        generation: int,
        actions: asyncio.Queue[tuple[float, ActionChunk]],
    ) -> None:
        loop = asyncio.get_running_loop()
        while self._generation == generation:
            received_at, chunk = await actions.get()
            actions.task_done()
            if loop.time() - received_at < STEP_SECONDS:
                self.last_action = chunk
                if chunk.thought is not None:
                    self.last_thought = chunk.thought
                await self.sandbox.execute_action_chunk(chunk)
            if self._generation != generation:
                return
            if actions.empty():
                await self.sandbox.release_all_keys()


def _put_latest[T](queue: asyncio.Queue[T], item: T) -> None:
    if queue.full():
        queue.get_nowait()
        queue.task_done()
    queue.put_nowait(item)
