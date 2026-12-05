import asyncio
import base64
import hmac
import json
from ipaddress import IPv4Address

import httpx
import pytest
from fastapi import FastAPI
from pydantic import SecretStr

from backend.credentials import CredentialStore, SSHCredentials
from backend.deployment import DeploymentJob, DeploymentService, PairPrepared
from core.provisioner import (
    LinuxContainerProvisioner,
    LinuxDeployConfig,
    LinuxDeploymentResult,
    LogSink,
    PairDescriptor,
    SSHConfig,
    SplitDeployConfig,
    SplitRemoteProvisioner,
)
from core.tunnel import TunnelEndpoint, TunnelKind, TunnelManager


DESCRIPTOR = PairDescriptor(
    version=1, easytier_ipv4=IPv4Address("10.144.144.2"), service_port=18080,
    cloudflared_url="https://valid-pair.trycloudflare.com", issued_at=1780000000,
)


class FakeSplit(SplitRemoteProvisioner):
    config: SplitDeployConfig | None = None
    ssh: SSHConfig | None = None

    def make_bootstrap_command(self, config: SplitDeployConfig) -> str:
        self.config = config
        return "bash -c mock-bootstrap"

    async def deploy(self, ssh: SSHConfig, config: SplitDeployConfig, *, on_log: LogSink | None = None) -> PairDescriptor:
        self.ssh, self.config = ssh, config
        if on_log is not None:
            await on_log("GPU preflight passed")
            assert ssh.password is not None and config.hf_token is not None
            await on_log(f"private {ssh.password.get_secret_value()} {config.hf_token.get_secret_value()}")
        return DESCRIPTOR


class FakeLinux(LinuxContainerProvisioner):
    def __init__(self) -> None:
        self.started = asyncio.Event()
        self.proceed = asyncio.Event()

    async def deploy(
        self, ssh: SSHConfig, config: LinuxDeployConfig, *, on_log: LogSink | None = None,
    ) -> LinuxDeploymentResult:
        assert ssh.host == "linux.example" and config.webui_port == 8333
        assert config.bootstrap_token is not None
        self.started.set()
        await self.proceed.wait()
        if on_log is not None:
            await on_log(f"Auth token {config.bootstrap_token.get_secret_value()}")
        return LinuxDeploymentResult(webui_url="http://linux.example:8333", bootstrap_token=config.bootstrap_token)


class Vault:
    def __init__(self) -> None:
        self.stored: dict[tuple[str, str], str] = {}

    def get_password(self, service: str, username: str) -> str | None:
        return self.stored.get((service, username))

    def set_password(self, service: str, username: str, password: str) -> None:
        self.stored[service, username] = password

    def delete_password(self, service: str, username: str) -> None:
        del self.stored[service, username]


async def _attach(manager: TunnelManager, token: SecretStr) -> TunnelEndpoint:
    return TunnelEndpoint(provider=TunnelKind.CLOUDFLARED, base_url="https://valid-pair.trycloudflare.com", rtt_ms=18.5)


def _client(service: DeploymentService) -> httpx.AsyncClient:
    app = FastAPI()
    app.include_router(service.router)
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://testserver")


async def _wait_job(client: httpx.AsyncClient, job_id: str) -> DeploymentJob:
    async with asyncio.timeout(2):
        while True:
            response = await client.get(f"/api/deploy/{job_id}")
            assert response.headers["Cache-Control"] == "no-store"
            job = DeploymentJob.model_validate(response.json())
            if job.state in {"succeeded", "failed"}:
                return job
            await asyncio.sleep(0.002)


def _descriptor(token: SecretStr) -> tuple[str, str]:
    raw = json.dumps(DESCRIPTOR.model_dump(mode="json"), separators=(",", ":")).encode()
    return base64.urlsafe_b64encode(raw).decode(), hmac.digest(
        token.get_secret_value().encode(), b"lumine-pilot-pair-v1\0" + raw, "sha256"
    ).hex()


@pytest.mark.asyncio
async def test_split_deployment_reuses_vault_credentials_and_sanitizes_logs() -> None:
    vault = CredentialStore(Vault())
    vault.save("remote", SSHCredentials(password=SecretStr("recorded-password")))
    split = FakeSplit()
    service = DeploymentService(_attach, split=split, credentials=vault)
    try:
        async with _client(service) as client:
            response = await client.post("/api/deploy/split", json={
                "host": "gpu.example", "port": 2222, "credential_ref": "remote",
                "private_key": "private/key/path", "remember_credentials": True,
                "model_path": "/models/lumine", "hf_token": "hf_private_secret",
            })
            assert response.status_code == 202
            job = await _wait_job(client, response.json()["id"])
            assert job.state == "succeeded" and job.webui_url is None
            assert "private [redacted] [redacted]" in job.logs
            assert "Inference tunnel ready on cloudflared, RTT 18.5 ms" in job.logs
            assert service.snapshots() == [job]
            assert split.ssh is not None and split.ssh.port == 2222
            assert split.config is not None and split.config.model_dir == "/models/lumine"
            assert vault.load("remote") == SSHCredentials(
                password=SecretStr("recorded-password"), private_key=SecretStr("private/key/path")
            )
    finally:
        await service.close()


@pytest.mark.asyncio
async def test_linux_job_prevents_overlap_and_returns_handoff_fragment() -> None:
    linux = FakeLinux()
    service = DeploymentService(_attach, linux=linux)
    try:
        async with _client(service) as client:
            data = {"host": "linux.example", "webui_port": 8333}
            response = await client.post("/api/deploy/linux", json=data)
            assert response.status_code == 202
            await asyncio.wait_for(linux.started.wait(), timeout=2)
            duplicate = await client.post("/api/deploy/linux", json=data)
            assert duplicate.status_code == 409
            linux.proceed.set()
            job = await _wait_job(client, response.json()["id"])
            assert job.state == "succeeded"
            assert job.webui_url is not None and job.webui_url.startswith("http://linux.example:8333#token=")
            assert job.logs == ("Auth token [redacted]",)
    finally:
        await service.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("callback", [False, True])
async def test_pairing_verifies_signatures_before_consuming_each_pair(callback: bool) -> None:
    split = FakeSplit()
    service = DeploymentService(
        _attach, split=split, callback_base_url="https://pair.example" if callback else None,
    )
    try:
        async with _client(service) as client:
            prepared = await client.post("/api/pair/prepare", json={"local_port": 19000})
            assert prepared.status_code == 201 and prepared.headers["Cache-Control"] == "no-store"
            pair = PairPrepared.model_validate(prepared.json())
            assert pair.command == "bash -c mock-bootstrap"
            assert split.config is not None
            if callback:
                assert split.config.pairing.callback_url == f"https://pair.example/api/pair/callback/{pair.pair_id}"
            payload, signature = _descriptor(split.config.pairing.pair_token)

            async def submit(mac: str) -> httpx.Response:
                if callback:
                    return await client.post(f"/api/pair/callback/{pair.pair_id}", json={
                        "payload": payload, "signature": mac,
                    })
                return await client.post("/api/pair/complete", json={
                    "pair_id": pair.pair_id, "descriptor": f"LUMINE_PAIR {payload} {mac}",
                })

            assert (await submit("0" * 64)).status_code == 422
            accepted = await submit(signature)
            assert accepted.status_code == 202
            assert (await submit(signature)).status_code == 404
            assert (await _wait_job(client, accepted.json()["id"])).state == "succeeded"
    finally:
        await service.close()
