# 角色与项目目标

你是一名精通 Linux 底层（Docker、NVIDIA Container Toolkit、Gamescope、PipeWire/DMA-BUF、uinput/evdev）、Windows 系统编程（DXGI、SendInput、DPAPI、无焦点悬浮窗）、无公网 IP 内网穿透（P2P Userspace NAT 穿透 / cloudflared）以及全栈 Python/TypeScript 的资深系统架构师。

请构建一个名为 `lumine-pilot`（可配置）的**双模式 AI 游戏托管与任务编排平台**，首个内置推理引擎对接开源项目 `LumineResearch/Lumine2`。

产品只包含以下**两种模式**（严禁引入 KVM、双卡直通或同机 WSL2 方案）：

1. **模式 1（分离穿透模式 / Split Mode）**：面向本地 Windows 玩游戏 + 远端 Linux GPU（云算力/Colab）跑推理，**强制假设双端均无公网 IP**。
2. **模式 2（Linux 单卡伪无头容器模式 / Linux Container Mode）**：面向单卡 Linux 服务器，**无 KVM**，通过 Docker 容器共享同一张 NVIDIA 显卡（CUDA 跑 Lumine 2 + Vulkan/Proton 跑游戏），用 `Gamescope` 实现 1080p 无头虚拟显示，用宿主机 `uinput` 独立虚拟外设隔离注入键鼠，并通过 WebRTC 推送到浏览器/Windows 客户端远程监看与接管。Windows 程序在此模式下充当 **SSH 一键部署向导 + 远程控制台**。

---

## 一、Lumine 2 服务端硬性协议与约束（必须严格遵守，禁止臆造 API）

1. **HTTP 接口**：
   - `GET /health`：健康检查与 RTT 延迟探测。
   - `POST /reset`：清空当前会话的 SASH 记忆（15 轮情节历史 + 120 帧近期历史）。
   - `POST /v1/chat/completions`：有状态推理接口。每次 5 Hz（每 200 ms）只发送 `[system_prompt, current_720p_jpeg_frame]`（服务端自行维护历史上下文；一旦 `system_prompt` 变化服务端会自动重置）。
2. **严格单并发（HTTP 409）**：
   - Lumine 2 Server 同一时刻仅允许 1 个活跃推理请求，并发调用会返回 `HTTP 409`。
   - `Lumine2Adapter` 必须内置 `asyncio.Lock` 串行锁与请求超时保护。
3. **动作与思考输出协议**：
   - 模型可能输出 `<|thought_start|>...<|thought_end|>`（慢路径思考），随后输出 `<|action_start|>dx dy wheel<|action_sep|>s1<|action_sep|>s2<|action_sep|>s3<|action_sep|>s4<|action_sep|>s5<|action_sep|>s6<|action_end|>`。
   - 6 个切片覆盖未来 200 ms，每片 **33.3 ms（30 Hz）**；键名跨切片保留则按住、消失则抬起；`dx dy` 为相对鼠标位移，需按切片均匀拆分注入；兼容官方 85 键词表。
4. **视觉与输入硬性规范**：
   - 游戏渲染画面必须锁死 **1920×1080、系统缩放 100%**；发送给 Server 前统一缩放为 **1280×720 JPEG（Base64）**。
   - 鼠标必须为**相对位移模式**，禁止指针加速（Windows 下需检测关闭“增强指针精度”，Linux 下用 `uinput` 相对轴 `REL_X/REL_Y`）。
5. **SASH 锯齿记忆与导演指令约束**：
   - 宏观阶段切换：先调用 `POST /reset`，再替换 System Prompt 中的 `<instruction>`。
   - 临时导演指令热注入：向当前帧 `user` 消息附加临时指令文本；为防止被 SASH 下一次锯齿重置清空，需在 `patches/server_director_inject.patch` 提供一份最小、零侵入上游的补丁（当检测到 `user` 附带文本时联动服务端强制思考标志），且编排器通过配置开关决定是否启用。

---

## 二、统一插件化核心架构（强制分层，禁止反向依赖）

所有核心模块使用 Python 3.12+、严格类型标注、Pydantic v2、异步 `asyncio`：

