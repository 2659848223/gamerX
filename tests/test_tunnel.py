import asyncio
import sys
from typing import cast

import httpx
import pytest
from pydantic import SecretStr

from core.tunnel import (
    DEFAULT_EASYTIER_PEERS,
    CloudflaredTunnel,
    CustomRelayTunnel,
    EasyTierConfig,
    P2PUserspaceTunnel,
    TunnelError,
    TunnelKind,
    TunnelManager,
    TunnelProvider,
    TunnelState,
    easytier_remote_command,
)


class RecordingTunnel(TunnelProvider):
    def __init__(self, kind: TunnelKind, origin: str, *, blocked: bool = False) -> None:
        self.kind = kind
        self.origin = origin
        self.starts = 0
        self.stops = 0
        self.entered = asyncio.Event()
        self._blocked = blocked

    @property
    def is_running(self) -> bool:
        return self.starts > self.stops

    async def start(self) -> str:
        self.starts += 1
        self.entered.set()
        if self._blocked:
            await asyncio.Future[None]()
        return self.origin

    async def stop(self) -> None:
        self.stops += 1


@pytest.mark.asyncio
async def test_preferred_tunnel_is_reused_and_health_probe_sends_bearer() -> None:
    preferred = RecordingTunnel(TunnelKind.EASYTIER, "http://127.0.0.1:18000")
    fallback = RecordingTunnel(TunnelKind.CLOUDFLARED, "https://fallback.trycloudflare.com")
    probes: list[httpx.Request] = []

    async def health(request: httpx.Request) -> httpx.Response:
        probes.append(request)
        return httpx.Response(200, json={"status": "ok"})

    async with httpx.AsyncClient(transport=httpx.MockTransport(health)) as client:
        manager = TunnelManager(preferred, fallback, bearer_token="pair-test-token", client=client)
        endpoint, simultaneous = await asyncio.gather(manager.connect(), manager.connect())
        assert endpoint == simultaneous
        assert endpoint.provider is TunnelKind.EASYTIER
        assert endpoint.rtt_ms >= 0
        assert manager.state is TunnelState.CONNECTED
        assert manager.failed_attempts == ()
        assert (await manager.probe()).base_url == endpoint.base_url
        assert len(probes) == 2
        assert all(request.url == httpx.URL("http://127.0.0.1:18000/health") for request in probes)
        assert all(request.headers["Authorization"] == "Bearer pair-test-token" for request in probes)
        assert fallback.starts == 0
        await manager.disconnect()
        await manager.disconnect()
        assert not client.is_closed
        assert preferred.starts == preferred.stops == 1
        assert manager.endpoint is None
        assert manager.state.value == TunnelState.DISCONNECTED.value


@pytest.mark.asyncio
async def test_unreachable_easytier_is_stopped_before_quick_tunnel_fallback() -> None:
    preferred = RecordingTunnel(TunnelKind.EASYTIER, "http://127.0.0.1:18000")
    fallback = CloudflaredTunnel(published_url="https://fallback.trycloudflare.com/")

    async def health(request: httpx.Request) -> httpx.Response:
        if request.url.host == "127.0.0.1":
            return httpx.Response(502)
        assert preferred.stops == 1
        assert request.url.host == "fallback.trycloudflare.com"
        return httpx.Response(200, json={"status": "ok"})

    async with httpx.AsyncClient(transport=httpx.MockTransport(health)) as client:
        manager = TunnelManager(preferred, fallback, startup_timeout_s=0.08, retry_interval_s=0.005, client=client)
        endpoint = await manager.connect()
        assert endpoint.provider is TunnelKind.CLOUDFLARED
        assert endpoint.base_url == "https://fallback.trycloudflare.com"
        assert manager.failed_attempts[0].provider is TunnelKind.EASYTIER
        assert "Timed out" in manager.failed_attempts[0].error
        await manager.disconnect()


@pytest.mark.asyncio
async def test_cancelled_connect_stops_helper_and_does_not_start_fallback() -> None:
    preferred = RecordingTunnel(TunnelKind.EASYTIER, "http://127.0.0.1:18000", blocked=True)
    fallback = RecordingTunnel(TunnelKind.CLOUDFLARED, "https://fallback.trycloudflare.com")
    manager = TunnelManager(preferred, fallback)
    task = asyncio.create_task(manager.connect())
    await preferred.entered.wait()
    assert manager.state is TunnelState.CONNECTING
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert preferred.stops == 1
    assert fallback.starts == 0
    assert manager.state.value == TunnelState.DISCONNECTED.value


