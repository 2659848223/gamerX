"""Shared SSH connection, logging, and provisioning contracts."""

from collections.abc import Awaitable, Callable
from pathlib import Path
from typing import Protocol

import asyncssh
from pydantic import BaseModel, ConfigDict, Field, SecretStr


class ProvisionError(RuntimeError):
    """A configured provisioning step failed."""


class SSHConfig(BaseModel):
    model_config = ConfigDict(frozen=True)

    host: str = Field(min_length=1)
    port: int = Field(default=22, ge=1, le=65535)
    username: str | None = None
    known_hosts: Path | None = None
    client_key: SecretStr | None = None
    password: SecretStr | None = None
    passphrase: SecretStr | None = None
    connect_timeout_s: float = Field(default=15.0, gt=0, allow_inf_nan=False)


type LogSink = Callable[[str], Awaitable[None]]


class Provisioner[ConfigT, ReportT, ResultT](Protocol):
    async def preflight(self, ssh: SSHConfig, config: ConfigT) -> ReportT: ...

    async def deploy(
        self, ssh: SSHConfig, config: ConfigT, *, on_log: LogSink | None = None
    ) -> ResultT: ...


async def connect_ssh(config: SSHConfig) -> asyncssh.SSHClientConnection:
    known_hosts = config.known_hosts or Path.home() / ".ssh" / "known_hosts"
    keys = (
        [str(Path(config.client_key.get_secret_value()).expanduser())]
        if config.client_key is not None
        else ()
    )
    return await asyncssh.connect(
        config.host,
        port=config.port,
        username=config.username or (),
        known_hosts=str(known_hosts.expanduser()),
        client_keys=keys,
        password=config.password.get_secret_value() if config.password else None,
        passphrase=config.passphrase.get_secret_value() if config.passphrase else None,
        connect_timeout=config.connect_timeout_s,
        config=None,
    )
