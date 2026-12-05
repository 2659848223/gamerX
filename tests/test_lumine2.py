from __future__ import annotations

import asyncio
import base64
import io
import json
from collections.abc import AsyncIterator

import httpx
import numpy as np
import pytest
from numpy.typing import NDArray
from PIL import Image
from pydantic import SecretStr

from core.agent import Lumine2Adapter, LumineProtocolError
from core.protocol import FRAME_HEIGHT, FRAME_WIDTH

_ACTION_PATH = "/v1/chat/completions"
_ACTION = "<|action_start|>6 -6 0" + "<|action_sep|> W" * 6 + "<|action_end|>"
_THOUGHT = "<|thought_start|>Find the door.<|thought_end|>"
_IMAGE_PREFIX = "data:image/jpeg;base64,"


@pytest.fixture
def frame() -> NDArray[np.uint8]:
    return np.zeros((FRAME_HEIGHT, FRAME_WIDTH, 3), dtype=np.uint8)


def _reply(text: str = _ACTION) -> httpx.Response:
    return httpx.Response(200, json={"choices": [{"message": {"content": text}}], "_latency_ms": 7.2})


def _sse(text: str) -> bytes:
    packet = {"choices": [{"delta": {"content": text}}]}
    return f"data: {json.dumps(packet)}\n\n".encode()


@pytest.mark.asyncio
async def test_tunnel_bearer_authenticates_all_endpoints(frame: NDArray[np.uint8]) -> None:
    urls: list[str] = []

    async def handler(request: httpx.Request) -> httpx.Response:
        assert request.headers["Authorization"] == "Bearer pair-secret"
        urls.append(request.url.path)
        if request.url.path == _ACTION_PATH:
            return _reply()
        return httpx.Response(200, json={"status": "ok"})

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client, bearer_token=SecretStr("pair-secret")) as adapter:
            await adapter.health()
            await adapter.reset()
            await adapter.infer("task", frame)
    assert urls == ["/health", "/reset", _ACTION_PATH]


@pytest.mark.asyncio
async def test_director_is_opt_in_and_attached_to_exactly_one_frame(frame: NDArray[np.uint8]) -> None:
    parts: list[list[dict[str, object]]] = []
    supported = False

    async def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/health":
            return httpx.Response(200, json={"status": "ok", "director_inject_supported": supported})
        parts.append(json.loads(request.content)["messages"][1]["content"])
        return _reply(_THOUGHT + _ACTION)

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            with pytest.raises(ValueError, match="disabled"):
                await adapter.queue_director_instruction("Turn left")
        async with Lumine2Adapter(client=client, director_injection=True) as adapter:
            with pytest.raises(ValueError, match="advertise"):
                await adapter.queue_director_instruction("Turn left")
            supported = True
            await adapter.queue_director_instruction("Turn left")
            await adapter.infer("same prompt", frame)
            await adapter.infer("same prompt", frame)
    assert parts[0][1:] == [{"type": "text", "text": "Turn left"}]
    assert [part[0]["type"] for part in parts] == ["image_url", "image_url"]
    assert len(parts[1]) == 1


@pytest.mark.asyncio
async def test_payload_contains_only_current_prompt_and_rgb_jpeg(frame: NDArray[np.uint8]) -> None:
    frame[:, :, 0] = 255
    requests: list[httpx.Request] = []

    async def handler(request: httpx.Request) -> httpx.Response:
        requests.append(request)
        return _reply()

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            chunk = await adapter.infer("Find the door.", frame)
    assert chunk.slices[0].keys == {"W"}
    assert len(requests) == 1 and requests[0].method == "POST"
    assert requests[0].url.path == _ACTION_PATH
    payload = json.loads(requests[0].content)
    assert payload.keys() == {"messages", "max_tokens", "stream"}
    assert payload["stream"] is False
    messages = payload["messages"]
    assert len(messages) == 2
    assert messages[0] == {"role": "system", "content": "Find the door."}
    assert messages[1]["role"] == "user"
    assert len(messages[1]["content"]) == 1
    part = messages[1]["content"][0]
    assert part["type"] == "image_url"
    url = part["image_url"]["url"]
    assert url.startswith(_IMAGE_PREFIX)
    with Image.open(io.BytesIO(base64.b64decode(url.removeprefix(_IMAGE_PREFIX), validate=True))) as jpeg:
        assert jpeg.format == "JPEG"
        assert jpeg.size == (1280, 720)
        red, green, blue = np.asarray(jpeg)[0, 0]
        assert red > 245 and green < 10 and blue < 10


