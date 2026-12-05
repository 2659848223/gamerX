"""Queued SSH deployment jobs and signed no-inbound pairing for the WebUI."""

import asyncio
import secrets
from collections import deque
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from pathlib import Path
from time import monotonic
from typing import Literal

from fastapi import APIRouter, HTTPException, Response
from pydantic import BaseModel, ConfigDict, Field, SecretStr, ValidationError, model_validator

from backend.credentials import CredentialStore, CredentialStoreError, SSHCredentials
from core.provisioner import (
    LinuxContainerProvisioner,
    LinuxDeployConfig,
    LogSink,
    PairConfig,
    PairDescriptor,
    ProvisionError,
    SSHConfig,
    SplitDeployConfig,
    SplitRemoteProvisioner,
    parse_pair_descriptor,
    verify_pair_descriptor,
)
from core.tunnel import (
    CloudflaredTunnel,
    EasyTierConfig,
    P2PUserspaceTunnel,
    TunnelEndpoint,
    TunnelError,
    TunnelManager,
    TunnelProvider,
)

type TunnelSink = Callable[[TunnelManager, SecretStr], Awaitable[TunnelEndpoint]]
type JobState = Literal["pending", "running", "succeeded", "failed"]
type Operation = Callable[[LogSink], Awaitable[str | None]]

_MAX_JOBS = 20
_MAX_PAIRS = 16
_PAIR_LIFETIME_S = 7200
_LOG_LINES = 120


class _Request(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)


class _SSHRequest(_Request):
    host: str = Field(min_length=1, max_length=253)
    port: int = Field(default=22, ge=1, le=65535)
    username: str | None = Field(default=None, max_length=128)
    known_hosts: Path | None = None
    password: SecretStr | None = Field(default=None, max_length=4096)
    private_key: SecretStr | None = Field(default=None, max_length=4096)
    passphrase: SecretStr | None = Field(default=None, max_length=4096)
    credential_ref: str | None = Field(default=None, pattern=r"^[A-Za-z0-9_.-]{1,80}$")
    remember_credentials: bool = False

    @model_validator(mode="after")
    def persistent_storage_requires_reference(self) -> "_SSHRequest":
        if self.remember_credentials and self.credential_ref is None:
            raise ValueError("Provide a credential reference to enable OS credential storage")
        return self


class PairRequest(_Request):
    model_path: str | None = Field(default=None, max_length=4096)
    model_repo: str = Field(default="LumineResearch/Lumine2", max_length=256)
    hf_endpoint: str | None = Field(default=None, max_length=2048)
    hf_token: SecretStr | None = Field(default=None, max_length=4096)
    max_len: int = Field(default=131072, ge=256)
    local_port: int = Field(default=18000, ge=1, le=65535)
    easytier_executable: str = Field(default="easytier-core", min_length=1, max_length=4096)

    def deployment(self, *, callback_url: str | None = None) -> SplitDeployConfig:
        try:
            return SplitDeployConfig(
                pairing=PairConfig(callback_url=callback_url), model_dir=self.model_path,
                hf_endpoint=self.hf_endpoint, hf_token=self.hf_token, model_repo=self.model_repo,
                max_len=self.max_len,
            )
        except ValidationError:
            raise HTTPException(422, "Invalid split deployment settings") from None


class SplitDeployRequest(_SSHRequest, PairRequest):
    """Split-mode model settings and the remote SSH connection."""


class LinuxDeployRequest(_SSHRequest):
    install_root: str = Field(default="~/.local/share/lumine-pilot/linux", max_length=4096)
    project_name: str = Field(default="lumine-pilot", max_length=64)
    model_path: str | None = Field(default=None, max_length=4096)
    webui_host: str | None = Field(default=None, max_length=253)
    webui_port: int = Field(default=8765, ge=1, le=65535)
    webrtc_hosts: tuple[str, ...] = Field(default=(), max_length=16)
    max_len: int | None = Field(default=None, ge=4096)
    director_inject: bool = False


class PairPrepared(BaseModel):
    pair_id: str
    command: str


class PairComplete(_Request):
    pair_id: str = Field(min_length=20, max_length=40)
    descriptor: str = Field(min_length=1, max_length=16000)


class PairCallback(_Request):
    payload: str = Field(min_length=1, max_length=12000)
    signature: str = Field(min_length=64, max_length=64)


class DeploymentJob(BaseModel):
    id: str
    state: JobState
    logs: tuple[str, ...]
    webui_url: str | None = None
    error: str | None = None


