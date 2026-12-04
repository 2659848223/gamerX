import asyncio
import json

import httpx
import pytest

from core.agent import Lumine2Adapter
from core.orchestrator import ControlLoop, ControlState
from core.protocol import SLICE_COUNT, ActionSlice
from core.sandbox import MockSandbox


class ObservedSandbox(MockSandbox):
    def __init__(self) -> None:
        super().__init__()
        self.first_chunk = asyncio.Event()
        self.slice_count = 0

    async def execute_action_slice(self, action: ActionSlice) -> None:
        await super().execute_action_slice(action)
        self.slice_count += 1
        if self.slice_count == SLICE_COUNT:
            self.first_chunk.set()


@pytest.mark.asyncio
async def test_http_inference_controls_mock_and_releases_on_server_error() -> None:
    sandbox = ObservedSandbox()
    prompt = "Follow the trail."
    thought = "The trail turns right."
    text = (
        f"<|thought_start|>{thought}<|thought_end|>"
        "<|action_start|>13 -7 0<|action_sep|> W LB<|action_sep|> W LB"
        "<|action_sep|> W<|action_sep|> W<|action_sep|> W<|action_sep|> W<|action_end|>"
    )
    requests: list[httpx.Request] = []

    async def inference_server(request: httpx.Request) -> httpx.Response:
        requests.append(request)
        if len(requests) == 1:
            return httpx.Response(200, json={"choices": [{"message": {"content": text}}]})
        await sandbox.first_chunk.wait()
        return httpx.Response(503)

    async with (
        httpx.AsyncClient(transport=httpx.MockTransport(inference_server)) as client,
        Lumine2Adapter(client=client) as adapter,
    ):
        controller = ControlLoop(sandbox, adapter)
        await controller.start(prompt)
        try:
            async with asyncio.timeout(3):
                while controller.state is ControlState.RUNNING:
                    await asyncio.sleep(0.005)
                while sandbox.held_keys:
                    await asyncio.sleep(0.005)

            assert controller.state is ControlState.EMERGENCY_STOP
            assert controller.last_error is not None
            assert controller.last_action is not None
            assert controller.last_action.thought == thought

            assert [request.url.path for request in requests] == ["/v1/chat/completions"] * 2
            for request in requests:
                messages = json.loads(request.content)["messages"]
                assert len(messages) == 2
                assert messages[0] == {"role": "system", "content": prompt}
                assert messages[1]["content"][0]["image_url"]["url"].startswith(
                    "data:image/jpeg;base64,"
                )

            slices = [event for event in sandbox.events if event.kind == "slice"]
            assert len(slices) == SLICE_COUNT
            assert slices[0].pressed == {"W", "LB"}
            assert not slices[1].pressed
            assert slices[2].released == {"LB"}
            assert slices[-1].keys == {"W"}
            assert sum(event.dx for event in slices) == 13
            assert sum(event.dy for event in slices) == -7
            assert any(
                event.kind == "release" and "W" in event.released for event in sandbox.events
            )
            assert not sandbox.held_keys
        finally:
            await controller.stop()
