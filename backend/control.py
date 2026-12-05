"""Wire game drivers to the controller and collect live input telemetry."""

import asyncio
import os
from io import BytesIO
from pathlib import Path
from typing import Literal

from PIL import Image
from pydantic import BaseModel, ConfigDict, SecretStr

from core.agent import AgentAdapter, HealthReport, Lumine2Adapter
from core.orchestrator import ControlLoop, ControlState
from core.orchestrator.task_runner import TaskOrchestrator
from core.protocol import SLICE_COUNT, ActionChunk, ActionSlice
from core.sandbox import Frame, GameSandbox, ManualInputEvent, MockSandbox, PreflightReport
from core.sandbox.linux_container import ContainerConfig, ContainerSandbox
from core.sandbox.windows_local import WindowsLocalSandbox
from core.tunnel import TunnelEndpoint, TunnelManager

type Mode = Literal["split", "linux"]
type Driver = Literal["mock", "native"]


class ModeSelection(BaseModel):
    model_config = ConfigDict(extra="forbid")

    mode: Mode
    backend: Driver = "native"
    model_url: str | None = None
    model_token: SecretStr | None = None


class MockAgent:
    """Deterministic local acceptance service using only the Mock sandbox."""

    def __init__(self) -> None:
        self.turn = 0
        self.director: str | None = None

    async def health(self) -> HealthReport:
        return HealthReport(status="ok", engine="mock")

    async def reset(self) -> None:
        self.turn = 0
        self.director = None

    async def infer(self, system_prompt: str, frame: Frame) -> ActionChunk:
        self.turn += 1
        thought = self.director or ("沿测试场景前进。" if self.turn % 5 == 1 else None)
        self.director = None
        keys = frozenset({"W"} if self.turn % 3 else {"A", "Shift"})
        return ActionChunk(slices=(ActionSlice(keys=keys, dx=2),) * SLICE_COUNT, thought=thought)


class TelemetrySandbox(GameSandbox):
    def __init__(self, inner: GameSandbox) -> None:
        self.inner = inner
        self.last_frame: Frame | None = None
        self.last_input = ActionSlice()

    async def start(self) -> None:
        await self.inner.start()

    async def stop(self) -> None:
        await self.inner.stop()
        self.last_frame = None

    async def preflight_check(self) -> PreflightReport:
        return await self.inner.preflight_check()

    async def capture_frame(self) -> Frame:
        self.last_frame = await self.inner.capture_frame()
        return self.last_frame

    async def execute_action_slice(self, action: ActionSlice) -> None:
        await self.inner.execute_action_slice(action)
        self.last_input = action

    async def release_all_keys(self) -> None:
        await self.inner.release_all_keys()
        self.last_input = ActionSlice()

    async def inject_manual_event(self, event: ManualInputEvent) -> None:
        await self.inner.inject_manual_event(event)
        keys = self.last_input.keys
        if event.key is not None:
            keys = keys | {event.key} if event.pressed else keys - {event.key}
        self.last_input = ActionSlice(keys=keys, dx=event.dx, dy=event.dy, wheel=event.wheel)


