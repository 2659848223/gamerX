#!/usr/bin/env bash
set -euo pipefail
IFS= read -r settings
exec python3 -c "$(cat <<'PY'
import base64
import csv
import fcntl
import hashlib
import hmac
import json
import os
import platform
import re
import shutil
import signal
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

UPSTREAM = "https://github.com/LumineResearch/Lumine2.git"
EASYTIER = (
    "https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier-linux-x86_64-v2.6.4.zip",
    "61b659eaedba658fa66fe47d17e1426cdd77e5d02fa15fed447bb4357c09dfd6",
)
CLOUDFLARED = (
    "https://github.com/cloudflare/cloudflared/releases/download/2026.12.0/cloudflared-linux-amd64",
    "55a73f40dfac9bee4a3bde83d8e8ff9364ba35816c4921adca949dc4fb9ba3ef",
)
QUICK_URL = re.compile(r"https://[a-z0-9-]+\.trycloudflare\.com")
TOKEN_PATTERN = re.compile(r"[A-Za-z0-9_-]{32,128}\Z")
SIGNING_CONTEXT = b"lumine-pilot-pair-v1\0"
CACHE_PATHS = (".venv", ".install-cache")
GATEWAY = r"""
import hmac
import http.client
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

listen_port, model_port = map(int, sys.argv[1:])
token = sys.stdin.buffer.readline().strip()
if not token:
    raise SystemExit("Missing gateway credential")
authorized = b"Bearer " + token
routes = {
    ("GET", "/health"),
    ("POST", "/reset"),
    ("POST", "/v1/chat/completions"),
}

class Gateway(BaseHTTPRequestHandler):
    def log_message(self, *args):
        return

    def setup(self):
        super().setup()
        self.connection.settimeout(35)

    def handle_api(self):
        supplied = self.headers.get("Authorization", "").encode("utf-8")
        if not hmac.compare_digest(supplied, authorized):
            self.send_error(401)
            return
        if (self.command, self.path) not in routes:
            self.send_error(404)
            return
        if self.headers.get("Transfer-Encoding"):
            self.send_error(400)
            return
        length = self.headers.get("Content-Length", "0")
        if not length.isascii() or not length.isdigit() or len(length) > 8:
            self.send_error(400)
            return
        size = int(length)
        if size > 2 * 1024 * 1024:
            self.send_error(413)
            return
        request = self.rfile.read(size) if size else None
        if size and len(request) != size:
            self.send_error(400)
            return
        upstream = http.client.HTTPConnection("127.0.0.1", model_port, timeout=600)
        try:
            upstream.request(self.command, self.path, body=request, headers={
                "Content-Type": self.headers.get("Content-Type", "application/json"),
            })
            response = upstream.getresponse()
        except (OSError, http.client.HTTPException):
            upstream.close()
            self.send_error(502)
            return
        try:
            self.send_response(response.status)
            for name in ("Content-Type", "Content-Length"):
                value = response.getheader(name)
                if value is not None:
                    self.send_header(name, value)
            self.send_header("Cache-Control", "no-store")
            self.send_header("Connection", "close")
            self.end_headers()
            while chunk := response.read1(64 * 1024):
                self.wfile.write(chunk)
                self.wfile.flush()
        except (OSError, http.client.HTTPException):
            return
        finally:
            upstream.close()

    do_GET = handle_api
    do_POST = handle_api

with ThreadingHTTPServer(("127.0.0.1", listen_port), Gateway) as server:
    server.serve_forever()
"""


def report(message):
    for secret in secrets_to_hide:
        if secret:
            message = message.replace(secret, "[redacted]")
    print(message, flush=True)


def command_output(args):
    try:
        result = subprocess.run(args, capture_output=True, text=True, timeout=12, check=False)
        return result.stdout if result.returncode == 0 else ""
    except (FileNotFoundError, subprocess.TimeoutExpired):
        return ""


def distro_info():
    os_release = Path("/etc/os-release")
    if not os_release.is_file():
        return {}
    return {
        key: value.strip('"')
        for line in os_release.read_text().splitlines()
        if "=" in line
        for key, value in [line.split("=", 1)]
    }


