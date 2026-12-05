"""FastAPI application for both Lumine Pilot control modes."""

import asyncio
import hmac
import os
import re
from collections.abc import AsyncIterator, Awaitable, Callable
from contextlib import asynccontextmanager
from pathlib import Path
from urllib.parse import urlsplit

import httpx
from fastapi import FastAPI, HTTPException, Request, Response, WebSocket, WebSocketDisconnect
from fastapi.exceptions import RequestValidationError
from fastapi.responses import FileResponse, JSONResponse
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel, Field, SecretStr

from core.agent import Lumine2Adapter
from core.orchestrator import ControlState, ControlStateError
from core.orchestrator.task_runner import TaskBusyError, TaskStatus, parse_task_queue
from core.protocol import SLICE_SECONDS
from core.sandbox import ManualInputEvent, PreflightReport

from .control import ControlHub, Driver, Mode, ModeSelection
from .deployment import DeploymentService
from .webrtc import WhepProxy

_CALLBACK = re.compile(r"/api/pair/callback/[a-zA-Z0-9_-]{1,100}\Z")


class StartRequest(BaseModel):
    system_prompt: str = Field(min_length=1, max_length=65536)


class HudRequest(BaseModel):
    visible: bool


class TaskDocument(BaseModel):
    yaml: str = Field(default="", max_length=65536)


class TaskChoice(BaseModel):
    name: str | None = Field(default=None, max_length=96)


class DirectorRequest(BaseModel):
    instruction: str = Field(min_length=1, max_length=2000)


def selection_from_env() -> ModeSelection:
    mode: Mode = "linux" if os.environ.get("LUMINE_MODE") == "linux" else "split"
    backend: Driver = "native" if os.environ.get("LUMINE_BACKEND", "native" if mode == "linux" else "mock") == "native" else "mock"
    return ModeSelection(mode=mode, backend=backend, model_url=os.environ.get("LUMINE_MODEL_URL"))


def _valid_origin(origin: str | None, host: str | None) -> bool:
    if origin is None:
        return True
    try:
        parsed = urlsplit(origin)
        return parsed.scheme in {"http", "https"} and parsed.netloc == host
    except ValueError:
        return False


def _local_host(host: str | None) -> bool:
    try:
        return urlsplit(f"//{host or ''}").hostname in {"127.0.0.1", "localhost", "::1"}
    except ValueError:
        return False


def _authorized(value: str | None, token: str) -> bool:
    return value is not None and hmac.compare_digest(value.encode(), token.encode())