@pytest.mark.asyncio
@pytest.mark.parametrize("invalid", ["resolution", "dtype"])
async def test_invalid_capture_never_posts(invalid: str, frame: NDArray[np.uint8]) -> None:
    bad_frame = frame[:720] if invalid == "resolution" else frame.astype(np.float32)

    async def handler(request: httpx.Request) -> httpx.Response:
        pytest.fail(f"invalid frame reached {request.url.path}")

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            with pytest.raises(ValueError, match="1920x1080 RGB uint8"):
                await adapter.infer("task", bad_frame)  # type: ignore[arg-type]


@pytest.mark.asyncio
async def test_parallel_inferences_and_reset_do_not_trigger_server_409(frame: NDArray[np.uint8]) -> None:
    active = 0
    conflicts = 0
    accepted: list[str] = []

    async def handler(request: httpx.Request) -> httpx.Response:
        nonlocal active, conflicts
        if active:
            conflicts += 1
            return httpx.Response(409, json={"detail": "Model inference slot is busy"})
        active += 1
        try:
            path = request.url.path
            accepted.append(path)
            await asyncio.sleep(0.015)
            if path == "/reset":
                return httpx.Response(200, json={"status": "ok"})
            assert path == _ACTION_PATH
            return _reply()
        finally:
            active -= 1

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            result = await asyncio.gather(
                adapter.infer("task", frame),
                adapter.infer("task", frame),
                adapter.reset(),
                adapter.infer("task", frame),
            )
            assert adapter.metrics.action_frames == 1
    assert result[2] is None
    assert conflicts == 0
    assert accepted == [_ACTION_PATH, _ACTION_PATH, "/reset", _ACTION_PATH]


@pytest.mark.asyncio
async def test_external_409_surfaces_without_replaying_the_turn(frame: NDArray[np.uint8]) -> None:
    requests = 0

    async def handler(request: httpx.Request) -> httpx.Response:
        nonlocal requests
        requests += 1
        return httpx.Response(409, json={"detail": "Model inference slot is busy"})

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            with pytest.raises(httpx.HTTPStatusError) as error:
                await adapter.infer("task", frame)
    assert error.value.response.status_code == 409
    assert requests == 1


@pytest.mark.asyncio
async def test_request_timeout_releases_the_client_slot(frame: NDArray[np.uint8]) -> None:
    start = asyncio.Event()
    ended = asyncio.Event()

    async def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/reset":
            return httpx.Response(200, json={"status": "ok"})
        start.set()
        try:
            await asyncio.Event().wait()
        finally:
            ended.set()
        raise AssertionError("unreachable")

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client, timeout_s=0.25) as adapter:
            with pytest.raises(TimeoutError):
                await adapter.infer("task", frame)
            assert start.is_set()
            await asyncio.wait_for(ended.wait(), timeout=0.5)
            await adapter.reset()


@pytest.mark.asyncio
async def test_cancelled_caller_leaves_sent_request_serialized(frame: NDArray[np.uint8]) -> None:
    accepted = asyncio.Event()
    finish = asyncio.Event()
    entered_reset = asyncio.Event()

    async def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/reset":
            entered_reset.set()
            return httpx.Response(200, json={"status": "ok"})
        accepted.set()
        await finish.wait()
        return _reply()

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client) as adapter:
            inference = asyncio.create_task(adapter.infer("task", frame))
            await asyncio.wait_for(accepted.wait(), timeout=1)
            inference.cancel()
            with pytest.raises(asyncio.CancelledError):
                await inference

            skipped = asyncio.create_task(adapter.reset())
            await asyncio.sleep(0)
            skipped.cancel()
            with pytest.raises(asyncio.CancelledError):
                await skipped

            reset = asyncio.create_task(adapter.reset())
            with pytest.raises(TimeoutError):
                await asyncio.wait_for(entered_reset.wait(), timeout=0.03)
            finish.set()
            await asyncio.wait_for(reset, timeout=1)
    assert entered_reset.is_set()


