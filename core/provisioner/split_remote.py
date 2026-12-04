"""Verified SSH deployment and no-inbound pairing for Lumine 2."""

import asyncio
import base64
import binascii
import gzip
import hashlib
import hmac
import ipaddress
import json
import re
import secrets
import shlex
from pathlib import Path
from urllib.parse import urlsplit

import asyncssh
from pydantic import BaseModel, ConfigDict, Field, SecretStr, field_validator

from core.provisioner.base import LogSink, ProvisionError, SSHConfig, connect_ssh

UPSTREAM_REF = "149cc3eef35ed3289e6f9b0322eeb4cd749dea47"
DEFAULT_MODEL_REPO = "LumineResearch/Lumine2"
DEFAULT_MODEL_REVISION = "64536d015fde3c5b519b05b314ada4c64beb646f"
DEFAULT_PEERS = ("tcp://public.easytier.cn:11010",)
PAIR_MARKER = "LUMINE_PAIR "
_PREFLIGHT_MARKER = "LUMINE_PREFLIGHT "
_SIGNATURE_CONTEXT = b"lumine-pilot-pair-v1\0"
_TOKEN = re.compile(r"[A-Za-z0-9_-]{32,128}\Z")
_CLOUDFLARED_URL = re.compile(r"https://[a-z0-9-]+\.trycloudflare\.com\Z")


class RemoteGpu(BaseModel):
    model_config = ConfigDict(frozen=True)

    index: int
    name: str
    compute_capability: str
    memory_mib: int
    driver_version: str

    @property
    def supported_architecture(self) -> bool:
        return self.compute_capability in {"9.0", "12.0"}


class SplitPreflightReport(BaseModel):
    model_config = ConfigDict(frozen=True)

    os_name: str
    machine: str
    distro_id: str
    distro_version: str
    gpu: tuple[RemoteGpu, ...]
    cuda_version: str | None
    disk_free_bytes: int
    model_exists: bool
    install_tools_missing: tuple[str, ...]
    can_install_system_packages: bool

    @property
    def ready(self) -> bool:
        supported_os = self.os_name == "Linux" and self.machine == "x86_64"
        auto_setup = (
            self.distro_id == "ubuntu"
            and self.distro_version in {"22.04", "24.04"}
            and self.can_install_system_packages
        )
        return (
            supported_os
            and any(device.supported_architecture for device in self.gpu)
            and (auto_setup or (self.cuda_version in {"13.0", "13.3"} and not self.install_tools_missing))
        )


class PairConfig(BaseModel):
    model_config = ConfigDict(frozen=True)

    pair_token: SecretStr = Field(default_factory=lambda: SecretStr(secrets.token_urlsafe(32)))
    network_name: str | None = Field(default=None, pattern=r"^[A-Za-z0-9_-]{1,64}$")
    network_secret: SecretStr | None = None
    easytier_ipv4: ipaddress.IPv4Address = ipaddress.IPv4Address("10.144.144.2")
    service_port: int = Field(default=18080, ge=1024, le=65535)
    peers: tuple[str, ...] = DEFAULT_PEERS
    publish_cloudflared: bool = True
    callback_url: str | None = None

    @field_validator("pair_token", "network_secret")
    @classmethod
    def _check_token(cls, value: SecretStr | None) -> SecretStr | None:
        if value is not None and not _TOKEN.fullmatch(value.get_secret_value()):
            raise ValueError("use a URL-safe randomly generated value of 32 to 128 characters")
        return value

    @field_validator("callback_url")
    @classmethod
    def _check_callback(cls, value: str | None) -> str | None:
        if value is not None:
            _check_https_url(value)
        return value

    @field_validator("peers")
    @classmethod
    def _check_peers(cls, values: tuple[str, ...]) -> tuple[str, ...]:
        for value in values:
            destination = urlsplit(value)
            if (
                destination.scheme not in {"tcp", "udp", "wg", "ws", "wss", "quic"}
                or not destination.hostname
                or destination.username is not None
                or destination.fragment
            ):
                raise ValueError("invalid EasyTier peer URL")
        return values

    @property
    def room_name(self) -> str:
        if self.network_name is not None:
            return self.network_name
        token = self.pair_token.get_secret_value().encode()
        return "lumine-" + hashlib.sha256(token).hexdigest()[:16]

    @property
    def room_secret(self) -> SecretStr:
        if self.network_secret is not None:
            return self.network_secret
        token = self.pair_token.get_secret_value().encode()
        digest = hmac.digest(token, b"lumine-pilot-easytier-v1", "sha256")
        return SecretStr(digest.hex())


