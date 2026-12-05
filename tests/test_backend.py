from time import monotonic, sleep

import httpx
from fastapi.testclient import TestClient
from pydantic import SecretStr
from starlette.testclient import WebSocketTestSession

from backend.app import create_app
from backend.control import ModeSelection
from backend.webrtc import WhepProxy

_MOCK_TASK = """version: 1
name: Mock acceptance
cron: '0 9 * * *'
timezone: Asia/Shanghai
stages:
  - name: step one
    instruction: Walk forward
    timeout_s: 3
    watch:
      thought_pattern: 沿测试场景前进
  - name: step two
    instruction: Return to the start
    timeout_s: 3
    watch:
      thought_pattern: 沿测试场景前进
"""


def _read_telemetry(socket: WebSocketTestSession, *, state: str | None = None) -> dict[str, object]:
    while True:
        event = socket.receive_json()
        if event["type"] == "telemetry" and (state is None or event["data"]["state"] == state):
            return dict(event["data"])


def test_mock_console_control_preview_and_websocket_disconnect() -> None:
    with TestClient(create_app(selection=ModeSelection(mode="split", backend="mock")), base_url="http://localhost") as client:
        assert client.get("/api/health", headers={"Host": "outside.example"}).status_code == 403
        assert client.get("/api/health").json() == {"status": "ok", "mode": "split"}
        assert client.get("/api/preflight").json()["checks"][0]["passed"]
        with client.websocket_connect("ws://localhost/api/ws", subprotocols=["lumine"]) as socket:
            assert socket.accepted_subprotocol == "lumine"
            assert _read_telemetry(socket)["state"] == "IDLE"
            assert client.post("/api/director", json={"instruction": "Follow marker"}).status_code == 204
            assert client.post("/api/control/start", json={"system_prompt": "Explore"}).status_code == 200
            while (status := _read_telemetry(socket, state="RUNNING"))["thought"] is None:
                continue
            assert status["thought"] == "Follow marker"
            assert client.get("/api/preview").content.startswith(b"\xff\xd8")
            assert client.post("/api/control/takeover").json()["state"] == "MANUAL_TAKEOVER"
            assert client.post("/api/input", json={"key": "D", "pressed": True, "dx": 4}).status_code == 204
            assert client.get("/api/telemetry").json()["keys"] == ["D"]

        deadline = monotonic() + 2
        while (result := client.get("/api/telemetry").json())["state"] != "EMERGENCY_STOP":
            assert monotonic() < deadline
            sleep(0.01)
        assert result["keys"] == []
        assert client.post("/api/control/stop").json()["state"] == "IDLE"
        assert client.post("/api/mode", json={"mode": "linux", "backend": "mock"}).json()["mode"] == "linux"


def test_bearer_configuration_rejection_and_secret_safe_validation() -> None:
    headers = {"Authorization": "Bearer test-token"}
    with TestClient(create_app(api_token=SecretStr("test-token"))) as client:
        assert client.get("/api/telemetry").status_code == 401
        assert client.get("/api/telemetry", headers={**headers, "Origin": "https://other.example"}).status_code == 403
        response = client.post("/api/mode", headers=headers, json={"mode": "bad", "model_token": "not-to-log"})
        assert response.status_code == 422
        assert "not-to-log" not in response.text
        assert client.put("/api/tasks", headers=headers, json={"yaml": "stages: ["}).status_code == 422
        assert client.put("/api/tasks", headers=headers, json={"yaml": _MOCK_TASK}).status_code == 200
        assert client.get("/api/tasks", headers=headers).json()["yaml"] == _MOCK_TASK
        with client.websocket_connect("/api/ws", subprotocols=["lumine", "token.test-token"]) as socket:
            assert _read_telemetry(socket)["hud_visible"] is None
            assert client.put("/api/hud", headers=headers, json={"visible": True}).status_code == 200
            assert _read_telemetry(socket)["hud_visible"] is True


def test_webrtc_offer_and_session_url_are_proxied() -> None:
    requests: list[tuple[str, str]] = []

    async def server(request: httpx.Request) -> httpx.Response:
        requests.append((request.method, request.url.path))
        if request.method == "POST":
            assert request.headers["content-type"] == "application/sdp"
            return httpx.Response(201, content=b"SDP", headers={"Location": "/game/whep/remote-session"})
        return httpx.Response(204)

    media = WhepProxy("http://media.local/game/whep", httpx.AsyncClient(transport=httpx.MockTransport(server)))
    with TestClient(create_app(whep=media), base_url="http://localhost") as client:
        response = client.post("/api/webrtc/whep", content="v=0\r\n")
        assert response.status_code == 201 and response.content == b"SDP"
        assert response.headers["location"].startswith("/api/webrtc/")
        assert client.delete(response.headers["location"]).status_code == 204
    assert requests == [("POST", "/game/whep"), ("DELETE", "/game/whep/remote-session")]


def test_queue_runs_two_real_mock_stages_and_registers_cron() -> None:
    with TestClient(create_app(selection=ModeSelection(mode="linux", backend="mock")), base_url="http://localhost") as client:
        assert client.put("/api/tasks", json={"yaml": _MOCK_TASK}).status_code == 200
        assert client.post("/api/tasks/run", json={}).status_code == 202
        deadline = monotonic() + 5
        while (task := client.get("/api/tasks/status").json())["state"] not in {"succeeded", "failed"}:
            assert monotonic() < deadline
            sleep(0.02)
        assert task["state"] == "succeeded" and task["completed_stages"] == ["step one", "step two"]
        assert client.get("/api/telemetry").json()["state"] == "IDLE"
        scheduled = client.post("/api/tasks/schedule", json={})
        assert scheduled.status_code == 202 and scheduled.json()["next_run_at"]
        assert client.post("/api/tasks/cancel").json()["state"] == "cancelled"
