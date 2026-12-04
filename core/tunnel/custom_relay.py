"""Attach to an operator-supplied Lumine HTTP relay."""

from .base import TunnelKind, TunnelProvider, http_origin


class CustomRelayTunnel(TunnelProvider):
    kind = TunnelKind.CUSTOM_RELAY

    def __init__(self, base_url: str) -> None:
        self._url = http_origin(base_url)

    async def start(self) -> str:
        return self._url

    async def stop(self) -> None:
        return None
