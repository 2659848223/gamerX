"""EasyTier's no-TUN overlay forwards a loopback TCP port to the GPU node."""

import os
from ipaddress import IPv4Address
from urllib.parse import urlsplit

from pydantic import BaseModel, ConfigDict, Field, SecretStr, field_validator, model_validator

from ._process import TunnelProcess
from .base import TunnelKind, TunnelProvider

DEFAULT_EASYTIER_PEERS = ("tcp://public.easytier.cn:11010",)
DEFAULT_LOCAL_IPV4 = "10.144.144.1"
DEFAULT_REMOTE_IPV4 = "10.144.144.2"


class EasyTierConfig(BaseModel):
    model_config = ConfigDict(frozen=True)

    network_name: str = Field(min_length=1, max_length=63, pattern=r"^[a-zA-Z0-9][a-zA-Z0-9_-]*$")
    network_secret: SecretStr
    peers: tuple[str, ...] = Field(default=DEFAULT_EASYTIER_PEERS, min_length=1)
    local_ipv4: IPv4Address = IPv4Address(DEFAULT_LOCAL_IPV4)
    remote_ipv4: IPv4Address = IPv4Address(DEFAULT_REMOTE_IPV4)
    local_port: int = Field(default=18000, ge=1, le=65535)
    remote_port: int = Field(default=8000, ge=1, le=65535)
    executable: str = Field(default="easytier-core", min_length=1)

    @field_validator("network_secret")
    @classmethod
    def _validate_secret(cls, value: SecretStr) -> SecretStr:
        secret = value.get_secret_value()
        if not secret or "\x00" in secret:
            raise ValueError("Enter a nonempty EasyTier network secret")
        return value

    @field_validator("peers")
    @classmethod
    def _validate_peers(cls, peers: tuple[str, ...]) -> tuple[str, ...]:
        for peer in peers:
            url = urlsplit(peer)
            if url.scheme not in {"tcp", "udp", "ws", "wss", "quic", "wg", "faketcp"} or not url.hostname:
                raise ValueError("Every EasyTier peer must be a supported listener URL")
            if url.username is not None or url.password is not None or url.fragment:
                raise ValueError("EasyTier peer URLs cannot contain credentials or fragments")
        return peers

    @model_validator(mode="after")
    def _validate_addresses(self) -> "EasyTierConfig":
        if self.local_ipv4 == self.remote_ipv4:
            raise ValueError("EasyTier nodes require distinct virtual IPv4 addresses")
        for address in (self.local_ipv4, self.remote_ipv4):
            if address.is_loopback or address.is_unspecified or address.is_multicast:
                raise ValueError("Specify a unicast virtual IPv4 address for each EasyTier node")
        return self


def _command(
    executable: str, network_name: str, ipv4: IPv4Address | str, peers: tuple[str, ...]
) -> tuple[str, ...]:
    peer_flags = tuple(argument for peer in peers for argument in ("--peers", peer))
    return (executable, "--no-tun", "--ipv4", str(ipv4), "--network-name", network_name, *peer_flags)


def easytier_remote_command(
    executable: str,
    *,
    network_name: str,
    virtual_ipv4: str = DEFAULT_REMOTE_IPV4,
    peers: tuple[str, ...] = DEFAULT_EASYTIER_PEERS,
    service_port: int = 8000,
) -> tuple[str, ...]:
    """Build the GPU node command. Set ET_NETWORK_SECRET in the process environment.

    In no-TUN mode, EasyTier maps connections to its own virtual IPv4 back to
    host loopback on the same port. A tunnel gateway can stay bound to localhost.
    """
    address = IPv4Address(virtual_ipv4)
    if not 1 <= service_port <= 65535:
        raise ValueError("Invalid EasyTier service port")
    return (*_command(executable, network_name, address, peers), "--tcp-whitelist", str(service_port))


class P2PUserspaceTunnel(TunnelProvider):
    kind = TunnelKind.EASYTIER

    def __init__(self, config: EasyTierConfig) -> None:
        self.config = config
        self._process = TunnelProcess()

    @property
    def is_running(self) -> bool:
        return self._process.is_running

    async def start(self) -> str:
        cfg = self.config
        if not self.is_running:
            command = _command(cfg.executable, cfg.network_name, cfg.local_ipv4, cfg.peers)
            forward = f"tcp://127.0.0.1:{cfg.local_port}/{cfg.remote_ipv4}:{cfg.remote_port}"
            env = {
                **{name: value for name, value in os.environ.items() if not name.upper().startswith("ET_")},
                "ET_NETWORK_SECRET": cfg.network_secret.get_secret_value(),
                "ET_CONSOLE_LOG_LEVEL": "off",
                "ET_FILE_LOG_LEVEL": "off",
            }
            await self._process.start((*command, "--port-forward", forward), env=env)
        return f"http://127.0.0.1:{cfg.local_port}"

    async def stop(self) -> None:
        await self._process.stop()
