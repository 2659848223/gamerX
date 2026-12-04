from __future__ import annotations

import ast
import base64
import gzip
import hmac
import json
import re
import shutil
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock

import asyncssh
import httpx
import pytest
from pydantic import SecretStr

from core.provisioner import (
    PairConfig,
    ProvisionError,
    SSHConfig,
    SplitDeployConfig,
    SplitRemoteProvisioner,
    connect_ssh,
    parse_pair_descriptor,
)

_REPO = Path(__file__).resolve().parents[1]
_BOOTSTRAP = _REPO / "deploy" / "colab" / "bootstrap_pair.sh"
_PAIR_TOKEN = SecretStr("a" * 43)
_SIGNATURE_CONTEXT = b"lumine-pilot-pair-v1\0"


def _sign(payload: dict[str, object], secret: SecretStr = _PAIR_TOKEN) -> str:
    raw = json.dumps(payload, separators=(",", ":")).encode()
    encoded = base64.urlsafe_b64encode(raw).decode()
    signature = hmac.digest(secret.get_secret_value().encode(), _SIGNATURE_CONTEXT + raw, "sha256")
    return "LUMINE_PAIR " + encoded + " " + signature.hex()


def _descriptor() -> dict[str, object]:
    return {
        "version": 1,
        "easytier_ipv4": "10.144.144.2",
        "service_port": 18080,
        "cloudflared_url": "https://gamerx-mock.trycloudflare.com",
        "issued_at": 1780000000,
    }


@pytest.mark.asyncio
async def test_ssh_checks_known_hosts_and_forwards_selected_credentials(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
) -> None:
    connect = AsyncMock()
    monkeypatch.setattr(asyncssh, "connect", connect)
    known_hosts = tmp_path / "known_hosts"
    key = tmp_path / "id_ed25519"
    await connect_ssh(SSHConfig(
        host="gpu.example.test", port=2222, username="linux",
        known_hosts=known_hosts, client_key=SecretStr(str(key)),
        password=SecretStr("ssh-password"), passphrase=SecretStr("ssh-passphrase"),
    ))
    connect.assert_awaited_once()
    arguments = connect.await_args
    assert arguments is not None
    assert arguments.args == ("gpu.example.test",)
    assert arguments.kwargs["known_hosts"] == str(known_hosts)
    assert arguments.kwargs["username"] == "linux"
    assert arguments.kwargs["port"] == 2222
    assert arguments.kwargs["client_keys"] == [str(key)]
    assert arguments.kwargs["password"] == "ssh-password"
    assert arguments.kwargs["passphrase"] == "ssh-passphrase"