@dataclass(slots=True)
class _Job:
    id: str
    state: JobState = "pending"
    logs: deque[str] = field(default_factory=lambda: deque(maxlen=_LOG_LINES))
    webui_url: str | None = None
    error: str | None = None
    task: asyncio.Task[None] | None = None

    def snapshot(self) -> DeploymentJob:
        return DeploymentJob(
            id=self.id, state=self.state, logs=tuple(self.logs),
            webui_url=self.webui_url, error=self.error,
        )


@dataclass(slots=True)
class _Pair:
    config: PairConfig
    local_port: int
    executable: str
    expires_at: float


class DeploymentService:
    def __init__(
        self,
        on_tunnel: TunnelSink,
        *,
        split: SplitRemoteProvisioner | None = None,
        linux: LinuxContainerProvisioner | None = None,
        credentials: CredentialStore | None = None,
        callback_base_url: str | None = None,
    ) -> None:
        self._on_tunnel = on_tunnel
        self._split = split or SplitRemoteProvisioner()
        self._linux = linux or LinuxContainerProvisioner()
        self._credentials = credentials or CredentialStore()
        self._callback_base_url = callback_base_url
        self._jobs: dict[str, _Job] = {}
        self._pairs: dict[str, _Pair] = {}
        self.router = APIRouter(prefix="/api")
        self.router.add_api_route("/deploy/split", self.start_split, methods=["POST"], status_code=202)
        self.router.add_api_route("/deploy/linux", self.start_linux, methods=["POST"], status_code=202)
        self.router.add_api_route("/deploy/{job_id}", self.job, methods=["GET"])
        self.router.add_api_route("/pair/prepare", self.prepare_pair, methods=["POST"], status_code=201)
        self.router.add_api_route("/pair/complete", self.complete_pair, methods=["POST"], status_code=202)
        self.router.add_api_route("/pair/callback/{pair_id}", self.callback, methods=["POST"], status_code=202)

    def snapshots(self) -> list[DeploymentJob]:
        return [job.snapshot() for job in self._jobs.values()]

    async def close(self) -> None:
        tasks = [job.task for job in self._jobs.values() if job.task is not None and not job.task.done()]
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        self._pairs.clear()

    async def job(self, job_id: str, response: Response) -> DeploymentJob:
        if job_id not in self._jobs:
            raise HTTPException(404, "Unknown deployment job")
        response.headers["Cache-Control"] = "no-store"
        return self._jobs[job_id].snapshot()

    async def start_split(self, request: SplitDeployRequest) -> DeploymentJob:
        config = request.deployment()
        redactions = [config.hf_token, config.pairing.pair_token, config.pairing.room_secret]

        async def run(log: LogSink) -> None:
            ssh = await self._ssh(request)
            redactions.extend((ssh.password, ssh.client_key, ssh.passphrase))
            descriptor = await self._split.deploy(ssh, config, on_log=log)
            await self._attach(descriptor, config.pairing, request.local_port, request.easytier_executable, log)

        return self._launch(run, redactions)

    async def start_linux(self, request: LinuxDeployRequest) -> DeploymentJob:
        token = SecretStr(secrets.token_urlsafe(32))
        redactions: list[SecretStr | None] = [token]
        try:
            settings = request.model_dump(include={
                "install_root", "project_name", "model_path", "webui_host", "webui_port", "webrtc_hosts", "max_len",
                "director_inject",
            })
            config = LinuxDeployConfig.model_validate({**settings, "bootstrap_token": token})
        except ValidationError:
            raise HTTPException(422, "Invalid Linux deployment settings") from None

        async def run(log: LogSink) -> str:
            ssh = await self._ssh(request)
            redactions.extend((ssh.password, ssh.client_key, ssh.passphrase))
            result = await self._linux.deploy(ssh, config, on_log=log)
            return result.webui_url + "#token=" + result.bootstrap_token.get_secret_value()

        return self._launch(run, redactions)

    async def prepare_pair(self, request: PairRequest, response: Response) -> PairPrepared:
        self._clear_expired_pairs()
        if len(self._pairs) >= _MAX_PAIRS:
            raise HTTPException(429, "Too many unfinished pairing requests")
        pair_id = secrets.token_urlsafe(18)
        callback_url = (
            f"{self._callback_base_url.rstrip('/')}/api/pair/callback/{pair_id}"
            if self._callback_base_url is not None else None
        )
        config = request.deployment(callback_url=callback_url)
        command = self._split.make_bootstrap_command(config)
        self._pairs[pair_id] = _Pair(
            config.pairing, request.local_port, request.easytier_executable, monotonic() + _PAIR_LIFETIME_S
        )
        response.headers["Cache-Control"] = "no-store"
        return PairPrepared(pair_id=pair_id, command=command)

    async def complete_pair(self, request: PairComplete) -> DeploymentJob:
        pending = self._get_pair(request.pair_id)
        try:
            descriptor = parse_pair_descriptor(request.descriptor, pending.config.pair_token)
        except (ValueError, ProvisionError):
            raise HTTPException(422, "Pairing signature or descriptor is invalid") from None
        return self._consume_pair(request.pair_id, pending, descriptor)

    async def callback(self, pair_id: str, request: PairCallback) -> DeploymentJob:
        pending = self._get_pair(pair_id)
        try:
            descriptor = verify_pair_descriptor(request.payload, request.signature, pending.config.pair_token)
        except (ValueError, ProvisionError):
            raise HTTPException(422, "Pairing signature or descriptor is invalid") from None
        return self._consume_pair(pair_id, pending, descriptor)

    def _clear_expired_pairs(self) -> None:
        now = monotonic()
        for pair_id in tuple(self._pairs):
            if self._pairs[pair_id].expires_at <= now:
                del self._pairs[pair_id]

    def _get_pair(self, pair_id: str) -> _Pair:
        self._clear_expired_pairs()
        pending = self._pairs.get(pair_id)
        if pending is None:
            raise HTTPException(404, "Pairing request expired or was already completed")
        return pending

    def _consume_pair(self, pair_id: str, pending: _Pair, descriptor: PairDescriptor) -> DeploymentJob:
        async def run(log: LogSink) -> None:
            await self._attach(descriptor, pending.config, pending.local_port, pending.executable, log)

        job = self._launch(run, [pending.config.pair_token, pending.config.room_secret])
        del self._pairs[pair_id]
        return job

    async def _ssh(self, request: _SSHRequest) -> SSHConfig:
        reference = request.credential_ref
        saved = await asyncio.to_thread(self._credentials.load, reference) if reference is not None else None
        supplied = SSHCredentials(
            password=request.password or (saved.password if saved is not None else None),
            private_key=request.private_key or (saved.private_key if saved is not None else None),
            passphrase=request.passphrase or (saved.passphrase if saved is not None else None),
        )
        if request.remember_credentials and reference is not None:
            await asyncio.to_thread(self._credentials.save, reference, supplied)
        return SSHConfig(
            host=request.host, port=request.port, username=request.username, known_hosts=request.known_hosts,
            client_key=supplied.private_key, password=supplied.password, passphrase=supplied.passphrase,
        )

    async def _attach(
        self, descriptor: PairDescriptor, config: PairConfig, local_port: int,
        executable: str, log: LogSink,
    ) -> None:
        providers: list[TunnelProvider] = []
        if descriptor.easytier_ipv4 is not None:
            providers.append(P2PUserspaceTunnel(EasyTierConfig(
                network_name=config.room_name, network_secret=config.room_secret, peers=config.peers,
                remote_ipv4=descriptor.easytier_ipv4, remote_port=descriptor.service_port,
                local_port=local_port, executable=executable,
            )))
        if descriptor.cloudflared_url is not None:
            providers.append(CloudflaredTunnel(published_url=descriptor.cloudflared_url))
        if not providers:
            raise ProvisionError("Pairing response did not advertise an inference tunnel")
        manager = TunnelManager(*providers, bearer_token=config.pair_token)
        try:
            endpoint = await self._on_tunnel(manager, config.pair_token)
        except BaseException:
            await manager.disconnect()
            raise
        await log(f"Inference tunnel ready on {endpoint.provider.value}, RTT {endpoint.rtt_ms:.1f} ms")

    def _launch(self, operation: Operation, secrets_to_redact: list[SecretStr | None]) -> DeploymentJob:
        if any(job.state in {"pending", "running"} for job in self._jobs.values()):
            raise HTTPException(409, "A deployment is already running")
        if len(self._jobs) >= _MAX_JOBS:
            del self._jobs[next(iter(self._jobs))]
        job = _Job(secrets.token_urlsafe(18))
        self._jobs[job.id] = job
        job.task = asyncio.create_task(self._run(job, operation, secrets_to_redact), name=f"deployment:{job.id}")
        return job.snapshot()

    async def _run(self, job: _Job, operation: Operation, secrets_to_redact: list[SecretStr | None]) -> None:
        def redact(message: str) -> str:
            for secret in secrets_to_redact:
                if secret is not None and (value := secret.get_secret_value()):
                    message = message.replace(value, "[redacted]")
            return message[:1800]

        async def log(message: str) -> None:
            job.logs.append(redact(message))

        job.state = "running"
        try:
            job.webui_url = await operation(log)
        except asyncio.CancelledError:
            job.state, job.error = "failed", "Deployment cancelled"
            raise
        except (CredentialStoreError, ProvisionError, TunnelError) as exc:
            job.state, job.error = "failed", redact(str(exc))
        except Exception:
            job.state, job.error = "failed", "Deployment could not be completed"
        else:
            job.state = "succeeded"