@pytest.mark.asyncio
async def test_health_reset_and_sash_estimate_follow_turn_boundaries(frame: NDArray[np.uint8]) -> None:
    replies = iter([_ACTION, _ACTION, _ACTION, _THOUGHT + _ACTION, _THOUGHT + _ACTION, _ACTION])
    reset_count = 0

    async def handler(request: httpx.Request) -> httpx.Response:
        nonlocal reset_count
        if request.url.path == "/health":
            assert request.method == "GET"
            return httpx.Response(200, json={"status": "ok", "busy": False, "engine": "cuda"})
        if request.url.path == "/reset":
            assert request.method == "POST"
            reset_count += 1
            return httpx.Response(200, json={"status": "ok", "kv_seq": 0, "cached_turns": 0})
        return _reply(next(replies))

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client, action_window_frames=3, reasoning_history_rounds=1) as adapter:
            health = await adapter.health()
            assert health.status == "ok" and health.engine == "cuda" and health.busy is False
            assert health.rtt_ms == adapter.metrics.rtt_ms
            for _ in range(3):
                await adapter.infer("task one", frame)
            assert adapter.metrics.action_frames == 2
            assert adapter.metrics.inference_ms is not None and adapter.metrics.inference_ms > 0
            assert adapter.metrics.server_inference_ms == 7.2

            for _ in range(2):
                await adapter.infer("task one", frame)
            assert adapter.metrics.reasoning_rounds == 1
            assert adapter.metrics.action_frames == 0

            await adapter.infer("task two", frame)
            assert adapter.metrics.reasoning_rounds == 0
            assert adapter.metrics.action_frames == 1
            assert reset_count == 0

            await adapter.reset()
            assert adapter.metrics.action_frames == adapter.metrics.reasoning_rounds == 0
            assert reset_count == 1
        assert not client.is_closed


class _HeldStream(httpx.AsyncByteStream):
    def __init__(self, sent_done: asyncio.Event, finish: asyncio.Event) -> None:
        self._sent_done = sent_done
        self._finish = finish

    async def __aiter__(self) -> AsyncIterator[bytes]:
        yield _sse(_THOUGHT)
        yield _sse(_ACTION[:25])
        yield _sse(_ACTION[25:])
        yield b"data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        yield b"data: [DONE]\n\n"
        self._sent_done.set()
        await self._finish.wait()


@pytest.mark.asyncio
async def test_sse_assembles_reply_and_keeps_lock_until_stream_drains(frame: NDArray[np.uint8]) -> None:
    sent_done = asyncio.Event()
    finish = asyncio.Event()
    entered_reset = asyncio.Event()

    async def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/reset":
            entered_reset.set()
            return httpx.Response(200, json={"status": "ok"})
        assert json.loads(request.content)["stream"] is True
        return httpx.Response(
            200, headers={"Content-Type": "text/event-stream; charset=utf-8"},
            stream=_HeldStream(sent_done, finish),
        )

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client, stream=True) as adapter:
            inference = asyncio.create_task(adapter.infer("task", frame))
            await asyncio.wait_for(sent_done.wait(), timeout=1)
            reset = asyncio.create_task(adapter.reset())
            with pytest.raises(TimeoutError):
                await asyncio.wait_for(entered_reset.wait(), timeout=0.03)
            finish.set()
            result, _ = await asyncio.gather(inference, reset)
            assert result.thought == "Find the door."
            assert adapter.metrics.action_frames == adapter.metrics.reasoning_rounds == 0


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "content",
    [
        _sse(_ACTION),
        b"data: {\"error\":{\"message\":\"server error\",\"code\":500}}\n\ndata: [DONE]\n\n",
    ],
    ids=["missing-done", "server-error"],
)
async def test_incomplete_or_failed_sse_is_rejected(content: bytes, frame: NDArray[np.uint8]) -> None:
    async def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, headers={"Content-Type": "text/event-stream"}, content=content)

    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        async with Lumine2Adapter(client=client, stream=True) as adapter:
            with pytest.raises(LumineProtocolError):
                await adapter.infer("task", frame)
