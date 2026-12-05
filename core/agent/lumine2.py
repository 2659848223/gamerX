from __future__ import annotations

import asyncio
import base64
import io
import math
from collections.abc import Awaitable, Callable
from functools import partial
from time import perf_counter
from types import TracebackType
from typing import Literal, Self

import httpx
import numpy as np
from numpy.typing import NDArray
from PIL import Image
from pydantic import BaseModel, ConfigDict, Field, SecretStr, ValidationError

from core.agent.base import HealthReport
from core.protocol import FRAME_HEIGHT, FRAME_WIDTH, ActionChunk, parse_action

_COMPLETIONS = "/v1/chat/completions"
_IMAGE_PREFIX = "data:image/jpeg;base64,"
_MODEL_FRAME_SIZE = (1280, 720)


class LumineProtocolError(ValueError):
    """The HTTP response did not match the Lumine 2 API."""


class LumineMetrics(BaseModel):
    """Last successful timings and local SASH estimates for default server settings."""

    model_config = ConfigDict(frozen=True)

    rtt_ms: float | None = None
    inference_ms: float | None = None
    server_inference_ms: float | None = None
    reasoning_rounds: int = 0
    action_frames: int = 0


class _AssistantMessage(BaseModel):
    content: str


class _CompletionChoice(BaseModel):
    message: _AssistantMessage


class _Completion(BaseModel):
    choices: list[_CompletionChoice] = Field(min_length=1)
    latency_ms: float | None = Field(default=None, alias="_latency_ms", ge=0)


class _StreamDelta(BaseModel):
    content: str | None = None


class _StreamChoice(BaseModel):
    delta: _StreamDelta


class _StreamPacket(BaseModel):
    choices: list[_StreamChoice] = Field(min_length=1)


class _ResetResponse(BaseModel):
    status: Literal["ok"]