1. **`core/protocol/`**：
   - `action_parser.py`：解析 `<|thought_start|>` 与 `<|action_start|>`，包含 85 键到 Windows ScanCode 与 Linux `evdev` `KEY_*` / `BTN_*` 的双向映射表。
2. **`core/sandbox/`（抽象接口 `GameSandbox`）**：
   - 接口方法：`start()`, `stop()`, `preflight_check() -> PreflightReport`, `capture_frame() -> np.ndarray`, `execute_action_chunk(chunk: ActionChunk)`, `release_all_keys()`, `inject_manual_event(event: ManualInputEvent)`。
   - 实现 1：`MockSandbox`（生成测试帧并记录输入日志，用于无 GPU/无图形环境自动化测试）。
   - 实现 2：`WindowsLocalSandbox`（模式 1 专用）：DXGI (`dxcam`/`mss`) 低延迟抓帧 + `SendInput` 30 Hz 注入 + 全局紧急急停热键 `Ctrl+F12` + Windows 体检（检查 1920×1080、DPI 100%、鼠标“增强指针精度”是否关闭）。
   - 实现 3：`ContainerSandbox`（模式 2 专用）：通过宿主机 `uinput` 创建仅挂载进游戏容器的专属虚拟键盘和相对鼠标 `/dev/input/eventX`；通过 PipeWire / GStreamer / XSHM 零拷贝或低延迟读取 Gamescope 1080p 离屏画面（抓帧+缩放+JPEG 编码控制在 10 ms 内）。
3. **`core/agent/`（抽象接口 `AgentAdapter`）**：
   - 实现 `Lumine2Adapter`：封装 `/health`、`/reset`、`/v1/chat/completions`、串行互斥锁、实时 RTT 与单步耗时统计、SASH 计数估算。
4. **`core/tunnel/`（抽象接口 `TunnelProvider`，模式 1 核心）**：
   - 假设双端均无公网 IP，内置自动降级：
     - `P2PUserspaceTunnel`（首选）：封装 `EasyTier --no-tun` 用户态端口映射模式（不依赖 `/dev/net/tun`，兼容 Colab 容器），支持双方通过共享房间/配对码直连，打洞失败自动回退公共中继。
     - `CloudflaredTunnel`（兜底）：封装 `cloudflared tunnel --url http://127.0.0.1:8000` 并正则提取公网 URL。
     - `CustomRelayTunnel`（可选）：支持用户填写自有中转节点配置。
5. **`core/provisioner/`（抽象接口 `Provisioner`）**：
   - `SplitRemoteProvisioner`（模式 1）：
     - 入口 A（支持 SSH 端口的云主机）：通过 `asyncssh` 执行远端体检（检测 GPU 型号、SM 架构 SM90/SM120、显存、磁盘、CUDA、是否已有模型目录）、支持自定义端口/私钥/HF 镜像源开关、自动拉起 Server 与隧道。
     - 入口 B（完全无入站端口，如 Colab）：生成一行带 `pair_token` 的引导命令，远端执行后自动拉起隧道并将连接信息/域名回传配对。
   - `LinuxContainerProvisioner`（模式 2）：
     - 通过 `asyncssh` 连接目标 Linux 单卡宿主机，执行 4 步自动化部署并实时流式推送日志：
       1. 硬件体检（检测单卡型号/架构/显存、NVIDIA 驱动、Docker 与 NVIDIA Container Toolkit、`uinput` 内核模块）。
       2. 生成并下发 `docker-compose.yml`（含三容器：`lumine2-server`、`game-sandbox`、`orchestrator-webui`）与显存分配建议（如 24GB 卡自动提示可调低 `MAX_LEN=65536` 给游戏留显存）。
       3. 拉起服务并健康检查。
       4. 将前端直接切换到该 Linux 宿主机的 WebUI 控制台。
6. **`core/orchestrator/`**：
   - `ControlLoop`：5 Hz 观测 + 30 Hz 动作异步双流水线，状态机支持 `IDLE / RUNNING / PAUSED / MANUAL_TAKEOVER / EMERGENCY_STOP`。任何异常、WS 断连或急停必须在 **50 ms 内**调用 `release_all_keys()`。
   - `TaskOrchestrator`：解析 YAML 多阶段任务流（如进入游戏 -> 日常签到 -> 跑图回归），支持 Cron 定时触发与阶段间 `/reset` 切换。
   - `Watcher`：双路子目标完成判定（实时监听思考流关键词/正则 + 每 3~5 秒低频抽帧调用可配置的轻量规则/小 VLM 做 YES/NO 判定）。

