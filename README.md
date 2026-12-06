# gamerX

面向 **Lumine 2（Qwen3.5-9B 混合架构）** 的原生跨端 AI 游戏控制平台：由 **Windows C++20 原生推理与控制核心（`gamerx_core.dll`）**、**C# WPF (.NET 8) 桌面控制台（`GamerX.App`）** 与 **Linux x64 单文件推理/托管服务端（`gamerXserver`）** 组成，全程基于内嵌 `llama.cpp` + `mtmd` + CUDA 实现，零 Python 运行时依赖。

---

## 核心特性

### 三种运行模式
- **本地模式（Local）**：游戏画面采集（DXGI）、视觉语言推理（内嵌 `gamerx_core.dll` + CUDA）与 30 Hz 键鼠操控（`SendInput`）全部运行在本机 Windows；启动客户端时按需懒加载 CUDA，待机内存占用 < 80 MB。
- **分离模式（Split）**：游戏运行与 30 Hz 操控留在本机 Windows（零本地显存/CUDA 占用），画面以原生二进制 JPEG（`POST /api/infer/step-bin` + 会话级 `POST /api/infer/session`）发往远端 Linux GPU 节点执行推理。支持 `gamerXserver` 直连、SSH 自动部署、Google Colab（`colab ssh --proxy-mode` 本地端口转发）与 Cloudflare 隧道。
- **托管模式（Hosted）**：游戏与推理均运行在远端 Linux GPU 服务器（Gamescope + RTSP 推流 + `uinput` 独占输入租约），客户端实时预览画面并随时接管操作。

### 推理与控制引擎（纯 `llama.cpp` 路线）
- **GPU 端字节级 `ACTION_GRAMMAR` 约束采样**：通过 `llama.cpp` 后端采样链（`llama_set_sampler`）将 85 个官方合法按键与 6 切片动作语法树驻留在 GPU，并启用「仅回传选中 Token ID」（`gpu_sample_token_only`），消除全词表 logits/probs 主机回读。
- **GPU 直通 MTP 投机解码**：启用 `llama_set_embeddings_nextn_dev` + `llama_set_ctx_state_src` 在显存内直接传递隐藏态，配合双槽独立 GPU 语法掩码（`gx_action_mask_0 / gx_action_mask_1`）对所有语法状态切换无限制投机验证。
- **SASH 混合缓存管理**：针对 Qwen3.5 的 24 层 Gated DeltaNet + 8 层 GQA 混合记忆，使用 `LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY | LLAMA_STATE_SEQ_FLAGS_ON_DEVICE` 进行系统前缀快照保护与异常回滚校验。
- **极速模式 / 思考模式显式透传**：完整对齐 `LumineResearch/Lumine2` 官方中文系统提示词（`Instant` 与 `Adaptive Thinking`、`按键约束`、`当前游戏的基础按键介绍`），通过显式 `reasoningMode` 标志控制推理模式，不再靠全文关键字猜测。
- **零等待 30 Hz 动作调度**：收到动作后立即唤醒执行第 1 片，后续 5 片按 `Stopwatch` / `steady_clock` 绝对时间戳精准调度，并在暂停、切窗或响应过期时自动丢弃陈旧动作；支持 `Ctrl+F12` 全局硬件级急停与目标窗口自动守护（含 UE `*-Win64-Shipping.exe` 子进程匹配与首帧黑屏过滤）。
- **可视化模型与服务器管理**：客户端支持本地与远端服务端 `Lumine2` 主模型 + `mmproj` 视觉投影的仓库浏览、已下载状态区分、16 线程断点续传下载、实时进度条展示与一键删除。

---

## 目录结构