class Lumine2Adapter:
    """One adapter instance owns one upstream Lumine 2 session.

    A caller can cancel promptly. An already-dispatched stateful request keeps
    the lock while its response drains, up to the configured wire timeout.
    """

    def __init__(
        self,
        base_url: str = "http://127.0.0.1:8000",
        *,
        timeout_s: float = 5.0,
        stream: bool = False,
        max_tokens: int = 512,
        idle_reset_s: float = 10.0,
        reasoning_history_rounds: int = 15,
        action_window_frames: int = 120,
        bearer_token: SecretStr | None = None,
        director_injection: bool = False,
        client: httpx.AsyncClient | None = None,
    ) -> None:
        url = httpx.URL(base_url)
        if url.scheme not in {"http", "https"} or not url.host or url.query or url.fragment:
            raise ValueError("base_url must be an HTTP(S) server URL without a query or fragment")
        if not math.isfinite(timeout_s) or timeout_s <= 0:
            raise ValueError("timeout_s must be finite and positive")
        if not math.isfinite(idle_reset_s) or idle_reset_s < 0:
            raise ValueError("idle_reset_s must be finite and nonnegative")
        if max_tokens < 1 or reasoning_history_rounds < 0 or action_window_frames < 1:
            raise ValueError("invalid output or SASH window limit")
        self._base_url = str(url).rstrip("/")
        self._timeout_s = timeout_s
        self._stream = stream
        self._max_tokens = max_tokens
        self._idle_reset_s = idle_reset_s
        self._reasoning_history_rounds = reasoning_history_rounds
        self._action_window_frames = action_window_frames
        self._director_injection = director_injection
        self._director_instruction: str | None = None
        self._headers = (
            {"Authorization": f"Bearer {bearer_token.get_secret_value()}"}
            if bearer_token is not None else None
        )
        self._owns_client = client is None
        self._client = client if client is not None else httpx.AsyncClient(timeout=None, trust_env=False)
        self._session_lock = asyncio.Lock()
        self._active_task: asyncio.Task[object] | None = None
        self._closed = False
        self._metrics = LumineMetrics()
        self._system_prompt: str | None = None
        self._last_completion: float | None = None

    @property
    def metrics(self) -> LumineMetrics:
        return self._metrics

    async def __aenter__(self) -> Self:
        self._ensure_open()
        return self

    async def __aexit__(
        self,
        exc_type: type[BaseException] | None,
        exc: BaseException | None,
        traceback: TracebackType | None,
    ) -> None:
        await self.aclose()

    async def aclose(self) -> None:
        self._closed = True
        async with self._session_lock:
            if self._owns_client:
                await self._client.aclose()

    async def health(self) -> HealthReport:
        self._ensure_open()
        try:
            async with asyncio.timeout(self._timeout_s):
                start = perf_counter()
                response = await self._client.get(f"{self._base_url}/health", headers=self._headers)
                rtt_ms = (perf_counter() - start) * 1000
                response.raise_for_status()
                report = HealthReport.model_validate_json(response.content)
        except ValidationError:
            raise LumineProtocolError("invalid health response") from None
        except httpx.TimeoutException as error:
            raise TimeoutError("Lumine 2 health request timed out") from error
        self._metrics = self._metrics.model_copy(update={"rtt_ms": rtt_ms})
        return report.model_copy(update={"rtt_ms": rtt_ms})

    async def reset(self) -> None:
        await self._mutate(self._reset)

    async def queue_director_instruction(self, instruction: str) -> None:
        if not self._director_injection:
            raise ValueError("Director injection is disabled in configuration")
        instruction = instruction.strip()
        if not instruction or len(instruction) > 2000:
            raise ValueError("Director instruction must contain 1–2000 characters")
        if not (await self.health()).director_inject_supported:
            raise ValueError("The model server does not advertise director injection support")
        self._director_instruction = instruction

    async def infer(self, system_prompt: str, frame: NDArray[np.uint8]) -> ActionChunk:
        return await self._mutate(partial(self._infer, system_prompt, frame))

    def _ensure_open(self) -> None:
        if self._closed:
            raise RuntimeError("Lumine2Adapter is closed")

    async def _mutate[T](self, operation: Callable[[], Awaitable[T]]) -> T:
        self._ensure_open()
        async with asyncio.timeout(self._timeout_s):
            await self._session_lock.acquire()
            if self._closed:
                self._session_lock.release()
                self._ensure_open()
            task = asyncio.create_task(self._run_mutation(operation))
            self._active_task = task
            task.add_done_callback(self._mutation_done)
            return await asyncio.shield(task)

    async def _run_mutation[T](self, operation: Callable[[], Awaitable[T]]) -> T:
        try:
            async with asyncio.timeout(self._timeout_s):
                return await operation()
        except httpx.TimeoutException as error:
            raise TimeoutError("Lumine 2 request timed out") from error
        finally:
            self._session_lock.release()

    def _mutation_done(self, task: asyncio.Task[object]) -> None:
        if self._active_task is task:
            self._active_task = None
        if not task.cancelled():
            # The foreground caller may have been cancelled while this task drained.
            task.exception()

    async def _reset(self) -> None:
        response = await self._client.post(f"{self._base_url}/reset", headers=self._headers)
        response.raise_for_status()
        try:
            _ResetResponse.model_validate_json(response.content)
        except ValidationError:
            raise LumineProtocolError("invalid reset response") from None
        self._metrics = self._metrics.model_copy(update={"reasoning_rounds": 0, "action_frames": 0})
        self._system_prompt = None
        self._last_completion = None
        self._director_instruction = None

    async def _infer(self, system_prompt: str, frame: NDArray[np.uint8]) -> ActionChunk:
        start = perf_counter()
        image_url = await asyncio.to_thread(_frame_to_data_url, frame)
        parts: list[dict[str, object]] = [{"type": "image_url", "image_url": {"url": image_url}}]
        if self._director_instruction is not None:
            parts.append({"type": "text", "text": self._director_instruction})
            self._director_instruction = None
        payload = {
            "messages": [
                {"role": "system", "content": system_prompt},
                {"role": "user", "content": parts},
            ],
            "max_tokens": self._max_tokens,
            "stream": self._stream,
        }
        request_start = perf_counter()
        if self._stream:
            raw_text = await self._stream_completion(payload)
            server_latency_ms = None
        else:
            response = await self._client.post(
                f"{self._base_url}{_COMPLETIONS}", json=payload, headers=self._headers
            )
            response.raise_for_status()
            try:
                completion = _Completion.model_validate_json(response.content)
            except ValidationError:
                raise LumineProtocolError("invalid completion response") from None
            raw_text = completion.choices[0].message.content
            server_latency_ms = completion.latency_ms
        chunk = parse_action(raw_text)
        finished = perf_counter()
        self._record_turn(system_prompt, chunk, request_start, finished)
        self._metrics = self._metrics.model_copy(
            update={
                "inference_ms": (finished - start) * 1000,
                "server_inference_ms": server_latency_ms,
            }
        )
        return chunk

    async def _stream_completion(self, payload: dict[str, object]) -> str:
        async with self._client.stream(
            "POST", f"{self._base_url}{_COMPLETIONS}", json=payload, headers=self._headers
        ) as response:
            response.raise_for_status()
            media_type = response.headers.get("content-type", "").split(";", 1)[0].strip().lower()
            if media_type != "text/event-stream":
                raise LumineProtocolError("expected a text/event-stream response")
            pieces: list[str] = []
            complete = False
            async for line in response.aiter_lines():
                if not line.startswith("data:") or complete:
                    continue
                data = line.removeprefix("data:").strip()
                if data == "[DONE]":
                    complete = True
                    continue
                try:
                    event = _StreamPacket.model_validate_json(data)
                except ValidationError:
                    raise LumineProtocolError("invalid or failed completion stream") from None
                content = event.choices[0].delta.content
                if content is not None:
                    pieces.append(content)
            if not complete:
                raise LumineProtocolError("completion stream ended before [DONE]")
            return "".join(pieces)

    def _record_turn(
        self,
        system_prompt: str,
        chunk: ActionChunk,
        request_start: float,
        finished: float,
    ) -> None:
        elapsed_idle = (
            self._last_completion is not None
            and self._idle_reset_s > 0
            and request_start - self._last_completion > self._idle_reset_s
        )
        rounds = self._metrics.reasoning_rounds
        frames = self._metrics.action_frames
        if system_prompt != self._system_prompt or elapsed_idle:
            rounds = frames = 0
        if chunk.thought:
            rounds = min(rounds + 1, self._reasoning_history_rounds)
            frames = 0
        else:
            # The configured window reserves one frame for the next request.
            frames = min(frames + 1, self._action_window_frames - 1)
        self._metrics = self._metrics.model_copy(
            update={"reasoning_rounds": rounds, "action_frames": frames}
        )
        self._system_prompt = system_prompt
        self._last_completion = finished


def _frame_to_data_url(frame: NDArray[np.uint8]) -> str:
    if frame.shape != (FRAME_HEIGHT, FRAME_WIDTH, 3) or frame.dtype != np.uint8:
        raise ValueError("frame must be a 1920x1080 RGB uint8 array")
    image = Image.fromarray(frame).resize(_MODEL_FRAME_SIZE, Image.Resampling.BILINEAR)
    with io.BytesIO() as buffer:
        image.save(buffer, format="JPEG", quality=85)
        encoded = base64.b64encode(buffer.getvalue()).decode("ascii")
    return f"{_IMAGE_PREFIX}{encoded}"
