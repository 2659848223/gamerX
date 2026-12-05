from __future__ import annotations

import ast
import json
import shlex
import tarfile
from collections.abc import AsyncIterator
from pathlib import Path
from types import SimpleNamespace

import pytest
from pydantic import SecretStr, ValidationError

import core.provisioner.linux_container_ssh as linux
from core.provisioner import LinuxContainerProvisioner, LinuxDeployConfig, LinuxPreflightReport, SSHConfig
from core.provisioner.base import ProvisionError

TOKEN = "deploy-private-token_" * 2
RELEASE = "/home/dev/.local/share/lumine-pilot/linux/release.123ABCxy"
GPU_REPORT = {
    "linux": True,
    "architecture": "x86_64",
    "gpu": [{
        "index": 0,
        "name": "NVIDIA test GPU",
        "compute_capability": "12.0",
        "memory_mib": 24 * 1024,
        "driver_version": "590.1",
    }],
    "docker": True,
    "compose": True,
    "nvidia_runtime": True,
    "uinput": True,
    "privileged": True,
    "required_tools": True,
}


class FakeSSH:
    def __init__(self, *, gpu_report: dict[str, object] | None = None, exit_status: int = 0) -> None:
        self.gpu_report = gpu_report or GPU_REPORT
        self.exit_status = exit_status
        self.commands: list[str] = []
        self.archive_members: list[str] = []
        self.input_written: list[str] = []
        self.closed_input = False

    async def __aenter__(self) -> FakeSSH:
        return self

    async def __aexit__(self, *_: object) -> None:
        return None

    async def run(self, command: str, *, timeout: float) -> SimpleNamespace:
        self.commands.append(command)
        stdout = (
            linux._PREFLIGHT_MARKER + json.dumps(self.gpu_report)
            if "nvidia-smi" in command else RELEASE
        )
        stdout = "SSH banner\n" + stdout + "\n"
        return SimpleNamespace(exit_status=0, stdout=stdout)

    def start_sftp_client(self) -> FakeSSH:
        return self

    async def put(self, source: Path, target: str) -> None:
        assert target == RELEASE + "/payload.tar.gz"
        with tarfile.open(source) as archive:
            self.archive_members.extend(archive.getnames())

    def create_process(self, command: str, *, stderr: int) -> FakeSSH:
        self.commands.append(command)
        return self

    @property
    def stdin(self) -> FakeSSH:
        return self

    def write(self, value: str) -> None:
        self.input_written.append(value)

    def write_eof(self) -> None:
        self.closed_input = True

    @property
    async def stdout(self) -> AsyncIterator[str]:
        yield f"sensitive process output {TOKEN}\n"
        if self.exit_status == 0:
            yield "[4/4] Checking authenticated Linux WebUI health\n"

    async def wait(self) -> SimpleNamespace:
        return SimpleNamespace(exit_status=self.exit_status)


def _repo(root: Path) -> Path:
    files = {
        "pyproject.toml": "[project]",
        ".dockerignore": "node_modules",
        "deploy/linux-single-gpu/docker-compose.yml": "services: {}",
        "deploy/linux-single-gpu/up.sh": "#!/bin/bash",
        "deploy/linux-single-gpu/udev.rules": "Rule",
        "patches/server_director_inject.patch": "director patch",
        "patches/local-experiment.patch": TOKEN,
        "core/__init__.py": "",
        "frontend/src/App.tsx": "export default App",
        "frontend/package-lock.json": "{}",
        "frontend/.env": TOKEN,
        "frontend/.npmrc": TOKEN,
        "frontend/node_modules/internal/secret.json": TOKEN,
        "frontend/src/secrets/api.json": TOKEN,
        "frontend/dist/index.html": TOKEN,
        "backend/token.pem": TOKEN,
        "deploy/linux-single-gpu/.uinput.env": TOKEN,
        "deploy/colab/bootstrap_pair.sh": TOKEN,
        "SPEC-copy.md": TOKEN,
        ".venv/secret.py": TOKEN,
    }
    for name, content in files.items():
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
    return root