class ControlHub:
    def __init__(self, selection: ModeSelection) -> None:
        self._lock = asyncio.Lock()
        self._tunnel: TunnelManager | None = None
        self.hud_visible: bool | None = None
        sample = Path(__file__).resolve().parents[1] / "configs" / "tasks" / "daily_routine_example.yaml"
        self.task_yaml = sample.read_text(encoding="utf-8") if sample.is_file() else ""
        self.selection = selection
        self.sandbox, self.agent, self.control = self._build(selection)
        self.tasks = TaskOrchestrator(self.control, lambda: self.sandbox.last_frame)

    @staticmethod
    def _build(selection: ModeSelection) -> tuple[TelemetrySandbox, AgentAdapter, ControlLoop]:
        inner: GameSandbox
        agent: AgentAdapter
        if selection.backend == "mock":
            inner, agent = MockSandbox(), MockAgent()
        else:
            if selection.mode == "split":
                inner = WindowsLocalSandbox()
            else:
                inner = ContainerSandbox(ContainerConfig(
                    input_socket=Path(os.environ.get("LUMINE_INPUT_SOCKET", "/run/lumine-input/uinput.sock")),
                    pipewire_runtime_dir=Path(os.environ.get("PIPEWIRE_RUNTIME_DIR", "/run/lumine-media")),
                    pipewire_target=os.environ.get("LUMINE_PIPEWIRE_TARGET", "gamescope"),
                    audio_target=os.environ.get("LUMINE_PIPEWIRE_AUDIO_TARGET"),
                    rtsp_url=os.environ.get("LUMINE_RTSP_URL"),
                ))
            agent = Lumine2Adapter(
                selection.model_url or "http://127.0.0.1:8000", bearer_token=selection.model_token,
                director_injection=os.environ.get("LUMINE_DIRECTOR_INJECT") == "1",
            )
        observed = TelemetrySandbox(inner)
        control = ControlLoop(observed, agent)
        if isinstance(inner, WindowsLocalSandbox):
            inner.bind_emergency_stop(control.emergency_stop)
        return observed, agent, control

    async def switch(self, selection: ModeSelection, tunnel: TunnelManager | None = None) -> None:
        async with self._lock:
            sandbox, agent, control = self._build(selection)
            try:
                await self._close_current()
            except BaseException:
                if isinstance(agent, Lumine2Adapter):
                    await agent.aclose()
                raise
            self.sandbox, self.agent, self.control = sandbox, agent, control
            self.tasks = TaskOrchestrator(self.control, lambda: self.sandbox.last_frame)
            self.selection = selection
            self._tunnel = tunnel

    async def connect_tunnel(self, manager: TunnelManager, token: SecretStr) -> TunnelEndpoint:
        endpoint = await manager.connect()
        await self.switch(ModeSelection(
            mode="split", model_url=endpoint.base_url, model_token=token,
        ), manager)
        return endpoint

    async def close(self) -> None:
        async with self._lock:
            await self._close_current()

    async def _close_current(self) -> None:
        try:
            await self.tasks.cancel()
            await self.control.stop()
        finally:
            if isinstance(self.sandbox.inner, ContainerSandbox):
                await self.sandbox.inner.stop_media()
            if isinstance(self.agent, Lumine2Adapter):
                await self.agent.aclose()
            if self._tunnel is not None:
                await self._tunnel.disconnect()
                self._tunnel = None

    async def start(self, prompt: str) -> None:
        async with self._lock:
            await self.agent.health()
            await self.control.start(prompt)

    async def start_media(self) -> None:
        if isinstance(self.sandbox.inner, ContainerSandbox):
            await self.sandbox.inner.start_media()

    async def director(self, instruction: str) -> None:
        if isinstance(self.agent, MockAgent):
            self.agent.director = instruction
        elif isinstance(self.agent, Lumine2Adapter):
            await self.agent.queue_director_instruction(instruction)
        else:
            raise ValueError("Director injection needs the Lumine 2 director integration")

    async def stop(self) -> None:
        if self.tasks.active:
            await self.control.emergency_stop()
            await self.tasks.cancel()
        await self.control.stop()

    async def preview(self) -> bytes | None:
        frame = self.sandbox.last_frame
        if frame is None:
            return None
        def encode() -> bytes:
            image = Image.fromarray(frame).resize((960, 540), Image.Resampling.BILINEAR)
            with BytesIO() as buffer:
                image.save(buffer, format="JPEG", quality=75)
                return buffer.getvalue()
        return await asyncio.to_thread(encode)

    def telemetry(self) -> dict[str, object]:
        action = self.sandbox.last_input
        metrics = self.agent.metrics if isinstance(self.agent, Lumine2Adapter) else None
        error = self.control.last_error
        return {
            "mode": self.selection.mode, "backend": self.selection.backend,
            "state": self.control.state, "thought": self.control.last_thought,
            "keys": sorted(action.keys), "dx": action.dx, "dy": action.dy, "wheel": action.wheel,
            "rtt_ms": metrics.rtt_ms if metrics else None,
            "inference_ms": metrics.inference_ms if metrics else None,
            "hud_visible": self.hud_visible,
            "error": type(error).__name__ if error else None,
            "preview": self.sandbox.last_frame is not None,
        }

    async def on_disconnect(self) -> None:
        if self.control.state not in (ControlState.IDLE, ControlState.EMERGENCY_STOP) or (
            self.control.state is ControlState.IDLE and self.tasks.status.state in {"queued", "running"}
        ):
            await self.control.on_disconnect()