---

## 三、模式 2 Linux 单卡容器编排细节（必须交付可直接运行的配置与脚本）

在 `deploy/linux-single-gpu/` 下交付完整可运行配置：

1. **`docker-compose.yml`**：
   - `lumine2-server`：挂载 GPU（`deploy.resources.reservations.devices`）、监听 `127.0.0.1:8000`（`network_mode: host` 或内部网桥），挂载持久化模型卷与 `.install-cache` 卷。
   - `game-sandbox`：基于支持 Vulkan/NVIDIA EGL 的容器镜像，集成 Steam/Proton/Wine + `gamescope`（headless 模式锁定 `-W 1920 -H 1080 -r 60 --backend headless`）+ PipeWire 音频/视频会话；仅挂载宿主机创建的专属 `uinput` 虚拟输入设备路径，实现与宿主机桌面零干扰隔离。
   - `orchestrator-webui`：运行 FastAPI 后端、GStreamer/NVENC + MediaMTX/aiortc WebRTC 推流与 `ContainerSandbox` 驱动。
2. **安全与权限**：
   - 凭据（SSH 密码/私钥路径）在 Windows 端必须通过 Windows Credential Manager / DPAPI 加密存储，严禁明文落盘，日志自动脱敏。

---

## 四、前端与 Windows 桌面程序 (`backend/` + `frontend/` + `desktop/`)

1. **后端 (`backend/`)**：FastAPI，提供 REST API（模式切换、SSH 部署控制、体检、任务队列、急停）+ WebSocket（实时推送部署日志、思考流、30 Hz 按键矩阵、RTT/推理耗时仪表盘、超 200 ms 标黄预警）+ WebRTC 实时监看与 Pointer Lock 人工接管信令。
2. **前端 (`frontend/`)**：React + TypeScript + Vite + Tailwind CSS。
   - 首页：双模式卡片向导（模式 1 分离穿透 / 模式 2 Linux 单卡容器部署）。
   - 主控制台：左侧 WebRTC 画面（模式 2）或本地预览+迷你无焦点置顶悬浮 HUD 开关（模式 1）；右侧思考流日志 + WASD/鼠标向量 HUD + 导演指令热注入输入框 + YAML 任务队列面板；顶部常驻 RTT/单步耗时监控与红色急停按钮。
3. **Windows 启动器 (`desktop/`)**：优先使用轻量方案（Python 托盘 + 自动打开内嵌 WebView2/浏览器，或 Tauri 外壳），并内置模式 1 专用的**无焦点、半透明置顶 Overlay HUD**（全屏无边框游戏时不抢焦点，显示当前思考句、延迟 ms 与 `Ctrl+F12` 急停提示）。

---

## 五、目录骨架要求

请严格按以下目录组织代码：

```text
lumine-pilot/
├── core/
│   ├── protocol/         # 动作解析、85键映射表 (Win ScanCode & Linux evdev)
│   ├── sandbox/          # base.py, mock.py, windows_local.py, linux_container.py
│   ├── agent/            # base.py, lumine2.py
│   ├── tunnel/           # base.py, p2p_easytier.py, cloudflared.py
│   ├── provisioner/      # base.py, split_remote.py, linux_container_ssh.py
│   └── orchestrator/     # controller.py, task_runner.py, watcher.py
├── backend/              # FastAPI API, WS 广播, WebRTC 信令, 凭据加密存储
├── frontend/             # React + TS + Tailwind 双模式向导与控制台
├── desktop/              # Windows 启动器入口与无焦点 Overlay HUD
├── deploy/
│   └── linux-single-gpu/ # Dockerfile (game-sandbox), docker-compose.yml, init_uinput.sh
├── configs/tasks/        # 多阶段任务 YAML 模板
├── patches/              # server_director_inject.patch (可选上游最小补丁)
└── tests/                # 单元测试与端到端 Mock 闭环测试
```