class SplitDeployConfig(BaseModel):
    model_config = ConfigDict(frozen=True)

    pairing: PairConfig = Field(default_factory=PairConfig)
    install_root: str = Field(default="~/.cache/lumine-pilot", min_length=1)
    model_dir: str | None = None
    model_repo: str = Field(default=DEFAULT_MODEL_REPO, pattern=r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
    model_revision: str | None = None
    hf_endpoint: str | None = None
    hf_token: SecretStr | None = None
    drive_cache: str | None = None
    model_port: int = Field(default=8000, ge=1024, le=65535)
    max_len: int = Field(default=131072, ge=256)
    idle_reset_s: int = Field(default=3600, ge=0)
    startup_timeout_s: float = Field(default=900, gt=0, allow_inf_nan=False)
    deployment_timeout_s: float = Field(default=5400, gt=0, allow_inf_nan=False)

    @field_validator("hf_endpoint")
    @classmethod
    def _check_hf_endpoint(cls, value: str | None) -> str | None:
        if value is not None:
            _check_https_url(value)
        return value


class PairDescriptor(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    version: int = Field(ge=1, le=1)
    easytier_ipv4: ipaddress.IPv4Address | None
    service_port: int = Field(ge=1024, le=65535)
    cloudflared_url: str | None
    issued_at: int = Field(ge=0)

    @field_validator("cloudflared_url")
    @classmethod
    def _check_tunnel(cls, value: str | None) -> str | None:
        if value is not None and not _CLOUDFLARED_URL.fullmatch(value):
            raise ValueError("invalid Cloudflare Quick Tunnel URL")
        return value


def _check_https_url(value: str) -> None:
    parsed = urlsplit(value)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.query
        or parsed.fragment
        or any(character.isspace() for character in value)
    ):
        raise ValueError("use a plain HTTPS URL without credentials, query or fragment")


def verify_pair_descriptor(payload: str, signature: str, pair_token: SecretStr) -> PairDescriptor:
    """Verify a descriptor received from SSH, notebook output, or an HTTPS callback."""
    if len(payload) > 4096 or not re.fullmatch(r"[0-9a-f]{64}", signature):
        raise ProvisionError("invalid pairing descriptor")
    try:
        raw = base64.b64decode(payload, altchars=b"-_", validate=True)
    except (ValueError, binascii.Error):
        raise ProvisionError("invalid pairing descriptor") from None
    expected = hmac.digest(
        pair_token.get_secret_value().encode(), _SIGNATURE_CONTEXT + raw, "sha256"
    ).hex()
    if not hmac.compare_digest(signature, expected):
        raise ProvisionError("pairing signature mismatch")
    try:
        descriptor = PairDescriptor.model_validate_json(raw)
    except ValueError:
        raise ProvisionError("invalid pairing descriptor") from None
    if descriptor.easytier_ipv4 is None and descriptor.cloudflared_url is None:
        raise ProvisionError("no remote route was published")
    return descriptor


def parse_pair_descriptor(output: str, pair_token: SecretStr) -> PairDescriptor:
    for line in reversed(output.splitlines()):
        if line.startswith(PAIR_MARKER):
            values = line.removeprefix(PAIR_MARKER).split()
            if len(values) != 2:
                break
            return verify_pair_descriptor(values[0], values[1], pair_token)
    raise ProvisionError("remote bootstrap did not return a pairing descriptor")


def _public_settings(config: SplitDeployConfig) -> dict[str, object]:
    revision = config.model_revision
    if revision is None and config.model_repo == DEFAULT_MODEL_REPO:
        revision = DEFAULT_MODEL_REVISION
    return {
        "upstream_ref": UPSTREAM_REF,
        "install_root": config.install_root,
        "model_dir": config.model_dir,
        "model_repo": config.model_repo,
        "model_revision": revision,
        "model_port": config.model_port,
    }


def _deployment_settings(config: SplitDeployConfig) -> dict[str, object]:
    pair = config.pairing
    if config.model_port == pair.service_port:
        raise ValueError("model and gateway ports must differ")
    return {
        **_public_settings(config),
        "hf_endpoint": config.hf_endpoint,
        "hf_token": config.hf_token.get_secret_value() if config.hf_token else None,
        "drive_cache": config.drive_cache,
        "max_len": config.max_len,
        "idle_reset_s": config.idle_reset_s,
        "startup_timeout_s": config.startup_timeout_s,
        "pair_token": pair.pair_token.get_secret_value(),
        "network_name": pair.room_name,
        "network_secret": pair.room_secret.get_secret_value(),
        "easytier_ipv4": str(pair.easytier_ipv4),
        "service_port": pair.service_port,
        "peers": pair.peers,
        "publish_cloudflared": pair.publish_cloudflared,
        "callback_url": pair.callback_url,
    }


def _encode_settings(settings: dict[str, object]) -> str:
    return base64.b64encode(json.dumps(settings, separators=(",", ":")).encode()).decode("ascii")


def _redact(line: str, settings: dict[str, object]) -> str:
    for key in ("pair_token", "network_secret", "hf_token"):
        value = settings.get(key)
        if isinstance(value, str) and value:
            line = line.replace(value, "[redacted]")
    return line


class SplitRemoteProvisioner:
    def __init__(self, bootstrap_path: Path | None = None) -> None:
        self._bootstrap_path = bootstrap_path or (
            Path(__file__).resolve().parents[2] / "deploy" / "colab" / "bootstrap_pair.sh"
        )

    def _bootstrap(self) -> str:
        return self._bootstrap_path.read_text(encoding="utf-8")

    def make_bootstrap_command(self, config: SplitDeployConfig) -> str:
        """Return a self-contained Linux shell command. Treat the command as a credential."""
        settings = _encode_settings(_deployment_settings(config))
        script = base64.b64encode(gzip.compress(self._bootstrap().encode(), mtime=0)).decode("ascii")
        return (
            f"printf '%s\\n' {shlex.quote(settings)} | "
            f'bash -c "$(printf %s {shlex.quote(script)} | base64 -d | gzip -d)"'
        )

    async def preflight(self, ssh: SSHConfig, config: SplitDeployConfig) -> SplitPreflightReport:
        async with await connect_ssh(ssh) as connection:
            return await self._preflight(connection, config)
        raise ProvisionError("SSH connection ended before the preflight completed")

    async def _preflight(
        self, connection: asyncssh.SSHClientConnection, config: SplitDeployConfig
    ) -> SplitPreflightReport:
        command = shlex.join(["bash", "-c", self._bootstrap(), "--", "--preflight"])
        result = await connection.run(
            command, input=_encode_settings(_public_settings(config)) + "\n", timeout=60
        )
        if result.exit_status != 0 or not isinstance(result.stdout, str):
            raise ProvisionError("SSH hardware preflight failed")
        for line in result.stdout.splitlines():
            if line.startswith(_PREFLIGHT_MARKER):
                try:
                    return SplitPreflightReport.model_validate_json(line.removeprefix(_PREFLIGHT_MARKER))
                except ValueError:
                    raise ProvisionError("invalid SSH preflight result") from None
        raise ProvisionError("remote bootstrap did not return hardware information")

    async def deploy(
        self, ssh: SSHConfig, config: SplitDeployConfig, *, on_log: LogSink | None = None
    ) -> PairDescriptor:
        settings = _deployment_settings(config)
        async with asyncio.timeout(config.deployment_timeout_s):
            async with await connect_ssh(ssh) as connection:
                report = await self._preflight(connection, config)
                if not report.ready:
                    raise ProvisionError("Linux GPU preflight failed; inspect the hardware report")
                if on_log is not None:
                    await on_log("Linux GPU preflight passed")
                command = shlex.join(["bash", "-c", self._bootstrap()])
                async with connection.create_process(command, stderr=asyncssh.STDOUT) as process:
                    process.stdin.write(_encode_settings(settings) + "\n")
                    process.stdin.write_eof()
                    descriptor = None
                    async for line in process.stdout:
                        if line.startswith(PAIR_MARKER):
                            descriptor = parse_pair_descriptor(line, config.pairing.pair_token)
                        elif on_log is not None:
                            await on_log(_redact(line.rstrip(), settings))
                    result = await process.wait()
                    if result.exit_status != 0:
                        raise ProvisionError(f"remote bootstrap failed with exit status {result.exit_status}")
                    if descriptor is None:
                        raise ProvisionError("remote bootstrap did not return a pairing descriptor")
                    return descriptor
        raise ProvisionError("SSH connection ended before deployment completed")