```text
gamerX/
├── native/                     # C++20 核心引擎（Windows DLL + Linux 服务端共享推理源码）
│   ├── include/gamerx_capi.h   # 面向 C# P/Invoke 的本地 C ABI
│   ├── src/engine/             # LumineEngine（llama.cpp + mtmd + GPU 采样 + MTP + SASH）
│   ├── src/protocol/           # Lumine 2 85 键映射、字节级 ActionGrammar、6 切片解析器
│   ├── src/capture/            # Windows DXGI 抓帧与 720p 下采样
│   ├── src/input/              # Windows 30 Hz SendInput、急停钩子、环境体检
│   ├── src/control/            # 本地 5 Hz 观察 + 30 Hz 动作调度主循环
│   ├── src/server_capi.cpp     # Linux libgamerx_infer.so C ABI（不强制放大低分辨率帧）
│   ├── tests/                  # C++ 协议与语法单元测试（gamerx_protocol_tests）
│   ├── CMakeLists.txt          # Windows DLL 构建脚本
│   ├── CMakeLists.server.txt   # Linux CUDA libgamerx_infer.so 构建脚本
│   └── build.cmd               # Windows 一键构建脚本
├── server/                     # Linux x64 统一单文件服务端（.NET 8）
│   ├── GamerX.Server/          # HTTP/WS 接口、16 线程分片下载器、自动 CUDA 编译托管
│   └── pack_native_src.ps1     # 打包 native + llama.cpp 源码嵌入服务端二进制
├── app/                        # Windows 桌面控制台（C# WPF .NET 8）
│   ├── GamerX.sln
│   └── GamerX.App/             # 游戏/任务/按键/核心/服务器管理、SplitModeRunner
└── third_party/llama.cpp/      # 内嵌 llama.cpp + mtmd 源码
```

---

## 构建与运行

### 环境要求
- **Windows 客户端与本地核心**：Visual Studio 2022（MSVC x64）、CUDA Toolkit 12.8+、CMake 3.24+、Ninja、.NET 8 SDK。
- **远端 Linux GPU 节点（分离/托管模式）**：NVIDIA GPU + CUDA Toolkit（首次连接由 `gamerXserver` 自动检测 SM 架构并编译 `libgamerx_infer.so`，并发上限 12 线程）。

### 0. 拉取并打补丁 `third_party/llama.cpp`

```powershell
git clone https://github.com/ggml-org/llama.cpp.git third_party/llama.cpp
git -C third_party/llama.cpp checkout 7258196
git -C third_party/llama.cpp apply ..\..\patches\llama_cpp_gamerx.patch
```

### 1. 编译本地 C++ 核心与运行单元测试

```powershell
# 编译 gamerx_core.dll 与 protocol tests
cmd /c native\build.cmd

# 运行协议与 ActionGrammar 单元测试
.\native\build\gamerx_protocol_tests.exe
```

### 2. 打包原生源码并发布 Linux `gamerXserver`

```powershell
# 将 native + third_party/llama.cpp 打包为嵌入式资源
powershell -ExecutionPolicy Bypass -File server\pack_native_src.ps1

# 发布 Linux x64 单文件服务端并放入客户端内置目录
dotnet publish server\GamerX.Server\GamerX.Server.csproj -c Release -r linux-x64 --self-contained true /p:PublishSingleFile=true -o server\publish-linux
Copy-Item -Force server\publish-linux\gamerXserver app\GamerX.App\server\gamerXserver
```

### 3. 编译并运行 Windows WPF 客户端

```powershell
dotnet build app\GamerX.sln -c Release
.\app\GamerX.App\bin\Release\net8.0-windows\GamerX.App.exe
```

---

## 使用 Google Colab（推荐方式：`colab-cli`）

无需第三方穿透隧道，可直接通过 Google Colab 官方 CLI 的 WebSocket SSH 桥接将远端 `17650` 端口转发到本机：

```powershell
# 1. 创建 GPU 会话（如 G4 / A100 / L4）
colab new -s gamerx --gpu G4

# 2. 上传并在 Colab 启动 gamerXserver（监听 127.0.0.1:17650）
colab upload -s gamerx app\GamerX.App\server\gamerXserver /content/gamerXserver

# 3. 使用 colab ssh --proxy-mode 建立本地端口转发
ssh -N -L 127.0.0.1:17650:127.0.0.1:17650 -i <私钥路径> -o ProxyCommand="colab ssh --proxy-mode -s gamerx -i <私钥路径>" root@colab-gamerx
```

随后在客户端「设置 → 服务器」中选择 **gamerXserver（直连）** 并填入 `http://127.0.0.1:17650` 即可连接。

---

## 许可证

遵循仓库根目录 `LICENSE` 协议；`third_party/llama.cpp` 遵循其上游 MIT 许可证。
