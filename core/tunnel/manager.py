"""Select the first reachable tunnel in priority order and measure HTTP RTT."""

import asyncio
import math
from time import perf_counter

import httpx
from pydantic import BaseModel, ConfigDict, SecretStr

from .base import TunnelEndpoint, TunnelError, TunnelKind, TunnelProvider, TunnelState, http_origin


class TunnelAttempt(BaseModel):
    model_config = ConfigDict(frozen=True)

    provider: TunnelKind
    error: str


class TunnelManager:
    """Try EasyTier, cloudflared, and a custom relay in the supplied order."""

    def __init__(
        self,
        *providers: TunnelProvider,
        bearer_token: SecretStr | str | None = None,
        startup_timeout_s: float = 30,
        probe_timeout_s: float = 2,
        retry_interval_s: float = 0.25,
        client: httpx.AsyncClient | None = None,
    ) -> None:
        if not providers:
            raise ValueError("Configure at least one tunnel provider")
        for value in (startup_timeout_s, probe_timeout_s, retry_interval_s):
            if not math.isfinite(value) or value <= 0:
                raise ValueError("Tunnel timeouts and retry interval must be finite and positive")
        if isinstance(bearer_token, str):
            bearer_token = SecretStr(bearer_token)
        if bearer_token is not None:
            token = bearer_token.get_secret_value()
            if not token or not token.isascii() or not token.isprintable() or " " in token:
                raise ValueError("Invalid tunnel bearer token")
        self._providers = providers
        self._token = bearer_token
        self._startup_timeout_s = startup_timeout_s
        self._probe_timeout_s = probe_timeout_s
        self._retry_interval_s = retry_interval_s
        self._client = client
        self._owns_client = client is None
        self._lock = asyncio.Lock()
        self._active: TunnelProvider | None = None
        self._endpoint: TunnelEndpoint | None = None
        self._state = TunnelState.DISCONNECTED
        self._attempts: tuple[TunnelAttempt, ...] = ()

    @property
    def state(self) -> TunnelState:
        return self._state

    @property
    def endpoint(self) -> TunnelEndpoint | None:
        return self._endpoint

    @property
    def failed_attempts(self) -> tuple[TunnelAttempt, ...]:
        return self._attempts

    async def connect(self) -> TunnelEndpoint:
        async with self._lock:
            if self._active is not None and self._active.is_running and self._endpoint is not None:
                return self._endpoint
            await self._disconnect()
            return await self._connect()

    async def reconnect(self) -> TunnelEndpoint:
        """Re-evaluate the configured routes after a running session disconnects."""
        async with self._lock:
            await self._disconnect()
            return await self._connect()

    async def disconnect(self) -> None:
        async with self._lock:
            await self._disconnect()

    async def probe(self) -> TunnelEndpoint:
        async with self._lock:
            if self._active is None or self._endpoint is None or not self._active.is_running:
                raise TunnelError("No connected tunnel")
            self._endpoint = await self._health(self._endpoint.provider, self._endpoint.base_url)
            return self._endpoint

    async def _connect(self) -> TunnelEndpoint:
        self._state = TunnelState.CONNECTING
        self._attempts = ()
        try:
            for provider in self._providers:
                try:
                    async with asyncio.timeout(self._startup_timeout_s):
                        url = http_origin(await provider.start())
                        endpoint = await self._wait_until_ready(provider, url)
                except (TimeoutError, TunnelError, ValueError, OSError) as exc:
                    await provider.stop()
                    reason = str(exc) if isinstance(exc, TunnelError) else "Startup failed"
                    if isinstance(exc, TimeoutError):
                        reason = "Timed out starting the tunnel or waiting for /health"
                    self._attempts += (TunnelAttempt(provider=provider.kind, error=reason),)
                except BaseException:
                    await provider.stop()
                    raise
                else:
                    self._active = provider
                    self._endpoint = endpoint
                    self._state = TunnelState.CONNECTED
                    return endpoint
            raise TunnelError("No configured tunnel reached the Lumine service")
        finally:
            if self._active is None:
                self._state = TunnelState.DISCONNECTED
                await self._close_client()

    async def _disconnect(self) -> None:
        if self._active is not None:
            await self._active.stop()
        self._active = None
        self._endpoint = None
        self._state = TunnelState.DISCONNECTED
        await self._close_client()

    async def _close_client(self) -> None:
        if self._owns_client and self._client is not None:
            await self._client.aclose()
            self._client = None

    async def _wait_until_ready(self, provider: TunnelProvider, url: str) -> TunnelEndpoint:
        while provider.is_running:
            try:
                return await self._health(provider.kind, url)
            except TunnelError:
                await asyncio.sleep(self._retry_interval_s)
        raise TunnelError("Tunnel helper exited before the service became reachable")

    async def _health(self, kind: TunnelKind, url: str) -> TunnelEndpoint:
        headers = {"Accept": "application/json"}
        if self._token is not None:
            headers["Authorization"] = "Bearer " + self._token.get_secret_value()
        if self._client is None:
            self._client = httpx.AsyncClient(trust_env=False)
        start = perf_counter()
        try:
            async with asyncio.timeout(self._probe_timeout_s):
                response = await self._client.get(url + "/health", headers=headers, follow_redirects=False)
        except (TimeoutError, httpx.HTTPError) as exc:
            raise TunnelError("Tunnel health request did not complete") from exc
        elapsed_ms = (perf_counter() - start) * 1000
        if response.status_code != 200:
            raise TunnelError(f"Tunnel health request returned HTTP {response.status_code}")
        try:
            body = response.json()
        except ValueError as exc:
            raise TunnelError("Tunnel health response was not JSON") from exc
        if not isinstance(body, dict) or body.get("status") != "ok":
            raise TunnelError("Tunnel endpoint did not report a healthy Lumine service")
        return TunnelEndpoint(provider=kind, base_url=url, rtt_ms=elapsed_ms)
