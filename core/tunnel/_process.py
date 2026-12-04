"""Own one local tunnel helper and drain output without logging credentials."""

import asyncio
import os
import re
import subprocess
from contextlib import suppress

from .base import TunnelError


class TunnelProcess:
    def __init__(self) -> None:
        self._process: asyncio.subprocess.Process | None = None
        self._reader: asyncio.Task[None] | None = None
        self._match: asyncio.Future[str] | None = None

    @property
    def is_running(self) -> bool:
        return self._process is not None and self._process.returncode is None

    async def start(
        self,
        argv: tuple[str, ...],
        *,
        env: dict[str, str] | None = None,
        output_pattern: re.Pattern[str] | None = None,
    ) -> None:
        await self.stop()
        try:
            process = await asyncio.create_subprocess_exec(
                *argv,
                stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.STDOUT,
                stdin=asyncio.subprocess.DEVNULL,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0,
                env=env,
            )
        except OSError as exc:
            raise TunnelError("Could not start the tunnel helper") from exc
        self._process = process
        if output_pattern is not None:
            self._match = asyncio.get_running_loop().create_future()
        assert process.stdout is not None
        self._reader = asyncio.create_task(self._drain(process.stdout, output_pattern, self._match))

    async def match_output(self) -> str:
        match, reader = self._match, self._reader
        assert match is not None and reader is not None
        await asyncio.wait((match, reader), return_when=asyncio.FIRST_COMPLETED)
        if match.done():
            return match.result()
        raise TunnelError("Tunnel helper exited before publishing its URL")

    async def stop(self) -> None:
        process, reader, match = self._process, self._reader, self._match
        if process is None:
            return
        if process.returncode is None:
            try:
                process.terminate()
            except ProcessLookupError:
                await process.wait()
            else:
                try:
                    await asyncio.wait_for(process.wait(), 2)
                except TimeoutError:
                    if process.returncode is None:
                        with suppress(ProcessLookupError):
                            process.kill()
                    await process.wait()
        if reader is not None:
            reader.cancel()
            await asyncio.gather(reader, return_exceptions=True)
        if match is not None:
            match.cancel()
        self._process = self._reader = self._match = None

    @staticmethod
    async def _drain(
        reader: asyncio.StreamReader,
        pattern: re.Pattern[str] | None,
        result: asyncio.Future[str] | None,
    ) -> None:
        tail = ""
        while chunk := await reader.read(4096):
            if pattern is None or result is None or result.done():
                continue
            text = tail + chunk.decode("utf-8", errors="replace")
            match = pattern.search(text)
            if match:
                result.set_result(match.group(0))
            tail = text[-300:]
        if pattern is not None and result is not None and not result.done():
            match = pattern.search(tail + "\n")
            if match:
                result.set_result(match.group(0))
