"""Provision the single-GPU Compose application over a verified SSH connection."""

import asyncio
import ipaddress
import re
import secrets
import shlex
import tarfile
import tempfile
from pathlib import Path, PurePosixPath

import asyncssh
from pydantic import BaseModel, ConfigDict, Field, SecretStr, field_validator

from core.provisioner.base import LogSink, ProvisionError, SSHConfig, connect_ssh
from core.provisioner.split_remote import RemoteGpu

_PREFLIGHT = """
import csv
import json
import os
import platform
import shutil
import subprocess


def run(*args):
    try:
        return subprocess.run(args, check=True, capture_output=True, text=True, timeout=25).stdout
    except (OSError, subprocess.SubprocessError):
        return None


facts = run('nvidia-smi', '--query-gpu=index,name,compute_cap,memory.total,driver_version',
            '--format=csv,noheader,nounits')
gpus = []
for row in csv.reader((facts or '').splitlines(), skipinitialspace=True):
    if len(row) == 5 and row[0].isdigit() and row[3].isdigit():
        gpus.append(dict(index=int(row[0]), name=row[1], compute_capability=row[2],
                         memory_mib=int(row[3]), driver_version=row[4]))

runtimes = run('docker', 'info', '--format', '{{json .Runtimes}}')
try:
    gpu_runtime = 'nvidia' in json.loads(runtimes or '{}')
except (ValueError, TypeError):
    gpu_runtime = False
modprobe = shutil.which('modprobe') or '/sbin/modprobe'
root = os.getuid() == 0
print('LUMINE_LINUX_PREFLIGHT ' + json.dumps(dict(
    linux=platform.system() == 'Linux', architecture=platform.machine(), gpu=gpus,
    docker=runtimes is not None,
    nvidia_runtime=gpu_runtime, compose=run('docker', 'compose', 'version') is not None,
    uinput=os.path.exists('/dev/uinput') or run(modprobe, '-n', 'uinput') is not None,
    privileged=root or run('sudo', '-n', 'true') is not None,
    required_tools=all(shutil.which(tool) for tool in ('bash', 'flock', 'tar', 'mktemp')),
)))
"""

_CHECK_HEALTH = """
import os
import sys
import time
import urllib.error
import urllib.request

port, timeout = sys.argv[1:]
url = 'http://127.0.0.1:' + port + '/api/health'
request = urllib.request.Request(url, headers={
    'Authorization': 'Bearer ' + os.environ['LUMINE_API_TOKEN'],
})


class RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), RejectRedirect())
deadline = time.monotonic() + float(timeout)
while (remaining := deadline - time.monotonic()) > 0:
    try:
        with opener.open(request, timeout=min(remaining, 4)) as reply:
            if reply.status == 200 and reply.geturl() == url:
                print('Linux WebUI HTTP health check passed', flush=True)
                raise SystemExit(0)
    except (OSError, urllib.error.URLError):
        time.sleep(min(1, max(0, deadline - time.monotonic())))
raise SystemExit('Timed out waiting for the authenticated Linux WebUI health endpoint')
"""

_SOURCE_TREES = ("backend", "configs/tasks", "core", "deploy/linux-single-gpu", "frontend")
_DIRECTOR_PATCH = "patches/server_director_inject.patch"
_EXPLICIT_FILES = ("pyproject.toml", ".dockerignore", _DIRECTOR_PATCH)
_PREFLIGHT_MARKER = "LUMINE_LINUX_PREFLIGHT "
_SOURCE_EXTENSIONS = frozenset({
    ".c", ".css", ".html", ".js", ".json", ".mjs", ".py", ".sh", ".svg", ".toml", ".ts",
    ".tsx", ".yaml", ".yml", ".rules", ".jpg", ".png", ".webp", ".woff2",
})
_EXCLUDED_DIRS = frozenset({"node_modules", "dist", "build", "__pycache__", "secrets"})
_PROJECT = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}\Z")
_TOKEN = re.compile(r"[A-Za-z0-9_-]{32,128}\Z")
_DEPLOY_ROOT = re.compile(r"/[^\r\n]+/release\.[A-Za-z0-9]{8}\Z")