@pytest.mark.asyncio
async def test_remote_preflight_parses_architecture_and_redacts_all_pairing_values(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    args_seen: list[tuple[str, dict[str, str]]] = []
    facts = {
        "os_name": "Linux", "machine": "x86_64", "distro_id": "ubuntu", "distro_version": "22.04",
        "gpu": [{
            "index": 0, "name": "NVIDIA RTX PRO 6000 Blackwell Server Edition",
            "compute_capability": "12.0", "memory_mib": 97887, "driver_version": "590.1",
        }],
        "cuda_version": None, "disk_free_bytes": 100 * 2**30, "model_exists": True,
        "install_tools_missing": ["c++"], "can_install_system_packages": True,
    }

    class FakeConnection:
        async def __aenter__(self) -> FakeConnection:
            return self

        async def __aexit__(self, *_: object) -> None:
            return None

        async def run(self, command: str, **kwargs: str) -> SimpleNamespace:
            args_seen.append((command, kwargs))
            return SimpleNamespace(exit_status=0, stdout="LUMINE_PREFLIGHT " + json.dumps(facts))

    import core.provisioner.split_remote as split

    monkeypatch.setattr(split, "connect_ssh", AsyncMock(return_value=FakeConnection()))
    config = SplitDeployConfig(pairing=PairConfig(pair_token=_PAIR_TOKEN), hf_token=SecretStr("hf_private"))
    provisioner = SplitRemoteProvisioner()
    report = await provisioner.preflight(SSHConfig(host="gpu.example.test"), config)
    assert report.ready and report.model_exists
    assert report.gpu[0].supported_architecture and report.gpu[0].memory_mib == 97887
    assert not report.model_copy(update={"can_install_system_packages": False}).ready

    command, keywords = args_seen[0]
    assert "--preflight" in command
    data = json.loads(base64.b64decode(keywords["input"]))
    assert data["model_repo"] == "LumineResearch/Lumine2"
    assert "pair_token" not in data and "hf_token" not in data


def test_pair_descriptor_verifies_both_routes_and_rejects_foreign_signatures() -> None:
    line = _sign(_descriptor())
    parsed = parse_pair_descriptor("noise\n" + line + "\n", _PAIR_TOKEN)
    assert str(parsed.easytier_ipv4) == "10.144.144.2"
    assert parsed.cloudflared_url == "https://gamerx-mock.trycloudflare.com"
    assert parsed.service_port == 18080
    assert _PAIR_TOKEN.get_secret_value() not in line
    with pytest.raises(ProvisionError, match="signature mismatch"):
        parse_pair_descriptor(line, SecretStr("b" * 43))
    with pytest.raises(ProvisionError, match="invalid pairing"):
        parse_pair_descriptor(_sign(_descriptor() | {"cloudflared_url": "https://unsafe.test"}), _PAIR_TOKEN)
    with pytest.raises(ProvisionError, match="did not return"):
        parse_pair_descriptor("only logs", _PAIR_TOKEN)
    assert parse_pair_descriptor(_sign(_descriptor() | {"easytier_ipv4": None}), _PAIR_TOKEN).cloudflared_url


def _bash() -> str:
    git_bash = Path("C:/Program Files/Git/bin/bash.exe")
    executable = str(git_bash) if sys.platform == "win32" and git_bash.is_file() else shutil.which("bash")
    if executable is None:
        pytest.skip("Bash unavailable")
    return executable


def test_pair_bootstrap_single_line_reconstructs_current_script_and_passes_secrets_via_stdin(tmp_path: Path) -> None:
    stub = tmp_path / "bootstrap.sh"
    stub.write_text('IFS= read -r settings\nprintf "%s" "$settings"\n', encoding="utf-8", newline="\n")
    pair = PairConfig(pair_token=_PAIR_TOKEN, callback_url="https://relay.example.test/return")
    config = SplitDeployConfig(pairing=pair, hf_endpoint="https://mirror.example.test")
    command = SplitRemoteProvisioner(stub).make_bootstrap_command(config)
    assert "\n" not in command
    assert _PAIR_TOKEN.get_secret_value() not in command
    result = subprocess.run([_bash(), "-c", command], capture_output=True, check=True, timeout=10)
    payload = json.loads(base64.b64decode(result.stdout))
    assert payload["pair_token"] == _PAIR_TOKEN.get_secret_value()
    assert payload["network_name"] == pair.room_name
    assert payload["network_secret"] == pair.room_secret.get_secret_value()
    assert payload["callback_url"] == "https://relay.example.test/return"
    assert payload["hf_endpoint"] == "https://mirror.example.test"
    assert payload["model_port"] != payload["service_port"]


def _bootstrap_ast() -> ast.Module:
    wrapper = _BOOTSTRAP.read_text(encoding="utf-8")
    python = wrapper.split("<<'PY'\n", 1)[1].rsplit("\nPY\n", 1)[0]
    return ast.parse(python)


def test_real_bootstrap_and_notebook_are_syntactically_valid_and_ship_the_same_script() -> None:
    subprocess.run([_bash(), "-n", "deploy/colab/bootstrap_pair.sh"], cwd=_REPO, check=True, timeout=10)
    _bootstrap_ast()
    path = _BOOTSTRAP.with_name("lumine2_colab_g4_cached.ipynb")
    notebook = json.loads(path.read_text(encoding="utf-8"))
    assert notebook["nbformat"] == 4 and notebook["nbformat_minor"] == 5
    assert notebook["metadata"]["colab"]["gpuType"] == "G4"
    assert len({cell["id"] for cell in notebook["cells"]}) == len(notebook["cells"])
    code = "\n".join("".join(cell["source"]) for cell in notebook["cells"] if cell["cell_type"] == "code")
    module = ast.parse(code)
    bundle = next(
        ast.literal_eval(node.value)
        for node in module.body
        if isinstance(node, ast.Assign)
        and any(isinstance(target, ast.Name) and target.id == "BOOTSTRAP" for target in node.targets)
    )
    assert gzip.decompress(base64.b64decode(bundle)) == _BOOTSTRAP.read_bytes()
    assert "LUMINE_PAIR_TOKEN" in code and re.search(r"install.*zstd", code)


def test_gateway_auth_and_route_filter_apply_before_forwarding() -> None:
    requested: list[tuple[str, str | None]] = []

    class Model(BaseHTTPRequestHandler):
        def do_GET(self) -> None:
            requested.append((self.path, self.headers.get("Authorization")))
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b'{"status":"ok"}')

        def log_message(self, fmt: str, *args: object) -> None:
            return

    gateway_source = next(
        ast.literal_eval(node.value)
        for node in _bootstrap_ast().body
        if isinstance(node, ast.Assign)
        and any(isinstance(target, ast.Name) and target.id == "GATEWAY" for target in node.targets)
    )
    import socket

    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        gateway_port = sock.getsockname()[1]
    with ThreadingHTTPServer(("127.0.0.1", 0), Model) as model:
        thread = threading.Thread(target=model.serve_forever, kwargs={"poll_interval": 0.02})
        thread.start()
        gateway = subprocess.Popen(
            [sys.executable, "-c", gateway_source, str(gateway_port), str(model.server_port)],
            stdin=subprocess.PIPE,
        )
        try:
            assert gateway.stdin is not None
            gateway.stdin.write(_PAIR_TOKEN.get_secret_value().encode() + b"\n")
            gateway.stdin.close()
            with httpx.Client(base_url=f"http://127.0.0.1:{gateway_port}", trust_env=False) as client:
                deadline = time.monotonic() + 5
                while True:
                    try:
                        assert client.get("/health", timeout=0.3).status_code == 401
                        break
                    except (httpx.ConnectError, httpx.ConnectTimeout):
                        if time.monotonic() >= deadline:
                            raise
                        time.sleep(0.03)
                headers = {"Authorization": f"Bearer {_PAIR_TOKEN.get_secret_value()}"}
                assert client.get("/private", headers=headers).status_code == 404
                assert client.get("/health", headers=headers).json() == {"status": "ok"}
            assert requested == [("/health", None)]
        finally:
            gateway.terminate()
            gateway.wait(timeout=5)
            model.shutdown()
            thread.join(timeout=5)
