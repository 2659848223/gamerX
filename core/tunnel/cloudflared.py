"""Support a locally owned cloudflared quick tunnel or a remote published URL."""

import asyncio
import math
import re

import httpx

from ._process import TunnelProcess
from .base import TunnelError, TunnelKind, TunnelProvider, http_origin

_URL = r"https://[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.trycloudflare\.com"
_LOG_PATTERN = re.compile(_URL + r"(?=[\s|'\"])", re.IGNORECASE)


class CloudflaredTunnel(TunnelProvider):
    kind = TunnelKind.CLOUDFLARED

    def __init__(
        self,
        *,
        origin: str = "http://127.0.0.1:8000",
        executable: str = "cloudflared",
        published_url: str | None = None,
        startup_timeout_s: float = 25,
    ) -> None:
        if not math.isfinite(startup_timeout_s) or startup_timeout_s <= 0:
            raise ValueError("Cloudflared startup timeout must be finite and positive")
        self._origin = http_origin(origin)
        if httpx.URL(self._origin).host not in {"localhost", "127.0.0.1", "::1"}:
            raise ValueError("Cloudflared origin must be a local loopback HTTP service")
        self._executable = executable
        self._startup_timeout_s = startup_timeout_s
        self._published_url = http_origin(published_url) if published_url is not None else None
        if self._published_url is not None and re.fullmatch(_URL, self._published_url) is None:
            raise ValueError("A quick tunnel requires a published HTTPS trycloudflare.com URL")
        self._process = TunnelProcess()
        self._local_url: str | None = None

    @property
    def is_running(self) -> bool:
        return self._published_url is not None or self._process.is_running

    async def start(self) -> str:
        if self._published_url is not None:
            return self._published_url
        if self._process.is_running and self._local_url is not None:
            return self._local_url
        try:
            async with asyncio.timeout(self._startup_timeout_s):
                await self._process.start(
                    (self._executable, "tunnel", "--url", self._origin), output_pattern=_LOG_PATTERN
                )
                self._local_url = await self._process.match_output()
        except BaseException:
            await self.stop()
            raise
        if not self._process.is_running:
            await self.stop()
            raise TunnelError("Cloudflared exited after publishing its URL")
        return self._local_url

    async def stop(self) -> None:
        await self._process.stop()
        self._local_url = None