def existing_directory(path):
    while not path.is_dir():
        path = path.parent
    return path


def model_directory(settings, root):
    if settings.get("model_dir"):
        return Path(settings["model_dir"]).expanduser().absolute()
    model = settings["model_repo"].replace("/", "--")
    revision = settings.get("model_revision")
    suffix = hashlib.sha256(revision.encode()).hexdigest()[:12] if revision else "latest"
    return root / "models" / (model + "-" + suffix)


def model_complete(model):
    if not (model / "config.json").is_file():
        return False
    index = model / "model.safetensors.index.json"
    if not index.is_file():
        return (model / "model.safetensors").is_file()
    try:
        shards = set(json.loads(index.read_text())["weight_map"].values())
        return bool(shards) and all(Path(name).name == name and (model / name).is_file() for name in shards)
    except (OSError, TypeError, KeyError, ValueError):
        return False


def monitor_gpus():
    raw = command_output([
        "nvidia-smi", "--query-gpu=index,name,compute_cap,memory.total,driver_version",
        "--format=csv,noheader,nounits",
    ])
    devices = []
    for columns in csv.reader(raw.splitlines(), skipinitialspace=True):
        if len(columns) != 5:
            continue
        index, name, capability, memory, driver = map(str.strip, columns)
        if index.isdigit() and memory.isdigit():
            devices.append({
                "index": int(index),
                "name": name,
                "compute_capability": capability,
                "memory_mib": int(memory),
                "driver_version": driver,
            })
    return devices


def find_cuda():
    candidates = [
        os.environ.get("CUDA_HOME"),
        os.environ.get("LUMINE_CUDA_HOME"),
        "/usr/local/cuda-13.0",
        "/usr/local/cuda-13.3",
    ]
    if nvcc := shutil.which("nvcc"):
        candidates.append(str(Path(nvcc).resolve().parent.parent))
    for candidate in filter(None, candidates):
        release = command_output([str(Path(candidate) / "bin" / "nvcc"), "--version"])
        match = re.search(r"release (13\.(?:0|3)),", release)
        if match:
            return candidate, match.group(1)
    return None, None


