"""A transport exposes a Lumine HTTP origin without implementing its protocol."""

from abc import ABC, abstractmethod
from enum import StrEnum

import httpx
from pydantic import BaseModel, ConfigDict, Field


class TunnelKind(StrEnum):
    EASYTIER = "easytier"
    CLOUDFLARED = "cloudflared"
    CUSTOM_RELAY = "custom_relay"


class TunnelState(StrEnum):
    DISCONNECTED = "disconnected"
    CONNECTING = "connecting"
    CONNECTED = "connected"


class TunnelError(RuntimeError):
    """A configured transport did not reach the inference service."""


class TunnelEndpoint(BaseModel):
    model_config = ConfigDict(frozen=True)

    provider: TunnelKind
    base_url: str
    rtt_ms: float = Field(ge=0)


class TunnelProvider(ABC):
    kind: TunnelKind

    @abstractmethod
    async def start(self) -> str:
        """Start or attach to the transport and return its HTTP origin."""

    @abstractmethod
    async def stop(self) -> None:
        """Release resources owned by this process. Safe to call repeatedly."""

    @property
    def is_running(self) -> bool:
        """Whether an owned helper process is still alive."""
        return True


def http_origin(value: str) -> str:
    try:
        url = httpx.URL(value)
    except httpx.InvalidURL as exc:
        raise ValueError("Invalid tunnel origin") from exc
    if (
        url.scheme not in {"http", "https"}
        or not url.host
        or url.userinfo
        or url.query
        or url.fragment
        or url.path not in {"", "/"}
    ):
        raise ValueError("Use an HTTP(S) origin with no credentials, path, query or fragment")
    return str(url).rstrip("/")
