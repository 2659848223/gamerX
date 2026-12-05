"""Authenticated same-origin WHEP signaling for the private MediaMTX service."""

from urllib.parse import urljoin, urlsplit
from uuid import uuid4

import httpx


class WhepProxy:
    def __init__(self, upstream: str | None, client: httpx.AsyncClient | None = None) -> None:
        self.upstream = upstream
        self._client = client or httpx.AsyncClient(timeout=6, trust_env=False, follow_redirects=False)
        self._owns_client = client is None
        self._sessions: dict[str, str] = {}

    async def offer(self, sdp: bytes) -> tuple[bytes, str]:
        if self.upstream is None:
            raise RuntimeError("WebRTC is configured on the Linux game host")
        if len(self._sessions) >= 32:
            raise RuntimeError("WebRTC session limit reached")
        response = await self._client.post(self.upstream, content=sdp, headers={"Content-Type": "application/sdp"})
        response.raise_for_status()
        if response.status_code != 201 or "Location" not in response.headers:
            raise RuntimeError("Media server returned an invalid WHEP session")
        session = urljoin(self.upstream, response.headers["Location"])
        source, target = urlsplit(self.upstream), urlsplit(session)
        if (source.scheme, source.netloc) != (target.scheme, target.netloc):
            raise RuntimeError("Media server returned a cross-origin session")
        if not target.path.startswith(source.path.rstrip("/") + "/"):
            raise RuntimeError("Media server returned an unexpected session path")
        session_id = uuid4().hex
        self._sessions[session_id] = session
        return response.content, session_id

    async def delete(self, session_id: str) -> None:
        if session := self._sessions.pop(session_id, None):
            response = await self._client.delete(session)
            if response.status_code not in (404, 410):
                response.raise_for_status()

    async def close(self) -> None:
        try:
            for session_id in tuple(self._sessions):
                try:
                    await self.delete(session_id)
                except httpx.HTTPError:
                    continue
        finally:
            if self._owns_client:
                await self._client.aclose()
