flowchart TB
    subgraph UI["统一前端与 Windows 桌面启动器 (Tauri / 托盘 WebUI)"]
        WIZ["双模式向导 & SSH / 配对码部署器"]
        MON["WebRTC 实时监看 / 悬浮 HUD / 人工接管"]
        DIR["导演指令框 & YAML 日常任务编排"]
    end

    subgraph CORE["共享控制中枢 (FastAPI + Python 异步核心)"]
        LOOP["ControlLoop<br/>5Hz 视觉采样 / 30Hz 动作执行 + 单会话锁"]
        AGENT["AgentAdapter<br/>Lumine2Adapter (720p JPEG / 协议解析 / /reset)"]
        ORCH["TaskOrchestrator & Watcher<br/>多阶段状态机 / 思考流监听 + 低频视觉判定"]
        TUN["TunnelProvider<br/>P2P 无TUN打洞 (EasyTier) / cloudflared 兜底"]
    end

    subgraph M1["模式 1：分离穿透模式（双端无公网 IP）"]
        WIN_SB["WindowsLocalSandbox<br/>DXGI/MSS 截屏 + SendInput + Ctrl+F12 急停"]
        REM_GPU["远端 Linux GPU 节点 (Colab / 云卡)<br/>Lumine 2 Server (127.0.0.1:8000)"]
    end

    subgraph M2["模式 2：Linux 单卡伪无头容器模式（无 KVM）"]
        INF_C["推理容器 (lumine2-server)<br/>127.0.0.1:8000 / SASH FP8 / CUDA"]
        GAME_C["游戏沙盒容器 (ContainerSandbox)<br/>Steam + Proton/Wine + Gamescope (1080p@60Hz 无头)"]
        GPU_S["单张 NVIDIA 显卡 (宿主机同一驱动)<br/>CUDA 推理与 Vulkan 渲染原生共享"]
        INF_C --- GPU_S
        GAME_C --- GPU_S
    end

    UI <-->|"WebSocket / WebRTC / REST"| CORE
    LOOP <-->|"模式 1：本地直调"| WIN_SB
    AGENT <-->|"模式 1：经加密隧道 5Hz HTTP"| TUN
    TUN <-->|"P2P / cloudflared"| REM_GPU

    GAME_C -->|"模式 2：PipeWire / DMA-BUF 读帧 -> 5Hz 720p + WebRTC"| CORE
    CORE -->|"模式 2：独立 uinput / evdev 30Hz 隔离注入"| GAME_C
    AGENT <-->|"模式 2：同机回环 HTTP 127.0.0.1:8000"| INF_C