def _check_remote_path(value: str, *, home_relative: bool = False) -> str:
    suffix = value[2:] if home_relative and value.startswith("~/") else value
    path = PurePosixPath(suffix)
    if (
        not suffix or value == "/" or (suffix == value and not path.is_absolute())
        or ".." in path.parts or any(ord(char) < 32 for char in value)
    ):
        raise ValueError("use a Linux absolute path or a supported home-relative path")
    return value


def _check_host(value: str) -> str:
    try:
        return str(ipaddress.ip_address(value))
    except ValueError:
        if re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.-]{0,252}", value) is None:
            raise ValueError("use a hostname or an IP address") from None
    return value


class LinuxDeployConfig(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    install_root: str = "~/.local/share/lumine-pilot/linux"
    project_name: str = "lumine-pilot"
    model_path: str | None = None
    webui_host: str | None = None
    webui_port: int = Field(default=8765, ge=1, le=65535)
    webrtc_hosts: tuple[str, ...] = ()
    max_len: int | None = Field(default=None, ge=4096)
    director_inject: bool = False
    bootstrap_token: SecretStr | None = None
    deployment_timeout_s: float = Field(default=3600, gt=0, allow_inf_nan=False)
    startup_timeout_s: float = Field(default=300, gt=0, allow_inf_nan=False)

    @field_validator("install_root")
    @classmethod
    def _root(cls, value: str) -> str:
        return _check_remote_path(value, home_relative=True)

    @field_validator("model_path")
    @classmethod
    def _model_path(cls, value: str | None) -> str | None:
        return _check_remote_path(value) if value is not None else None

    @field_validator("project_name")
    @classmethod
    def _project_name(cls, value: str) -> str:
        if _PROJECT.fullmatch(value) is None:
            raise ValueError("invalid Compose project name")
        return value

    @field_validator("webui_host")
    @classmethod
    def _webui_host(cls, value: str | None) -> str | None:
        return _check_host(value) if value is not None else None

    @field_validator("webrtc_hosts")
    @classmethod
    def _webrtc_hosts(cls, value: tuple[str, ...]) -> tuple[str, ...]:
        return tuple(_check_host(host) for host in value)

    @field_validator("bootstrap_token")
    @classmethod
    def _bootstrap_token(cls, value: SecretStr | None) -> SecretStr | None:
        if value is not None and _TOKEN.fullmatch(value.get_secret_value()) is None:
            raise ValueError("invalid WebUI authentication token")
        return value


class LinuxPreflightReport(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    linux: bool
    architecture: str
    gpu: tuple[RemoteGpu, ...]
    docker: bool
    compose: bool
    nvidia_runtime: bool
    uinput: bool
    privileged: bool
    required_tools: bool

    @property
    def failures(self) -> tuple[str, ...]:
        checks = (
            (self.linux, "Linux host required"),
            (self.architecture == "x86_64", "x86_64 host required for the Steam runtime"),
            (len(self.gpu) == 1, "one accessible NVIDIA GPU required"),
            (not self.gpu or all(gpu.supported_architecture for gpu in self.gpu),
             "Lumine 2 requires a supported NVIDIA compute capability"),
            (self.docker and self.compose, "Docker daemon and Compose plugin required"),
            (self.nvidia_runtime, "Docker NVIDIA runtime required"),
            (self.uinput, "uinput kernel device or loadable module required"),
            (self.privileged, "host input setup requires root or non-interactive sudo"),
            (self.required_tools, "bash, flock, tar and mktemp required"),
        )
        return tuple(message for valid, message in checks if not valid)

    @property
    def ready(self) -> bool:
        return not self.failures

    @property
    def recommended_max_len(self) -> int | None:
        return 65536 if len(self.gpu) == 1 and self.gpu[0].memory_mib <= 24 * 1024 else None


class LinuxDeploymentResult(BaseModel):
    model_config = ConfigDict(frozen=True)

    webui_url: str
    bootstrap_token: SecretStr


def _write_package(root: Path, destination: Path) -> None:
    required = (
        "pyproject.toml", "deploy/linux-single-gpu/docker-compose.yml",
        "deploy/linux-single-gpu/up.sh", _DIRECTOR_PATCH,
    )
    for name in required:
        if not (root / name).is_file():
            raise ProvisionError(f"Deployment source is missing {name}")

    with tarfile.open(destination, "w:gz", dereference=True) as archive:
        for name in _EXPLICIT_FILES:
            path = root / name
            if path.is_file() and not path.is_symlink() and path.resolve().is_relative_to(root):
                archive.add(path, arcname=name, recursive=False)
        for directory in _SOURCE_TREES:
            source = root / directory
            if not source.is_dir() or source.is_symlink() or not source.resolve().is_relative_to(root):
                continue
            for folder, directories, filenames in source.walk():
                directories[:] = sorted(
                    name for name in directories if not name.startswith(".") and name not in _EXCLUDED_DIRS
                )
                for filename in sorted(filenames):
                    if filename.startswith("."):
                        continue
                    path = folder / filename
                    if path.is_file() and not path.is_symlink() and (
                        filename.startswith("Dockerfile") or path.suffix in _SOURCE_EXTENSIONS
                    ):
                        archive.add(path, arcname=path.relative_to(root).as_posix(), recursive=False)


def _quoted_root(value: str) -> str:
    if value.startswith("~/"):
        return '"$HOME"/' + shlex.quote(value[2:])
    return shlex.quote(value)


def _launch_script(config: LinuxDeployConfig, report: LinuxPreflightReport, host: str, release: str) -> str:
    values = {
        "COMPOSE_PROJECT_NAME": config.project_name,
        "LUMINE_WEBUI_PORT": str(config.webui_port),
        "LUMINE_WEBRTC_HOSTS": ",".join(config.webrtc_hosts or (host,)),
        "LUMINE_DIRECTOR_INJECT": "1" if config.director_inject else "0",
    }
    max_len = config.max_len if config.max_len is not None else report.recommended_max_len
    if max_len is not None:
        values["LUMINE_MAX_LEN"] = str(max_len)
    if config.model_path is not None:
        values["LUMINE_MODEL_DIR"] = config.model_path
    parameters = " ".join(f"{name}={shlex.quote(value)}" for name, value in values.items())
    health = shlex.join(["python3", "-c", _CHECK_HEALTH, str(config.webui_port), str(config.startup_timeout_s)])
    return f"""set +x
set -euo pipefail
umask 077
IFS= read -r LUMINE_API_TOKEN
export LUMINE_API_TOKEN {parameters}
release={shlex.quote(release)}
exec 9>"${{release%/*}}/.deployment.lock"
flock -w 120 9
cd -- "$release"
tar --no-same-owner --no-same-permissions -xzf payload.tar.gz
rm -f -- payload.tar.gz
bash deploy/linux-single-gpu/up.sh
printf '%s\\n' '[4/4] Checking authenticated Linux WebUI health'
{health}
"""


class LinuxContainerProvisioner:
    def __init__(self, repo_root: Path | None = None) -> None:
        self._root = (repo_root or Path(__file__).resolve().parents[2]).resolve()

    async def preflight(self, ssh: SSHConfig, config: LinuxDeployConfig) -> LinuxPreflightReport:
        try:
            async with await connect_ssh(ssh) as connection:
                return await self._preflight(connection)
        except (asyncssh.Error, OSError):
            raise ProvisionError("Could not complete the Linux SSH preflight") from None
        raise ProvisionError("SSH connection ended before Linux preflight completed")

    async def _preflight(self, connection: asyncssh.SSHClientConnection) -> LinuxPreflightReport:
        result = await connection.run(shlex.join(["python3", "-c", _PREFLIGHT]), timeout=120)
        if result.exit_status != 0 or not isinstance(result.stdout, str):
            raise ProvisionError("Linux hardware check failed; verify Python 3 and SSH permissions")
        for line in result.stdout.splitlines():
            if line.startswith(_PREFLIGHT_MARKER):
                try:
                    return LinuxPreflightReport.model_validate_json(line.removeprefix(_PREFLIGHT_MARKER))
                except ValueError:
                    raise ProvisionError("Invalid Linux hardware report") from None
        raise ProvisionError("Linux SSH preflight returned no hardware report")

    async def _upload(self, connection: asyncssh.SSHClientConnection, config: LinuxDeployConfig) -> str:
        root = _quoted_root(config.install_root)
        prepare = f"set -eu; umask 077; root={root}; mkdir -p -- \"$root\"; mktemp -d \"$root/release.XXXXXXXX\""
        with tempfile.TemporaryDirectory(prefix="lumine-pilot-deploy-") as temporary:
            archive = Path(temporary) / "payload.tar.gz"
            package = asyncio.create_task(asyncio.to_thread(_write_package, self._root, archive))
            try:
                await asyncio.shield(package)
            except asyncio.CancelledError:
                await package
                raise
            result = await connection.run(shlex.join(["bash", "-c", prepare]), timeout=60)
            lines = result.stdout.strip().splitlines() if isinstance(result.stdout, str) else []
            release = lines[-1] if lines else ""
            if result.exit_status != 0 or _DEPLOY_ROOT.fullmatch(release) is None:
                raise ProvisionError("Could not create a private release directory on the Linux host")
            async with connection.start_sftp_client() as sftp:
                await sftp.put(archive, f"{release}/payload.tar.gz")
        return release

    async def deploy(
        self, ssh: SSHConfig, config: LinuxDeployConfig, *, on_log: LogSink | None = None
    ) -> LinuxDeploymentResult:
        host = _check_host(config.webui_host or ssh.host)
        url_host = f"[{host}]" if ":" in host else host
        token = config.bootstrap_token or SecretStr(secrets.token_urlsafe(32))
        try:
            async with asyncio.timeout(config.deployment_timeout_s):
                async with await connect_ssh(ssh) as connection:
                    if on_log is not None:
                        await on_log("[1/4] Checking Linux GPU and container prerequisites")
                    report = await self._preflight(connection)
                    if not report.ready:
                        raise ProvisionError("; ".join(report.failures))
                    if on_log is not None:
                        await on_log("[2/4] Uploading the Linux deployment source bundle")
                    release = await self._upload(connection, config)
                    command = shlex.join(["bash", "-c", _launch_script(config, report, host, release)])
                    if on_log is not None:
                        await on_log("[3/4] Starting the uinput daemon and single-GPU Compose services")
                    async with connection.create_process(command, stderr=asyncssh.STDOUT) as process:
                        process.stdin.write(token.get_secret_value() + "\n")
                        process.stdin.write_eof()
                        async for line in process.stdout:
                            if on_log is not None:
                                await on_log(line.rstrip().replace(token.get_secret_value(), "[redacted]"))
                        result = await process.wait()
                        if result.exit_status != 0:
                            raise ProvisionError(f"Linux deployment failed with exit status {result.exit_status}")
                    return LinuxDeploymentResult(
                        webui_url=f"http://{url_host}:{config.webui_port}", bootstrap_token=token
                    )
        except TimeoutError:
            raise ProvisionError("Linux SSH deployment timed out") from None
        except (asyncssh.Error, OSError):
            raise ProvisionError("Could not complete the Linux SSH deployment") from None
        raise ProvisionError("SSH connection ended before Linux deployment completed")
