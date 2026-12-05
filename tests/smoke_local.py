"""Start the built console on loopback and exercise both Mock modes over real sockets."""

import json
import os
import re
import socket
import subprocess
import sys
from collections.abc import Callable
from pathlib import Path
from tempfile import TemporaryFile
from time import monotonic, sleep

import httpx
from websockets.sync.client import connect
from websockets.typing import Subprotocol

ROOT = Path(__file__).resolve().parents[1]
TASK = """version: 1
name: Local acceptance
cron: '0 9 * * *'
timezone: Asia/Shanghai
stages:
  - name: walk
    instruction: Walk forward
    timeout_s: 4
    watch: {thought_pattern: 沿测试场景前进}
  - name: return
    instruction: Return to the start
    timeout_s: 4
    watch: {thought_pattern: 沿测试场景前进}
"""


def wait_for(check: Callable[[], bool], timeout: float) -> None:
    end = monotonic() + timeout
    while not check():
        if monotonic() >= end:
            raise RuntimeError("Local acceptance operation did not finish")
        sleep(0.05)


def main() -> None:
    with socket.socket() as free_port:
        free_port.bind(("127.0.0.1", 0))
        port = free_port.getsockname()[1]
    origin = f"127.0.0.1:{port}"
    env = {**os.environ, "LUMINE_BACKEND": "mock", "LUMINE_MODE": "split", "LUMINE_API_TOKEN": "",
           "LUMINE_FRONTEND_DIR": str(ROOT / "frontend" / "dist")}
    logs = TemporaryFile(mode="w+", encoding="utf-8", errors="replace")
    process = subprocess.Popen(
        [sys.executable, "-m", "backend", "--host", "127.0.0.1", "--port", str(port)],
        cwd=ROOT, env=env, stdin=subprocess.DEVNULL, stdout=logs, stderr=subprocess.STDOUT,
        text=True, errors="replace", creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
    )
    try:
        with httpx.Client(base_url=f"http://{origin}", timeout=3, trust_env=False) as client:
            def ready() -> bool:
                if process.poll() is not None:
                    raise RuntimeError("The owned test server exited during startup")
                try:
                    return client.get("/api/health").is_success
                except httpx.TransportError:
                    return False

            wait_for(ready, 15)
            index = client.get("/").raise_for_status()
            assets = re.findall(r'(?:src|href)="(/assets/[^"]+)"', index.text)
            assert 'id="root"' in index.text and len(assets) >= 2
            for resource in assets:
                client.get(resource).raise_for_status()

            for mode in ("split", "linux"):
                client.post("/api/mode", json={"mode": mode, "backend": "mock"}).raise_for_status()
                with connect(f"ws://{origin}/api/ws", subprotocols=[Subprotocol("lumine")], open_timeout=4, proxy=None) as stream:
                    initial = json.loads(stream.recv(timeout=3))
                    assert initial["data"]["state"] == "IDLE" and initial["data"]["mode"] == mode
                    client.post("/api/control/start", json={"system_prompt": "Explore"}).raise_for_status()
                    for _ in range(25):
                        packet = json.loads(stream.recv(timeout=3))
                        if packet["type"] == "telemetry" and packet["data"]["keys"]:
                            break
                    else:
                        raise RuntimeError("No live action telemetry")
                    assert client.get("/api/preview").content.startswith(b"\xff\xd8")
                    client.post("/api/control/takeover").raise_for_status()
                    client.post("/api/input", json={"key": "D", "pressed": True}).raise_for_status()
                    assert client.get("/api/telemetry").json()["keys"] == ["D"]
                wait_for(lambda: client.get("/api/telemetry").json()["state"] == "EMERGENCY_STOP", 3)
                assert client.get("/api/telemetry").json()["keys"] == []
                client.post("/api/control/stop").raise_for_status()

                client.put("/api/tasks", json={"yaml": TASK}).raise_for_status()
                client.post("/api/tasks/run", json={}).raise_for_status()
                wait_for(lambda: client.get("/api/tasks/status").json()["state"] == "succeeded", 6)
                assert client.get("/api/tasks/status").json()["completed_stages"] == ["walk", "return"]
                assert client.post("/api/tasks/schedule", json={}).raise_for_status().json()["next_run_at"]
                assert client.post("/api/tasks/cancel").raise_for_status().json()["state"] == "cancelled"
                print(f"{mode}: production assets, REST, WebSocket, JPEG, takeover, fail-safe, stages and Cron passed")
    except Exception:
        logs.seek(0)
        print(logs.read(), file=sys.stderr)
        raise
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=6)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
        logs.close()


if __name__ == "__main__":
    main()