@pytest.mark.asyncio
async def test_four_step_linux_deployment_keeps_credentials_out_of_archive_and_argv(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    connection = FakeSSH()

    async def connect(ssh: SSHConfig) -> FakeSSH:
        assert ssh.host == "192.0.2.33"
        return connection

    monkeypatch.setattr(linux, "connect_ssh", connect)
    logs: list[str] = []

    async def log(message: str) -> None:
        logs.append(message)

    result = await LinuxContainerProvisioner(_repo(tmp_path)).deploy(
        SSHConfig(host="192.0.2.33"),
        LinuxDeployConfig(
            model_path="/srv/model dir", webui_host="2001:db8::2", webui_port=9898,
            project_name="lumine-test", director_inject=True, bootstrap_token=SecretStr(TOKEN),
        ),
        on_log=log,
    )

    assert result.webui_url == "http://[2001:db8::2]:9898"
    assert result.bootstrap_token.get_secret_value() == TOKEN
    assert TOKEN not in repr(result)
    assert connection.input_written == [TOKEN + "\n"] and connection.closed_input
    assert [line[:5] for line in logs if line.startswith("[")] == ["[1/4]", "[2/4]", "[3/4]", "[4/4]"]
    assert "sensitive process output [redacted]" in logs
    argv = shlex.split(connection.commands[-1])
    assert argv[:2] == ["bash", "-c"] and len(argv) == 3
    assert "LUMINE_WEBUI_PORT=9898" in argv[2]
    assert "LUMINE_WEBRTC_HOSTS=2001:db8::2" in argv[2]
    assert "LUMINE_MODEL_DIR='/srv/model dir'" in argv[2]
    assert "LUMINE_MAX_LEN=65536" in argv[2]
    assert "LUMINE_DIRECTOR_INJECT=1" in argv[2]
    assert "bash deploy/linux-single-gpu/up.sh" in argv[2]
    assert "/api/health" in argv[2]
    assert TOKEN not in "\n".join(connection.commands)
    assert set(connection.archive_members) == {
        "pyproject.toml", ".dockerignore", "deploy/linux-single-gpu/docker-compose.yml",
        "deploy/linux-single-gpu/up.sh", "deploy/linux-single-gpu/udev.rules", "core/__init__.py",
        "frontend/src/App.tsx", "frontend/package-lock.json", "patches/server_director_inject.patch",
    }


@pytest.mark.asyncio
async def test_preflight_failure_leaves_remote_files_and_containers_alone(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    connection = FakeSSH(gpu_report={**GPU_REPORT, "gpu": [], "uinput": False})

    async def connect(ssh: SSHConfig) -> FakeSSH:
        return connection

    monkeypatch.setattr(linux, "connect_ssh", connect)
    with pytest.raises(ProvisionError, match="uinput kernel device"):
        await LinuxContainerProvisioner(tmp_path).deploy(SSHConfig(host="gpu.example"), LinuxDeployConfig())
    assert len(connection.commands) == 1
    assert connection.archive_members == []


@pytest.mark.asyncio
async def test_deployment_requires_successful_process_exit(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    connection = FakeSSH(exit_status=9)

    async def connect(ssh: SSHConfig) -> FakeSSH:
        return connection

    monkeypatch.setattr(linux, "connect_ssh", connect)
    with pytest.raises(ProvisionError, match="exit status 9"):
        await LinuxContainerProvisioner(_repo(tmp_path)).deploy(
            SSHConfig(host="gpu.example"), LinuxDeployConfig(bootstrap_token=SecretStr(TOKEN)),
        )


def test_models_validate_host_and_shell_fields() -> None:
    assert LinuxPreflightReport.model_validate(GPU_REPORT).ready
    assert not LinuxPreflightReport.model_validate({**GPU_REPORT, "architecture": "aarch64"}).ready
    for config in (
        {"install_root": "~/../other"}, {"model_path": "relative"}, {"webui_host": "host:123"},
        {"project_name": "$(bad)"}, {"bootstrap_token": SecretStr("short")},
    ):
        with pytest.raises(ValidationError):
            LinuxDeployConfig.model_validate(config)


def test_remote_python_source_parses() -> None:
    ast.parse(linux._PREFLIGHT)
    ast.parse(linux._CHECK_HEALTH)
