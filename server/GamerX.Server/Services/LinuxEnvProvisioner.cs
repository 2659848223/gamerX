using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GamerX.Server.Services;

/// <summary>
/// Provisions a Linux CUDA server completely offline from GitHub using the patched llama.cpp +
/// LumineEngine source embedded inside gamerXserver:
/// 1) Detects GPU (nvidia-smi) & CUDA toolkit (nvcc).
/// 2) Extracts embedded gamerx_native_src.tar.gz and compiles libgamerx_infer.so natively against
///    the host's CUDA toolkit & GPU architecture (cached by SHA256; builds only once).
/// 3) Downloads the user-configured Lumine2 + mmproj-Lumine2 GGUF checkpoints from the configured repo.
/// 4) Loads libgamerx_infer.so + GGUF weights directly in-process via NativeLumineEngine (ACTION_GRAMMAR + MTP).
/// 5) Checks/prepares the Gamescope + PipeWire + MediaMTX + uinput stack for Hosted mode (optional).
/// </summary>
public sealed class LinuxEnvProvisioner
{
    private static readonly Regex CmakePctRegex = new(@"\[\s*(\d+)%\]", RegexOptions.Compiled);
    private static readonly Regex NinjaStepRegex = new(@"^\[\s*(\d+)\s*/\s*(\d+)\s*\]", RegexOptions.Compiled);

    private readonly ServerStorageService _storage;
    private readonly NativeLumineEngine _native;
    private readonly LumineInferenceClient _infer;
    private readonly LinuxDisplayAndInput _io;
    private readonly object _mu = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly List<string> _log = new();
    private Task? _runningTask;
    private bool _pendingReload;

    public string Status { get; private set; } = "idle";
    public string CurrentStep { get; private set; } = string.Empty;
    public bool HostedStackAvailable { get; private set; } = true;

    public LinuxEnvProvisioner(
        ServerStorageService storage,
        NativeLumineEngine native,
        LumineInferenceClient infer,
        LinuxDisplayAndInput io)
    {
        _storage = storage;
        _native = native;
        _infer = infer;
        _io = io;
    }

    public IReadOnlyList<string> GetLogSnapshot()
    {
        lock (_mu) return _log.ToList();
    }

    public void TriggerIfNeeded()
    {
        if (!OperatingSystem.IsLinux() || !_storage.Config.AutoBootstrap) return;
        TriggerAsync(forceRestartInference: false);
    }

    public Task TriggerAsync(bool forceRestartInference = false)
    {
        lock (_mu)
        {
            if (forceRestartInference) _pendingReload = true;
            if (_runningTask != null && !_runningTask.IsCompleted)
                return _runningTask;
            bool reload = _pendingReload;
            _pendingReload = false;
            _runningTask = Task.Run(() => RunProvisionLoopAsync(reload));
            return _runningTask;
        }
    }

    private async Task RunProvisionLoopAsync(bool initialForceReload)
    {
        bool reload = initialForceReload;
        while (true)
        {
            await _runGate.WaitAsync();
            try
            {
                await RunProvisionAsync(reload);
            }
            finally
            {
                _runGate.Release();
            }

            lock (_mu)
            {
                if (!_pendingReload) return;
                _pendingReload = false;
                reload = true;
            }
        }
    }

    private void SetStep(string step)
    {
        CurrentStep = step;
        Log(step);
    }

