# Lumine Pilot 验收报告

验收日期为 2026-12-05（Asia/Shanghai）。已完成五个阶段的代码交付和本地自动化联调。真实游戏与 GPU 链路的验收条件见本文末尾。

## 三分钟验收

依赖与前端产物就绪后，从 `D:\code\gamerX` 在 PowerShell 运行下面两行。Mock 冒烟会启动临时本地端口，分别验证两种模式，然后关闭自己的进程。

```powershell
.\.venv\Scripts\python.exe -m pytest -q
.\.venv\Scripts\python.exe .\tests\smoke_local.py
```

Windows 模式 1 的启动命令：

```powershell
.\.venv\Scripts\python.exe -m desktop
```

Linux 模式 2 的启动命令。宿主机预装 NVIDIA 驱动、Toolkit、Docker Compose、systemd 和 `python3-evdev`，终端已设置 `LUMINE_API_TOKEN`。

```bash
bash deploy/linux-single-gpu/up.sh
```

[安装、配对与配置](README.md)

## 阶段提交

| Milestone | 提交 | 阶段验收 |
| --- | --- | --- |
| 1 核心契约与异步闭环 | `a92d68f` | 48 项测试 |
| 2 Windows、隧道与 Colab | `af19599` | 81 项测试、Notebook JSON、Bash 和类型检查 |
| 3 Linux 单卡容器 | `c42c1f0` | 88 项测试、Compose、Bash 与 MediaMTX 配置 |
| 4 FastAPI 与 React | `08253dd` | 95 项测试、TypeScript 与 Vite 生产构建、双模式 Mock |
| 5 任务编排、Watcher 与导演 | `feat(m5)` | 全量回归、上游补丁和生产构建联调 |

## 最终自动化结果

| 验收项 | 结果 |
| --- | --- |
| Python 3.12.12 下 `pytest -v` | 104 项通过，7 项依赖弃用提示 |
| `mypy --strict` | 54 个 Python 文件通过 |
| `npm install`、`npm run build` | TypeScript 校验及 Vite 生产构建通过 |
| 生产构建 Mock 联调 | 两种模式均验证了 HTML/资产、HTTP、WebSocket、JPEG、人工接管、断连释放、两阶段任务及 Cron 注册和取消 |
| Linux Compose 与 Bash | 三服务 GPU/设备挂载静态校验，导演启用配置传递，全部部署脚本语法通过 |
| MediaMTX 与输入桥 | MediaMTX 1.21.3 原生配置校验通过，evdev→libei 桥使用 Debian libei 头文件交叉编译为 Linux x86-64 对象 |
| Windows 本机存储与输入约束 | 系统 Credential Manager 实际写入、读取、删除通过。设备体检测得 1920×1080、96 DPI，指针加速关闭 |
| 导演补丁 | 上游固定提交的 `git apply --check --whitespace=error-all` 通过，CPU 测试覆盖强制思考、下一轮 SASH 保留、普通帧、动作模式和能力标记 |
| Colab | CLI 鉴权的只读查询返回 0 个活跃运行时。本轮云端验收为只读 |

动作调度使用 5 Hz 观测与 30 Hz 目标时序。Mock 测试验证六个 33.3 ms 目标切片，并覆盖显式急停、断连、设备操作挂起与各工作任务故障后的 50 ms 内释放调用。

## 实机验收项

- 本次 Windows 执行桌面中，DXGI 返回访问拒绝，MSS 在 `BitBlt` 处失败。Windows 图形会话需验证真实游戏画面、输入延迟、`Ctrl+F12` 与 HUD 无焦点行为。DXGI→MSS 回退、输入转换和热键分支已通过模拟测试。
- 当前机器的 Docker Desktop Linux daemon 不可用。Docker Compose 校验、媒体服务配置和桥接代码编译已完成。镜像构建、CUDA 与 Vulkan 同卡分配、Gamescope 1080p、NVENC WebRTC、输入隔离和实际抓帧编码时延需在原生 Linux NVIDIA 宿主机实测。
- 模式 1 的真实双 NAT 穿透、cloudflared 回退到实际 GPU 服务、SSH 自动部署与 Colab G4 缓存冷暖启动，需在具备相应主机和账号权限的环境验收。