def create_app(
    *, selection: ModeSelection | None = None, api_token: SecretStr | None = None,
    static_root: Path | None = None, whep: WhepProxy | None = None,
) -> FastAPI:
    hub = ControlHub(selection or selection_from_env())
    deployment = DeploymentService(hub.connect_tunnel, callback_base_url=os.environ.get("LUMINE_PAIR_CALLBACK_BASE_URL"))
    media = whep or WhepProxy(os.environ.get("LUMINE_WEBRTC_WHEP_URL"))
    token = api_token.get_secret_value() if api_token else os.environ.get("LUMINE_API_TOKEN", "")

    async def measure_health() -> None:
        while True:
            await asyncio.sleep(1)
            if hub.control.state is ControlState.RUNNING and isinstance(hub.agent, Lumine2Adapter):
                try:
                    await hub.agent.health()
                except (httpx.HTTPError, RuntimeError, TimeoutError, ValueError):
                    continue

    @asynccontextmanager
    async def lifespan(_: FastAPI) -> AsyncIterator[None]:
        metrics = asyncio.create_task(measure_health())
        try:
            yield
        finally:
            metrics.cancel()
            try:
                await hub.on_disconnect()
            finally:
                await asyncio.gather(metrics, return_exceptions=True)
                try:
                    await deployment.close()
                finally:
                    try:
                        await hub.close()
                    finally:
                        await media.close()

    app = FastAPI(title="Lumine Pilot", docs_url=None, redoc_url=None, openapi_url=None, lifespan=lifespan)
    app.state.hub = hub

    @app.middleware("http")
    async def authorize(request: Request, call_next: Callable[[Request], Awaitable[Response]]) -> Response:
        path = request.url.path
        callback = request.method == "POST" and _CALLBACK.fullmatch(path)
        if path.startswith("/api/") and not callback:
            host = request.headers.get("host")
            if (not token and not _local_host(host)) or not _valid_origin(request.headers.get("origin"), host):
                return JSONResponse({"detail": "Untrusted browser origin"}, status_code=403)
            if token and not _authorized(request.headers.get("authorization"), "Bearer " + token):
                return JSONResponse({"detail": "A valid access token is required"}, status_code=401)
        return await call_next(request)

    @app.exception_handler(RequestValidationError)
    async def validation_error(_: Request, error: RequestValidationError) -> JSONResponse:
        return JSONResponse({"detail": "Invalid request parameters", "fields": [item["loc"] for item in error.errors()]}, status_code=422)

    @app.exception_handler(ControlStateError)
    async def state_error(_: Request, error: ControlStateError) -> JSONResponse:
        return JSONResponse({"detail": str(error)}, status_code=409)

    @app.get("/api/health")
    async def health() -> dict[str, str]:
        return {"status": "ok", "mode": hub.selection.mode}

    @app.get("/api/telemetry")
    async def telemetry() -> dict[str, object]:
        return hub.telemetry()

    @app.post("/api/mode")
    async def mode(body: ModeSelection) -> dict[str, object]:
        try:
            await hub.switch(body)
        except ValueError as error:
            raise HTTPException(422, "Invalid mode configuration") from error
        return hub.telemetry()

    @app.get("/api/preflight")
    async def preflight() -> PreflightReport:
        return await hub.sandbox.preflight_check()

    @app.post("/api/control/start")
    async def start(body: StartRequest) -> dict[str, object]:
        try:
            await hub.start(body.system_prompt)
        except ControlStateError:
            raise
        except (OSError, RuntimeError, ValueError, httpx.HTTPError) as error:
            raise HTTPException(503, "Game capture or inference is unavailable. Check preflight and model health.") from error
        return hub.telemetry()

    @app.post("/api/control/{operation}")
    async def operation(operation: str) -> dict[str, object]:
        actions = {"pause": hub.control.pause, "resume": hub.control.resume,
                   "takeover": hub.control.take_over, "stop": hub.stop}
        action = actions.get(operation)
        if action is None:
            raise HTTPException(404, "Unknown control operation")
        await action()
        return hub.telemetry()

    @app.post("/api/emergency-stop")
    async def emergency() -> dict[str, object]:
        await hub.control.emergency_stop()
        return hub.telemetry()

    @app.post("/api/input", status_code=204)
    async def manual_input(body: ManualInputEvent) -> Response:
        await hub.control.inject_manual_event(body)
        return Response(status_code=204)

    @app.put("/api/hud")
    async def hud(body: HudRequest) -> dict[str, bool]:
        hub.hud_visible = body.visible
        return {"visible": body.visible}

    @app.get("/api/preview")
    async def preview() -> Response:
        frame = await hub.preview()
        if frame is None:
            return Response(status_code=204)
        return Response(frame, media_type="image/jpeg", headers={"Cache-Control": "no-store"})

    @app.get("/api/tasks")
    async def get_tasks() -> TaskDocument:
        return TaskDocument(yaml=hub.task_yaml)

    @app.put("/api/tasks")
    async def put_tasks(body: TaskDocument) -> TaskDocument:
        try:
            parse_task_queue(body.yaml)
        except ValueError as error:
            raise HTTPException(422, "Invalid task YAML. Check the name, stages, watcher and Cron expression.") from error
        hub.task_yaml = body.yaml
        return body

    @app.get("/api/tasks/status")
    async def task_status() -> TaskStatus:
        return hub.tasks.status

    @app.post("/api/tasks/{operation}", status_code=202)
    async def task_operation(operation: str, body: TaskChoice | None = None) -> TaskStatus:
        if operation == "cancel":
            return await hub.tasks.cancel()
        if operation not in {"run", "schedule"}:
            raise HTTPException(404, "Unknown task operation")
        try:
            tasks = parse_task_queue(hub.task_yaml)
            name = body.name if body is not None else None
            task = next((item for item in tasks if name is None or name == item.name), None)
            if task is None:
                raise HTTPException(404, "No matching task in the queue")
            return hub.tasks.start(task) if operation == "run" else hub.tasks.schedule(task)
        except TaskBusyError as error:
            raise HTTPException(409, str(error)) from error
        except ValueError as error:
            raise HTTPException(422, "Task queue or Cron configuration is invalid") from error

    @app.post("/api/director", status_code=204)
    async def director(body: DirectorRequest) -> Response:
        try:
            await hub.director(body.instruction)
        except ValueError as error:
            raise HTTPException(409, str(error)) from error
        except (httpx.HTTPError, TimeoutError) as error:
            raise HTTPException(502, "Could not check director support on the model server") from error
        return Response(status_code=204)

    @app.post("/api/webrtc/whep")
    async def offer(request: Request) -> Response:
        sdp = await request.body()
        if not sdp or len(sdp) > 65536:
            raise HTTPException(422, "Invalid SDP offer")
        try:
            await hub.start_media()
            answer, session = await media.offer(sdp)
        except (RuntimeError, OSError, httpx.HTTPError) as error:
            raise HTTPException(502, "Gamescope WebRTC source is unavailable") from error
        return Response(answer, status_code=201, media_type="application/sdp",
                        headers={"Location": f"/api/webrtc/{session}"})

    @app.delete("/api/webrtc/{session}", status_code=204)
    async def stop_webrtc(session: str) -> Response:
        await media.delete(session)
        return Response(status_code=204)

    @app.websocket("/api/ws")
    async def websocket(socket: WebSocket) -> None:
        protocols = socket.scope.get("subprotocols", [])
        host = socket.headers.get("host")
        if (not token and not _local_host(host)) or not _valid_origin(socket.headers.get("origin"), host) or (
            token and not any(_authorized(value, "token." + token) for value in protocols)
        ):
            await socket.close(1008)
            return
        await socket.accept(subprotocol="lumine" if "lumine" in protocols else None)

        async def receive() -> None:
            while (await socket.receive())["type"] != "websocket.disconnect":
                await asyncio.sleep(0)

        receiver = asyncio.create_task(receive())
        last_sent: dict[str, object] | None = None
        last_jobs: list[dict[str, object]] | None = None
        try:
            while not receiver.done():
                current = hub.telemetry()
                if current != last_sent:
                    await socket.send_json({"type": "telemetry", "data": current})
                    last_sent = current
                jobs = [job.model_dump(mode="json") for job in deployment.snapshots()]
                if jobs != last_jobs:
                    await socket.send_json({"type": "deployment", "data": jobs})
                    last_jobs = jobs
                await asyncio.wait({receiver}, timeout=SLICE_SECONDS)
        except (WebSocketDisconnect, OSError):
            return
        finally:
            receiver.cancel()
            try:
                await hub.on_disconnect()
            finally:
                await asyncio.gather(receiver, return_exceptions=True)

    app.include_router(deployment.router)
    root = static_root or Path(os.environ.get("LUMINE_FRONTEND_DIR", str(Path(__file__).resolve().parents[1] / "frontend" / "dist")))
    if root.is_dir() and (root / "index.html").is_file():
        app.mount("/", StaticFiles(directory=root, html=True), name="frontend")
    else:
        @app.get("/")
        async def index() -> JSONResponse:
            return JSONResponse({"status": "ok", "frontend": "Build the frontend with npm run build"})

    return app