    private void Log(string msg)
    {
        if (msg.StartsWith("@@STEP:", StringComparison.Ordinal))
        {
            CurrentStep = msg["@@STEP:".Length..].Trim();
            msg = CurrentStep;
        }
        else
        {
            // Surface real CMake/Ninja build progress percentages live
            var mNinja = NinjaStepRegex.Match(msg);
            if (mNinja.Success &&
                int.TryParse(mNinja.Groups[1].Value, out int cur) &&
                int.TryParse(mNinja.Groups[2].Value, out int tot) && tot > 0)
            {
                int pct = Math.Clamp(cur * 100 / tot, 0, 100);
                CurrentStep = $"2/4 编译内嵌 CUDA 推理核心 ({pct}% · {cur}/{tot})";
            }
            else
            {
                var mPct = CmakePctRegex.Match(msg);
                if (mPct.Success)
                    CurrentStep = $"2/4 编译内嵌 CUDA 推理核心 ({mPct.Groups[1].Value}%)";
            }
        }

        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        Console.WriteLine($"[gamerXserver:bootstrap] {msg}");
        lock (_mu)
        {
            _log.Add(line);
            if (_log.Count > 200) _log.RemoveAt(0);
        }
    }

    private async Task RunProvisionAsync(bool forceReloadModel)
    {
        if (!OperatingSystem.IsLinux())
        {
            Status = "ready (non-linux dev host)";
            CurrentStep = "就绪";
            return;
        }

        Status = "provisioning";
        try
        {
            string binDir = Path.Combine(_storage.RootDir, "bin");
            string nativeDir = Path.Combine(_storage.RootDir, "native");
            string modelsDir = _storage.Config.ModelsDir;
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(nativeDir);
            Directory.CreateDirectory(modelsDir);

            // Step 1/4: GPU check
            SetStep("1/4 检测 GPU 环境");
            string gpu = _infer.ProbeGpuInfo();
            Log($"GPU 检测: {gpu}");

            // Step 2/4: Compile embedded libgamerx_infer.so if not already built for this source hash
            string soPath = await EnsureEmbeddedInferenceLibraryAsync(nativeDir);

            // Step 3/4: Download user-configured Lumine2 + mmproj-Lumine2 GGUF
            string modelPath = Path.Combine(modelsDir, _storage.Config.DefaultModelFile);
            string mmprojPath = Path.Combine(modelsDir, _storage.Config.DefaultProjectorFile);
            await EnsureModelFilesAsync(binDir, modelPath, mmprojPath);

            // Step 4/4: Load model directly in-process via P/Invoke
            bool needLoad = forceReloadModel ||
                !_native.IsModelLoaded ||
                !string.Equals(_native.LoadedModelFile, Path.GetFileName(modelPath), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_native.LoadedProjectorFile, Path.GetFileName(mmprojPath), StringComparison.OrdinalIgnoreCase);

            if (needLoad)
            {
                if (_native.IsModelLoaded) _native.UnloadModel();
                SetStep($"4/4 正在加载 {Path.GetFileName(modelPath)} 到显存 (Ctx={_storage.Config.NCtx}, KV={_storage.Config.KvCacheType}, ubatch={_storage.Config.NUbatch}, GPU层={_storage.Config.NGpuLayers})...");
                if (!_native.LoadModel(
                    soPath, modelPath, mmprojPath,
                    nGpuLayers: _storage.Config.NGpuLayers, nCtx: _storage.Config.NCtx, flashAttn: true,
                    out string loadErr,
                    kvCacheType: _storage.Config.KvCacheType,
                    nUbatch: _storage.Config.NUbatch,
                    temperature: _storage.Config.Temperature,
                    topP: _storage.Config.TopP))
                {
                    throw new InvalidOperationException($"加载模型失败: {loadErr}");
                }
                Log($"内嵌 CUDA 推理核心加载成功: {_native.LoadedModelFile} + {_native.LoadedProjectorFile} | GPU层={_storage.Config.NGpuLayers} ctx={_storage.Config.NCtx} KV={_storage.Config.KvCacheType} ubatch={_storage.Config.NUbatch} temp={_storage.Config.Temperature:F2} topP={_storage.Config.TopP:F2} ({_native.BackendInfo})");
            }

            // Optional Hosted display/input stack check (does not block Split mode)
            if (_io.IsUinputReady && _io.IsRtspReady)
            {
                HostedStackAvailable = true;
                Log("Gamescope RTSP 与 uinput.sock 已就绪，直接复用现有托管栈。");
            }
            else
            {
                await TryProvisionGamescopeStackAsync(binDir);
            }

            Status = HostedStackAvailable ? $"ready ({_native.LoadedModelFile})" : $"split-only ({_native.LoadedModelFile})";
            CurrentStep = HostedStackAvailable ? "已就绪" : "已就绪（远程推理）";
            Log($"环境部署完成: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"error: {ex.Message}";
            CurrentStep = $"部署失败：{ex.Message}";
            Log($"自动环境部署异常: {ex.Message}");
        }
    }

    private async Task<string> EnsureEmbeddedInferenceLibraryAsync(string nativeDir)
    {
        string soPath = Path.Combine(nativeDir, "libgamerx_infer.so");
        string shaMarkerPath = Path.Combine(nativeDir, "src.sha256");

        using var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("gamerx_native_src.tar.gz")
            ?? throw new InvalidOperationException("gamerXserver 缺少内嵌原生推理源码资源 gamerx_native_src.tar.gz");

        byte[] tarBytes;
        using (var ms = new MemoryStream())
        {
            await resStream.CopyToAsync(ms);
            tarBytes = ms.ToArray();
        }

        string expectedSha = Convert.ToHexString(SHA256.HashData(tarBytes)).ToLowerInvariant();
        if (File.Exists(soPath) && File.Exists(shaMarkerPath) &&
            string.Equals(File.ReadAllText(shaMarkerPath).Trim(), expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            SetStep("2/4 内嵌 CUDA 推理核心已编译，跳过构建");
            return soPath;
        }

        SetStep("2/4 解压内嵌 llama.cpp + LumineEngine 源码...");
        string tarPath = Path.Combine(nativeDir, "gamerx_native_src.tar.gz");
        string srcDir = Path.Combine(nativeDir, "src");
        string buildDir = Path.Combine(nativeDir, "build");
        await File.WriteAllBytesAsync(tarPath, tarBytes);

        string scriptPath = Path.Combine(nativeDir, "build_native.sh");
        string buildScript = BuildNativeCompileScript(tarPath, srcDir, buildDir, soPath);
        await File.WriteAllTextAsync(scriptPath, buildScript, new UTF8Encoding(false));

        var (exitCode, output) = await RunShellAsync($"chmod +x \"{scriptPath}\" && bash \"{scriptPath}\"", timeoutMs: 20 * 60 * 1000);
        if (exitCode != 0 || !File.Exists(soPath))
        {
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string lastErr = lines.LastOrDefault(l => l.Contains("fatal error:", StringComparison.OrdinalIgnoreCase) || l.Contains("error:", StringComparison.OrdinalIgnoreCase))
                ?? lines.LastOrDefault(l => !l.StartsWith("@@STEP:", StringComparison.Ordinal))
                ?? $"exit {exitCode}";
            throw new InvalidOperationException($"编译内嵌推理核心失败: {lastErr}");
        }

        await File.WriteAllTextAsync(shaMarkerPath, expectedSha);
        SetStep("2/4 内嵌 CUDA 推理核心编译完成");
        return soPath;
    }

    private async Task EnsureModelFilesAsync(string binDir, string modelPath, string mmprojPath)
    {
        if (File.Exists(modelPath) && new FileInfo(modelPath).Length > 0 &&
            File.Exists(mmprojPath) && new FileInfo(mmprojPath).Length > 0)
        {
            SetStep("3/4 模型权重已存在，跳过下载");
            return;
        }

        string repo = _storage.Config.ModelRepoUrl.TrimEnd('/');
        if (!File.Exists(modelPath) || new FileInfo(modelPath).Length == 0)
        {
            string file = Path.GetFileName(modelPath);
            string url = $"{repo}/resolve/main/{Uri.EscapeDataString(file)}";
            await ParallelFileDownloader.DownloadFileAsync(
                url, modelPath, $"3/4 下载 {file}", SetStep, Log);
        }

        if (!File.Exists(mmprojPath) || new FileInfo(mmprojPath).Length == 0)
        {
            string file = Path.GetFileName(mmprojPath);
            string url = $"{repo}/resolve/main/{Uri.EscapeDataString(file)}";
            await ParallelFileDownloader.DownloadFileAsync(
                url, mmprojPath, $"3/4 下载 {file}", SetStep, Log);
        }
    }

    private async Task TryProvisionGamescopeStackAsync(string binDir)
    {
        string uinputScript = Path.Combine(binDir, "uinput_daemon.py");
        if (!File.Exists(uinputScript))
            await File.WriteAllTextAsync(uinputScript, UinputDaemonPy, new UTF8Encoding(false));

        string scriptPath = Path.Combine(binDir, "bootstrap_gamescope.sh");
        string script = BuildGamescopeBootstrapScript(binDir, uinputScript, _storage.Config.UinputSocketPath);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false));

        var (exitCode, output) = await RunShellAsync($"chmod +x \"{scriptPath}\" && bash \"{scriptPath}\"", timeoutMs: 10 * 60 * 1000);
        if (exitCode != 0)
        {
            HostedStackAvailable = false;
            Log($"托管显示栈未启用（远程服务器模式不受影响）: {output.Trim()}");
        }
        else
        {
            HostedStackAvailable = _io.IsUinputReady || _io.IsRtspReady;
            Log("Gamescope + PipeWire + MediaMTX + uinput 托管栈已就绪。");
        }
    }