@pytest.mark.asyncio
async def test_health_probe_does_not_follow_redirects() -> None:
    probes: list[httpx.URL] = []

    async def redirect(request: httpx.Request) -> httpx.Response:
        probes.append(request.url)
        return httpx.Response(302, headers={"Location": "https://unrelated.invalid/health"})

    async with httpx.AsyncClient(transport=httpx.MockTransport(redirect), follow_redirects=True) as client:
        manager = TunnelManager(
            CustomRelayTunnel("https://operator-relay.invalid"),
            startup_timeout_s=0.04,
            retry_interval_s=0.005,
            client=client,
        )
        with pytest.raises(TunnelError, match="No configured tunnel"):
            await manager.connect()
        assert probes
        assert all(url.host == "operator-relay.invalid" for url in probes)
        assert manager.state is TunnelState.DISCONNECTED


@pytest.mark.asyncio
async def test_easytier_uses_real_port_forward_flags_and_keeps_secret_out_of_argv(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    argv_seen: list[tuple[str, ...]] = []
    spawned: list[asyncio.subprocess.Process] = []
    real_spawn = asyncio.create_subprocess_exec

    async def spawn(*argv: str, **options: object) -> asyncio.subprocess.Process:
        argv_seen.append(argv)
        env = cast(dict[str, str], options["env"])
        assert env["ET_NETWORK_SECRET"] == "pair-test-token"
        assert env["ET_CONSOLE_LOG_LEVEL"] == env["ET_FILE_LOG_LEVEL"] == "off"
        assert "ET_DISABLE_ENCRYPTION" not in env
        proc = await real_spawn(sys.executable, "-c", "import time; time.sleep(60)", **options)  # type: ignore[arg-type]
        spawned.append(proc)
        return proc

    monkeypatch.setenv("ET_DISABLE_ENCRYPTION", "true")
    monkeypatch.setattr(asyncio, "create_subprocess_exec", spawn)
    config = EasyTierConfig(
        network_name="lumine-room", network_secret=SecretStr("pair-test-token"), remote_port=18080
    )
    tunnel = P2PUserspaceTunnel(config)
    try:
        assert await tunnel.start() == "http://127.0.0.1:18000"
        assert tunnel.is_running
        assert argv_seen == [("easytier-core", "--no-tun", "--ipv4", "10.144.144.1", "--network-name",
                              "lumine-room", "--peers", DEFAULT_EASYTIER_PEERS[0], "--port-forward",
                              "tcp://127.0.0.1:18000/10.144.144.2:18080")]
        assert "pair-test-token" not in repr(config)
    finally:
        await tunnel.stop()
    assert spawned[0].returncode is not None
    assert not tunnel.is_running
    assert easytier_remote_command("easytier-core", network_name="lumine-room", service_port=18080) == (
        "easytier-core", "--no-tun", "--ipv4", "10.144.144.2", "--network-name", "lumine-room",
        "--peers", DEFAULT_EASYTIER_PEERS[0], "--tcp-whitelist", "18080",
    )


@pytest.mark.asyncio
async def test_cloudflared_reads_quick_url_from_stderr_and_terminates_child(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    real_spawn = asyncio.create_subprocess_exec
    spawned: list[asyncio.subprocess.Process] = []

    async def spawn(*argv: str, **options: object) -> asyncio.subprocess.Process:
        assert argv == ("cloudflared", "tunnel", "--url", "http://127.0.0.1:18080")
        script = (
            "import sys, time; "
            "print('https://decoy.trycloudflare.com.unrelated.invalid', file=sys.stderr, flush=True); "
            "print('https://test-pair.trycloudflare.com', end='', file=sys.stderr, flush=True); "
            "time.sleep(0.02); print(' |', file=sys.stderr, flush=True); time.sleep(60)"
        )
        proc = await real_spawn(sys.executable, "-c", script, **options)  # type: ignore[arg-type]
        spawned.append(proc)
        return proc

    monkeypatch.setattr(asyncio, "create_subprocess_exec", spawn)
    tunnel = CloudflaredTunnel(origin="http://127.0.0.1:18080", startup_timeout_s=3)
    try:
        assert await tunnel.start() == "https://test-pair.trycloudflare.com"
        assert tunnel.is_running
    finally:
        await tunnel.stop()
    assert spawned[0].returncode is not None
    assert not tunnel.is_running


@pytest.mark.parametrize("url", [
    "http://quick.trycloudflare.com", "https://quick.trycloudflare.com.invalid",
    "https://token@quick.trycloudflare.com", "https://quick.trycloudflare.com/?token=abc",
])
def test_quick_tunnel_attaches_only_to_exact_https_host(url: str) -> None:
    with pytest.raises(ValueError):
        CloudflaredTunnel(published_url=url)