def preflight(settings, root):
    distro = distro_info()
    _, cuda_version = find_cuda()
    return {
        "os_name": platform.system(),
        "machine": platform.machine(),
        "distro_id": distro.get("ID", ""),
        "distro_version": distro.get("VERSION_ID", ""),
        "gpu": monitor_gpus(),
        "cuda_version": cuda_version,
        "disk_free_bytes": shutil.disk_usage(existing_directory(root)).free,
        "model_exists": model_complete(model_directory(settings, root)),
        "install_tools_missing": [tool for tool in ("git", "curl", "c++") if not shutil.which(tool)],
        "can_install_system_packages": os.geteuid() == 0 or bool(shutil.which("sudo") and (
            subprocess.run(
                ["sudo", "-n", "true"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                timeout=10,
            ).returncode == 0
        )),
    }


def run(args, *, env=None, cwd=None):
    with subprocess.Popen(
        args, env=env, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        text=True, errors="replace",
    ) as process:
        for line in process.stdout:
            report(line.rstrip())
        if process.wait():
            raise RuntimeError(f"{Path(args[0]).name} exited with status {process.returncode}")


def download(url, destination, expected=None):
    request = urllib.request.Request(url, headers={"User-Agent": "lumine-pilot"})
    digest = hashlib.sha256()
    with urllib.request.urlopen(request, timeout=45) as response, destination.open("wb") as stream:
        while chunk := response.read(128 * 1024):
            digest.update(chunk)
            stream.write(chunk)
    if expected and not hmac.compare_digest(digest.hexdigest(), expected):
        raise RuntimeError(f"checksum mismatch for {destination.name}")


def fetch_upstream(root, revision):
    repository = root / "Lumine2"
    if not (repository / ".git").is_dir():
        run(["git", "init", "--quiet", str(repository)])
    current = command_output(["git", "-C", str(repository), "rev-parse", "HEAD"]).strip()
    if current and current != revision:
        raise RuntimeError("the deployment directory already contains a different upstream revision")
    if not current:
        run(["git", "-C", str(repository), "fetch", "--quiet", "--depth=1", UPSTREAM, revision])
        run(["git", "-C", str(repository), "checkout", "--quiet", "--detach", revision])
    return repository / "server"


def ensure_model(settings, root, env):
    model = model_directory(settings, root)
    if model_complete(model):
        return model
    if settings.get("model_dir"):
        raise RuntimeError("configured model directory is missing config.json or weights")
    uv = shutil.which("uv")
    if not uv:
        target = root / "bin"
        target.mkdir(exist_ok=True)
        uv = str(target / "uv")
        if not Path(uv).is_file():
            with tempfile.TemporaryDirectory(dir=root) as temp:
                installer = Path(temp) / "uv-install.sh"
                download("https://astral.sh/uv/install.sh", installer)
                run(["sh", str(installer)], env={
                    **env, "UV_INSTALL_DIR": str(target), "UV_NO_MODIFY_PATH": "1",
                })
    args = [
        uv, "tool", "run", "--from", "huggingface_hub", "hf", "download",
        settings["model_repo"], "--local-dir", str(model),
    ]
    if revision := settings.get("model_revision"):
        args.extend(["--revision", revision])
    download_env = {**env, "HF_HOME": str(root / "hf-download"), "HF_HUB_DISABLE_TELEMETRY": "1"}
    if endpoint := settings.get("hf_endpoint"):
        download_env["HF_ENDPOINT"] = endpoint
    if token := settings.get("hf_token"):
        download_env["HF_TOKEN"] = token
    run(args, env=download_env)
    if not model_complete(model):
        raise RuntimeError("checkpoint downloaded without config.json or weights")
    return model


def asset_binary(root, name, release, archive_member=None):
    executable = shutil.which(name)
    if executable:
        return executable
    bin_dir = root / "bin"
    bin_dir.mkdir(exist_ok=True)
    destination = bin_dir / name
    if destination.is_file():
        return str(destination)
    with tempfile.TemporaryDirectory(dir=bin_dir) as temp:
        artifact = Path(temp) / name
        url, expected = release
        download(url, artifact, expected)
        if archive_member:
            with zipfile.ZipFile(artifact) as archive:
                member = next(
                    path for path in archive.namelist() if Path(path).name == archive_member
                )
                with archive.open(member) as source, (Path(temp) / "executable").open("wb") as target:
                    shutil.copyfileobj(source, target)
            artifact = Path(temp) / "executable"
        artifact.chmod(0o700)
        artifact.replace(destination)
    return str(destination)


def cache_archive(settings, server, gpu):
    if not settings.get("drive_cache"):
        return None
    if not shutil.which("zstd"):
        report("zstd unavailable; continuing with the upstream installer")
        return None
    distro = distro_info()
    key = json.dumps([
        settings["upstream_ref"], str(server), platform.machine(),
        distro.get("ID"), distro.get("VERSION_ID"), gpu["name"],
        gpu["compute_capability"], gpu["driver_version"], find_cuda()[1],
    ])
    digest = hashlib.sha256(key.encode()).hexdigest()[:24]
    folder = Path(settings["drive_cache"]).expanduser().absolute()
    folder.mkdir(parents=True, exist_ok=True)
    return folder / f"lumine2-environment-{digest}.tar.zst"


def restore_cache(archive, server):
    if not archive or not archive.is_file() or any((server / name).exists() for name in CACHE_PATHS):
        return False

    def checked(member, destination):
        if member.name.split("/", 1)[0] not in CACHE_PATHS:
            raise tarfile.FilterError("unexpected archive member")
        return tarfile.data_filter(member, destination)

    with tempfile.TemporaryDirectory(dir=server) as staging:
        try:
            with subprocess.Popen(["zstd", "-qdc", "--", str(archive)], stdout=subprocess.PIPE) as decoder:
                with tarfile.open(fileobj=decoder.stdout, mode="r|") as tar:
                    tar.extractall(staging, filter=checked)
                decoder.stdout.close()
                if decoder.wait() != 0:
                    raise RuntimeError("zstd verification failed")
            if not all((Path(staging) / name).is_dir() for name in CACHE_PATHS):
                raise RuntimeError("environment cache is incomplete")
            for name in CACHE_PATHS:
                (Path(staging) / name).replace(server / name)
            report("Restored zstd environment from Drive")
            return True
        except (OSError, tarfile.TarError, RuntimeError, AttributeError):
            report("Drive cache could not be restored; running the upstream installer")
            return False


def save_cache(archive, server):
    if not archive or archive.exists():
        return

    def clean(member):
        if member.name.split("/")[:2] in ([".install-cache", "tmp"], [".install-cache", "huggingface"]):
            return None
        if member.issym() and os.path.isabs(member.linkname):
            target = Path(member.linkname)
            if not target.is_relative_to(server):
                return None
            member.linkname = os.path.relpath(target, (server / member.name).parent)
        return member

    with tempfile.NamedTemporaryFile(dir=archive.parent, delete=False) as target:
        temporary = Path(target.name)
        try:
            with subprocess.Popen(["zstd", "-q", "-T0", "-3", "-c"], stdin=subprocess.PIPE, stdout=target) as encoder:
                with tarfile.open(fileobj=encoder.stdin, mode="w|") as tar:
                    for name in CACHE_PATHS:
                        tar.add(server / name, arcname=name, filter=clean)
                encoder.stdin.close()
                if encoder.wait() != 0:
                    raise RuntimeError("zstd compression failed")
            target.close()
            temporary.replace(archive)
            report("Saved zstd environment to Drive")
        except (OSError, RuntimeError, tarfile.TarError):
            report("Drive cache could not be saved; the local installation is usable")
        finally:
            temporary.unlink(missing_ok=True)


def ensure_environment(settings, root, server, gpu, env):
    archive = cache_archive(settings, server, gpu)
    restored = restore_cache(archive, server)
    if restored and not (server / ".venv" / "bin" / "python").exists():
        for name in CACHE_PATHS:
            (server / name).replace(server / (name + f".invalid-{time.time_ns()}"))
        restored = False
    model = ensure_model(settings, root, env)
    # Cached launch.env uses these same absolute paths. Verify the restored environment
    # with the upstream smoke checks before skipping the upstream installer.
    cuda_home, _ = find_cuda()
    cached = server / ".venv" / "bin" / "python"
    if restored and cuda_home:
        env = {
            **env,
            "CUDA_HOME": cuda_home,
            "PATH": cuda_home + "/bin:" + env.get("PATH", ""),
            "LD_LIBRARY_PATH": cuda_home + "/lib64:" + env.get("LD_LIBRARY_PATH", ""),
        }
        try:
            run([str(cached), "-m", "sash.check_install", "--smoke"], cwd=server, env=env)
            return model
        except RuntimeError:
            report("Cached smoke check failed; refreshing dependencies with the upstream installer")
    if not cuda_home:
        (server / ".install-cache" / "launch.env").unlink(missing_ok=True)
    run(["bash", "install.sh", "--model-path", str(model)], env=env, cwd=server)
    save_cache(archive, server)
    return model


def start(args, log_path, *, env=None, cwd=None, secret=None):
    with (log_path or Path(os.devnull)).open("wb") as log:
        process = subprocess.Popen(
            args, env=env, cwd=cwd, stdout=log, stderr=log,
            stdin=subprocess.PIPE if secret else subprocess.DEVNULL, start_new_session=True,
        )
    if secret:
        process.stdin.write(secret.encode() + b"\n")
        process.stdin.close()
    return process


def stop_process(process):
    if process.poll() is None:
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except ProcessLookupError:
            return


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def ready(url, token=None):
    headers = {"Authorization": "Bearer " + token} if token else {}
    request = urllib.request.Request(url + "/health", headers=headers)
    try:
        handlers = [NoRedirect()]
        if url.startswith("http://127.0.0.1:"):
            handlers.append(urllib.request.ProxyHandler({}))
        with urllib.request.build_opener(*handlers).open(request, timeout=2) as response:
            return json.loads(response.read(65536)).get("status") == "ok"
    except (OSError, ValueError):
        return False


def wait_ready(origin, process, timeout, token=None):
    deadline = time.monotonic() + timeout
    while process.poll() is None and time.monotonic() < deadline:
        if ready(origin, token):
            return True
        time.sleep(1)
    return False


def allocate_ports(settings):
    for port in (settings["model_port"], settings["service_port"]):
        with socket.socket() as probe:
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                raise RuntimeError(f"local TCP port {port} is already in use") from None


def publish_quick_tunnel(process, log_path, token):
    deadline = time.monotonic() + 40
    while process.poll() is None and time.monotonic() < deadline:
        match = QUICK_URL.search(log_path.read_text(encoding="utf-8", errors="replace"))
        if match and ready(match.group(), token):
            return match.group()
        time.sleep(1)
    return None


def publish_pair(settings, easytier, cloudflared):
    descriptor = {
        "version": 1, "easytier_ipv4": easytier, "service_port": settings["service_port"],
        "cloudflared_url": cloudflared, "issued_at": int(time.time()),
    }
    raw = json.dumps(descriptor, separators=(",", ":")).encode()
    payload = base64.urlsafe_b64encode(raw).decode()
    signature = hmac.digest(settings["pair_token"].encode(), SIGNING_CONTEXT + raw, "sha256").hex()
    if callback := settings.get("callback_url"):
        request = urllib.request.Request(
            callback, data=json.dumps({"payload": payload, "signature": signature}).encode(),
            headers={"Content-Type": "application/json"}, method="POST",
        )
        try:
            if not callback.startswith("https://"):
                raise ValueError("callback must use HTTPS")
            with urllib.request.build_opener(NoRedirect()).open(request, timeout=10):
                report("Pairing callback delivered")
        except (OSError, ValueError):
            report("Pairing callback unavailable; use the signed pairing output")
    print("LUMINE_PAIR " + payload + " " + signature, flush=True)


def deploy(settings, root):
    if not TOKEN_PATTERN.fullmatch(settings["pair_token"]):
        raise ValueError("pairing needs a randomly generated token of at least 32 characters")
    if settings["model_port"] == settings["service_port"]:
        raise ValueError("model and gateway need separate loopback ports")
    report("Checking Linux, CUDA and NVIDIA GPU")
    info = preflight(settings, root)
    if info["os_name"] != "Linux" or info["machine"] != "x86_64":
        raise RuntimeError("the remote bootstrap requires Linux x86_64")
    devices = [gpu for gpu in info["gpu"] if gpu["compute_capability"] in {"9.0", "12.0"}]
    if not devices:
        raise RuntimeError("automatic installation requires a visible SM90 or SM120 NVIDIA GPU")
    device = max(devices, key=lambda gpu: gpu["memory_mib"])
    auto_install = (
        info["distro_id"] == "ubuntu"
        and info["distro_version"] in {"22.04", "24.04"}
        and info["can_install_system_packages"]
    )
    if not auto_install and (not info["cuda_version"] or info["install_tools_missing"]):
        raise RuntimeError("install CUDA Toolkit 13.0/13.3 and the Linux build tools first")
    if not shutil.which("git"):
        as_root = [] if os.geteuid() == 0 else ["sudo", "-n"]
        run(as_root + ["apt-get", "update"])
        run(as_root + ["apt-get", "install", "-y", "git", "ca-certificates"])
    env = {**os.environ, "DEBIAN_FRONTEND": "noninteractive", "CUDA_VISIBLE_DEVICES": str(device["index"])}
    for secret in ("HF_TOKEN", "HUGGING_FACE_HUB_TOKEN", "ET_NETWORK_SECRET", "LUMINE_PAIR_TOKEN"):
        env.pop(secret, None)
    report(f"Using {device['name']} (SM {device['compute_capability']}, {device['memory_mib']} MiB)")
    server = fetch_upstream(root, settings["upstream_ref"])
    model_port, service_port = settings["model_port"], settings["service_port"]
    allocate_ports(settings)
    model = ensure_environment(settings, root, server, device, env)
    logs = root / "logs"
    logs.mkdir(exist_ok=True)
    processes = []
    published = False
    try:
        origin = f"http://127.0.0.1:{model_port}"
        model_log = logs / "lumine2.log"
        engine = start(
            ["bash", "start.sh", "--idle-reset-secs", str(settings["idle_reset_s"])],
            model_log, cwd=server, env={
                **env, "SERVER_HOST": "127.0.0.1", "PORT": str(model_port),
                "MODEL_PATH": str(model), "MAX_LEN": str(settings["max_len"]),
            },
        )
        processes.append(engine)
        report("Waiting for Lumine 2 to warm up")
        if not wait_ready(origin, engine, settings["startup_timeout_s"]):
            raise RuntimeError(f"Lumine 2 /health did not become ready; see {model_log}")
        gateway_origin = f"http://127.0.0.1:{service_port}"
        token = settings["pair_token"]
        gateway = start(
            [sys.executable, "-c", GATEWAY, str(service_port), str(model_port)],
            logs / "gateway.log", env=env, secret=token,
        )
        processes.append(gateway)
        if not wait_ready(gateway_origin, gateway, 15, token):
            raise RuntimeError("authenticated loopback gateway did not become healthy")
        easytier = None
        try:
            executable = asset_binary(root, "easytier-core", EASYTIER, "easytier-core")
            args = [
                executable, "--no-tun", "--ipv4", settings["easytier_ipv4"],
                "--network-name", settings["network_name"], "--tcp-whitelist", str(service_port),
            ]
            if settings["peers"]:
                args.extend(["--peers", *settings["peers"]])
            # EasyTier can dump its startup configuration, including the network secret.
            peer = start(args, None, env={
                **{key: value for key, value in env.items() if not key.startswith("ET_")},
                "ET_NETWORK_SECRET": settings["network_secret"],
                "ET_CONSOLE_LOG_LEVEL": "off",
                "ET_FILE_LOG_LEVEL": "off",
            })
            processes.append(peer)
            time.sleep(1)
            if peer.poll() is None:
                easytier = settings["easytier_ipv4"]
        except (OSError, RuntimeError, StopIteration, zipfile.BadZipFile):
            report("EasyTier unavailable; trying Cloudflare")
        cloudflared = None
        if settings["publish_cloudflared"]:
            try:
                executable = asset_binary(root, "cloudflared", CLOUDFLARED)
                cloud_log = logs / "cloudflared.log"
                cloud_home = root / "cloudflared-home"
                cloud_home.mkdir(exist_ok=True)
                cloud = start(
                    [executable, "tunnel", "--no-autoupdate", "--protocol", "http2", "--url", gateway_origin],
                    cloud_log, env={**env, "HOME": str(cloud_home)},
                )
                processes.append(cloud)
                cloudflared = publish_quick_tunnel(cloud, cloud_log, token)
                if cloudflared is None:
                    stop_process(cloud)
                    report("Cloudflare route did not become ready; see cloudflared.log")
            except (OSError, RuntimeError):
                report("Cloudflare route unavailable")
        if easytier is None and cloudflared is None:
            raise RuntimeError("neither tunnel published a route")
        publish_pair(settings, easytier, cloudflared)
        published = True
    finally:
        if not published:
            for process in reversed(processes):
                stop_process(process)


def main():
    global secrets_to_hide
    settings = json.loads(base64.b64decode(sys.stdin.buffer.readline(), validate=False))
    secrets_to_hide = tuple(settings.get(key) for key in ("pair_token", "network_secret", "hf_token"))
    root = Path(settings["install_root"]).expanduser().absolute()
    if "--preflight" in sys.argv[1:]:
        print("LUMINE_PREFLIGHT " + json.dumps(preflight(settings, root)), flush=True)
        return
    os.umask(0o077)
    root.mkdir(parents=True, exist_ok=True)
    with (root / "deploy.lock").open("a") as lease:
        fcntl.flock(lease, fcntl.LOCK_EX | fcntl.LOCK_NB)
        deploy(settings, root)


def interrupted(_signal, _frame):
    raise KeyboardInterrupt


secrets_to_hide = ()
signal.signal(signal.SIGTERM, interrupted)
signal.signal(signal.SIGHUP, interrupted)
try:
    main()
except KeyboardInterrupt:
    report("Remote bootstrap interrupted")
    sys.exit(130)
except (OSError, ValueError, RuntimeError, KeyError) as error:
    report(f"Error: {error}")
    sys.exit(1)
PY
)" "$@" <<< "$settings"