    private async Task<(int ExitCode, string Output)> RunShellAsync(string cmd, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            ArgumentList = { "-lc", cmd },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "failed to start bash");

        var sb = new StringBuilder();
        var outTask = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync() is { } line)
            {
                sb.AppendLine(line);
                Log(line);
            }
        });
        var errTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync() is { } line)
            {
                sb.AppendLine(line);
                Log(line);
            }
        });

        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask);
            return (proc.ExitCode, sb.ToString());
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "timeout");
        }
    }

    private static string BuildNativeCompileScript(string tarPath, string srcDir, string buildDir, string soPath) => $$"""
#!/usr/bin/env bash
set -euo pipefail

export PATH="/usr/local/cuda/bin:${PATH:-}"
TAR_PATH="{{tarPath}}"
SRC_DIR="{{srcDir}}"
BUILD_DIR="{{buildDir}}"
SO_PATH="{{soPath}}"

SUDO=""
if (( EUID != 0 )) && command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
  SUDO="sudo -n"
fi

# Ensure cmake + C++ compiler exist (make is standard; ninja is optional)
NEED_TOOLS=()
command -v cmake >/dev/null 2>&1 || NEED_TOOLS+=(cmake)
command -v g++ >/dev/null 2>&1 || NEED_TOOLS+=(g++ build-essential)
if ! command -v make >/dev/null 2>&1 && ! command -v ninja >/dev/null 2>&1; then
  NEED_TOOLS+=(make)
fi
if (( ${#NEED_TOOLS[@]} > 0 )) && command -v apt-get >/dev/null 2>&1; then
  echo "@@STEP:2/4 安装本地编译工具 (${NEED_TOOLS[*]})..."
  $SUDO apt-get -o DPkg::Lock::Timeout=60 update -qq
  $SUDO DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=60 install -y --no-install-recommends "${NEED_TOOLS[@]}"
fi

if ! command -v nvcc >/dev/null 2>&1; then
  echo "未找到 nvcc（CUDA Toolkit 编译器），请确认 CUDA 已安装并在 PATH 中" >&2
  exit 1
fi

TMP_SRC="${SRC_DIR}.unpack"
rm -rf "$TMP_SRC"
mkdir -p "$TMP_SRC" "$SRC_DIR" "$BUILD_DIR"
tar -xzf "$TAR_PATH" -C "$TMP_SRC"
# Sync only changed/missing files so interrupted builds reuse already-compiled CUDA objects!
if command -v rsync >/dev/null 2>&1; then
  rsync -a --checksum --delete "$TMP_SRC/" "$SRC_DIR/"
else
  (cd "$TMP_SRC" && find . -type d -exec mkdir -p "$SRC_DIR/{}" \;)
  (cd "$TMP_SRC" && find . -type f | while IFS= read -r f; do
    if [[ ! -f "$SRC_DIR/$f" ]] || ! cmp -s "$f" "$SRC_DIR/$f"; then
      cp -f "$f" "$SRC_DIR/$f"
    fi
  done)
fi
rm -rf "$TMP_SRC"

# Detect exact GPU compute capability (e.g. 89 for RTX 4090, 86 for 3090, 75 for 2080 Ti) for fast single-arch build
CUDA_ARCH=$(nvidia-smi --query-gpu=compute_cap --format=csv,noheader 2>/dev/null | head -n 1 | tr -d ' .' || true)
if [[ ! "$CUDA_ARCH" =~ ^[0-9]+$ ]]; then
  CUDA_ARCH="native"
fi

GEN_ARGS=()
if command -v ninja >/dev/null 2>&1; then
  GEN_ARGS=(-G Ninja)
fi

echo "@@STEP:2/4 配置内嵌 CUDA 推理核心 (SM${CUDA_ARCH})..."
cmake -S "$SRC_DIR" -B "$BUILD_DIR" "${GEN_ARGS[@]}" \
  -DCMAKE_BUILD_TYPE=Release \
  -DGGML_CUDA=ON \
  -DCMAKE_CUDA_ARCHITECTURES="$CUDA_ARCH"

JOBS=$(nproc 2>/dev/null || echo 4)
[ "$JOBS" -gt 12 ] && JOBS=12
echo "@@STEP:2/4 编译内嵌 CUDA 推理核心 (${JOBS} 线程)..."
cmake --build "$BUILD_DIR" --target gamerx_infer -j "$JOBS"

BUILT_SO=$(find "$BUILD_DIR" -maxdepth 3 -name 'libgamerx_infer.so' | head -n 1 || true)
if [[ -z "$BUILT_SO" || ! -f "$BUILT_SO" ]]; then
  echo "编译完成但未找到 libgamerx_infer.so" >&2
  exit 1
fi
cp -f "$BUILT_SO" "$SO_PATH"
rm -rf "$BUILD_DIR" "$SRC_DIR" "$TAR_PATH"
""";

    private static string BuildGamescopeBootstrapScript(string binDir, string uinputPy, string uinputSock) => $$"""
#!/usr/bin/env bash
set -euo pipefail

BIN_DIR="{{binDir}}"
UINPUT_PY="{{uinputPy}}"
UINPUT_SOCK="{{uinputSock}}"
SUDO=""
if (( EUID != 0 )); then
  if command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
    SUDO="sudo -n"
  else
    echo "需要 root 或免密 sudo 权限才能自动部署 Gamescope + uinput 托管栈" >&2
    exit 1
  fi
fi

VK_ICD=""
for f in /etc/vulkan/icd.d/nvidia_icd.json /usr/share/vulkan/icd.d/nvidia_icd.json; do
  [[ -f "$f" ]] && VK_ICD="$f" && break
done
if [[ -z "$VK_ICD" ]]; then
  echo "未检测到 NVIDIA Vulkan ICD (nvidia_icd.json)，纯 compute CUDA 容器仅运行远程服务器推理模式" >&2
  exit 1
fi
if [[ ! -c /dev/uinput ]]; then
  $SUDO modprobe uinput 2>/dev/null || true
fi
if [[ ! -c /dev/uinput ]]; then
  echo "未检测到 /dev/uinput 设备，纯 compute 容器仅运行远程服务器推理模式" >&2
  exit 1
fi

if command -v apt-get >/dev/null 2>&1; then
  NEED_PKGS=()
  command -v gamescope >/dev/null 2>&1 || NEED_PKGS+=(gamescope)
  command -v pipewire >/dev/null 2>&1 || NEED_PKGS+=(pipewire wireplumber pipewire-pulse)
  command -v ffmpeg >/dev/null 2>&1 || NEED_PKGS+=(ffmpeg)
  python3 -c 'import evdev' 2>/dev/null || NEED_PKGS+=(python3-evdev)
  if (( ${#NEED_PKGS[@]} > 0 )); then
    echo "@@STEP:4/4 安装托管组件 (${NEED_PKGS[*]})..."
    $SUDO apt-get update -qq
    $SUDO DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends "${NEED_PKGS[@]}"
  fi
fi

if [[ ! -S "$UINPUT_SOCK" ]]; then
  echo "@@STEP:4/4 启动 uinput 虚拟键鼠守护进程..."
  $SUDO mkdir -p "$(dirname "$UINPUT_SOCK")"
  $SUDO nohup /usr/bin/python3 "$UINPUT_PY" \
    --socket "$UINPUT_SOCK" \
    --device-env "$(dirname "$UINPUT_SOCK")/devices.env" \
    --gid "$(id -g)" \
    > "$BIN_DIR/uinput.log" 2>&1 < /dev/null &
  for ((i=0; i<30; i++)); do
    [[ -S "$UINPUT_SOCK" ]] && break
    sleep 0.2
  done
fi

echo "Gamescope/uinput host prerequisites ready (VK_ICD=$VK_ICD)"
""";

    private const string UinputDaemonPy = """
#!/usr/bin/env python3
import argparse, asyncio, json, os, signal, subprocess
from pathlib import Path
from time import monotonic_ns
from typing import Any

KEYBOARD_NAME = "lumine-pilot keyboard"
POINTER_NAME = "lumine-pilot pointer"
BUTTONS = frozenset({"BTN_LEFT", "BTN_RIGHT", "BTN_MIDDLE"})
KEYS = frozenset(
    ["KEY_" + c for c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"]
    + [f"KEY_F{i}" for i in range(1, 13)]
    + ["KEY_" + n for n in (
        "ESC TAB CAPSLOCK LEFTSHIFT LEFTCTRL LEFTALT RIGHTSHIFT RIGHTCTRL RIGHTALT SPACE ENTER "
        "BACKSPACE INSERT DELETE HOME END PAGEUP PAGEDOWN UP DOWN LEFT RIGHT SYSRQ SEMICOLON "
        "EQUAL COMMA MINUS DOT SLASH GRAVE LEFTBRACE BACKSLASH RIGHTBRACE APOSTROPHE"
    ).split()]
)

def normalize_update(data: object):
    if not isinstance(data, dict): raise ValueError("invalid input message")
    keys = data.get("keys")
    if not isinstance(keys, list) or len(keys) > len(KEYS | BUTTONS) or any(
        not isinstance(k, str) or k not in (KEYS | BUTTONS) for k in keys
    ):
        raise ValueError("invalid input key")
    dx, dy, wheel, deadline = (data.get(k) for k in ("dx", "dy", "wheel", "deadline_ns"))
    if any(type(v) is not int for v in (dx, dy, wheel, deadline)):
        raise ValueError("relative events must be integers")
    if not (-10000 <= dx <= 10000 and -10000 <= dy <= 10000 and -120 <= wheel <= 120):
        raise ValueError("relative input out of range")
    if not 0 < deadline - monotonic_ns() <= 100_000_000:
        raise ValueError("input window expired")
    return frozenset(keys), dx, dy, wheel

class Inputs:
    def __init__(self, ecodes: Any, keyboard: Any, pointer: Any) -> None:
        self.ecodes, self.keyboard, self.pointer = ecodes, keyboard, pointer
        self.held: frozenset[str] = frozenset()
    def update(self, keys: frozenset[str], dx: int, dy: int, wheel: int) -> None:
        for group, state in ((self.held - keys, 0), (keys - self.held, 1)):
            for key in sorted(group):
                dev = self.pointer if key in BUTTONS else self.keyboard
                dev.write(self.ecodes.EV_KEY, self.ecodes.ecodes[key], state)
                self.held = (self.held | {key}) if state else (self.held - {key})
        for axis, delta in ((self.ecodes.REL_X, dx), (self.ecodes.REL_Y, dy), (self.ecodes.REL_WHEEL, wheel)):
            if delta: self.pointer.write(self.ecodes.EV_REL, axis, delta)
        self.keyboard.syn()
        self.pointer.syn()
    def release(self) -> None:
        self.update(frozenset(), 0, 0, 0)

class InputServer:
    def __init__(self, inputs: Inputs) -> None:
        self.inputs = inputs
        self.owner = None
    async def serve(self, reader, writer):
        try:
            while line := await reader.readline():
                pkt = json.loads(line)
                op = pkt.get("op")
                if op == "state" and self.owner in (None, writer):
                    upd = normalize_update(pkt)
                    self.owner = writer
                    self.inputs.update(*upd)
                elif op == "release" and self.owner in (None, writer):
                    self.inputs.release()
                elif op != "ping":
                    raise ValueError("unrecognized op")
                writer.write(b"ok\n")
                await writer.drain()
        except (ValueError, OSError):
            writer.write(b"error\n")
        finally:
            try:
                if self.owner is writer:
                    self.owner = None
                    self.inputs.release()
            finally:
                writer.close()

async def main(args):
    from evdev import UInput, ecodes
    kb_caps = {ecodes.EV_KEY: [ecodes.ecodes[k] for k in sorted(KEYS)]}
    pt_caps = {ecodes.EV_KEY: [ecodes.ecodes[k] for k in sorted(BUTTONS)],
               ecodes.EV_REL: [ecodes.REL_X, ecodes.REL_Y, ecodes.REL_WHEEL]}
    stopped = asyncio.Event()
    for s in (signal.SIGTERM, signal.SIGINT):
        asyncio.get_running_loop().add_signal_handler(s, stopped.set)
    with UInput(kb_caps, name=KEYBOARD_NAME) as kb, UInput(pt_caps, name=POINTER_NAME) as pt:
        inputs = Inputs(ecodes, kb, pt)
        paths = (Path(kb.device.path), Path(pt.device.path))
        subprocess.run(["udevadm", "settle", "--timeout=5"], check=False, timeout=6)
        for p in paths:
            os.chown(p, 0, args.gid)
            p.chmod(0o640)
        if args.socket.is_socket(): args.socket.unlink()
        server = await asyncio.start_unix_server(InputServer(inputs).serve, args.socket, limit=4096)
        try:
            os.chown(args.socket, 0, args.gid)
            args.socket.chmod(0o660)
            tmp = args.device_env.with_suffix(".tmp")
            tmp.write_text(f"LUMINE_KEYBOARD_DEVICE={paths[0]}\nLUMINE_MOUSE_DEVICE={paths[1]}\nLUMINE_INPUT_GID={args.gid}\n", encoding="ascii")
            tmp.chmod(0o644)
            tmp.replace(args.device_env)
            async with server:
                await stopped.wait()
        finally:
            inputs.release()
            args.socket.unlink(missing_ok=True)
            args.device_env.unlink(missing_ok=True)

if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--socket", type=Path, required=True)
    p.add_argument("--device-env", type=Path, required=True)
    p.add_argument("--gid", type=int, required=True)
    asyncio.run(main(p.parse_args()))
""";
}
