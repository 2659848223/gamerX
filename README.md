# Lumine Pilot

Lumine Pilot 将 Lumine 2 的帧推理、相对键鼠输入和多阶段任务调度接入同一个控制台。程序提供 Windows 分离穿透和 Linux 单卡容器两种运行模式，并附带用于本地验收的 Mock 驱动。

```mermaid
flowchart LR
    UI["Windows 启动器与 React 控制台"] <-->|"REST、遥测与人工接管"| Hub["FastAPI 控制中枢"]
    Hub --> Loop["ControlLoop 5 Hz 抓帧、30 Hz 动作、急停"]
    Hub --> Tasks["YAML、Cron 与 Watcher"]
    Tasks --> Loop
    Loop --> Standalone["Windows 桌面游戏、DXGI 或 MSS、SendInput"]
    Standalone --> Tunnel["EasyTier 用户态优先、cloudflared 回退"]
    Tunnel --> Remote["远端 Linux 或 Colab 的 Lumine 2"]
    Loop --> Linux["单卡 Linux 宿主机"]
    Linux --> Game["Gamescope 1080p 游戏容器"]
    Linux --> Model["环回地址上的 Lumine 2 推理容器"]
    Linux --> Web["输入控制与 MediaMTX 容器"]
    Game -->|"PipeWire 画面与音频"| Web
    Web -->|"NVENC WebRTC"| UI
    Web -->|"独立 uinput 键盘与相对鼠标"| Game
```

## 本地安装

开发机使用 Python 3.12 或更新版本、uv、Node.js 和 npm。Windows PowerShell 中从仓库根目录运行：

```powershell
uv venv --allow-existing --python 3.12 .venv
uv pip install --python .\.venv\Scripts\python.exe -e '.[test,windows]'
npm.cmd --prefix frontend install
npm.cmd --prefix frontend run build
```

启动 Mock 控制台后访问 [本地控制台](http://127.0.0.1:8765)。可以在向导中切换两种 Mock 模式。

```powershell
.\.venv\Scripts\python.exe -m backend
```

启动并自动关闭实际 Mock 验收进程：

```powershell
.\.venv\Scripts\python.exe .\tests\smoke_local.py
```

## 模式 1　Windows 分离穿透

```powershell
.\.venv\Scripts\python.exe -m desktop
```

1. 在控制台选择分离穿透，先检查主显示器为 1920×1080、缩放为 100%，并关闭增强指针精度。用无边框游戏窗口验收悬浮 HUD。
2. SSH 入口支持非默认端口、OpenSSH `known_hosts`、私钥和 HF 镜像。预先核对并登记服务器指纹。选择保存凭据时，Windows 将其交给系统 Credential Manager。
3. 完全无入站端口的 Linux 或 Colab 使用「生成配对命令」。将命令交给远端，并把远端的 `LUMINE_PAIR` 签名行填回向导。有 HTTPS 回调服务时，可在本地后端设置 `LUMINE_PAIR_CALLBACK_BASE_URL`。远端 HTTP 网关使用 Bearer 凭据。
4. EasyTier 优先连接，可通过 `easytier_executable` 指定 Windows 二进制路径。失败时尝试已配对的 cloudflared HTTPS 地址。启用托管后可用 `Ctrl+F12` 或控制台急停释放按键。

Colab 使用 [缓存 Notebook](deploy/colab/lumine2_colab_g4_cached.ipynb)。Notebook 将环境缓存压缩到 Google Drive，同型号 GPU 与兼容环境可以复用缓存。创建云端运行时前请按账号许可检查算力，在 Colab 侧结束该运行时即可回收计算资源。

## 模式 2　Linux 单卡容器

宿主机需要支持 Lumine 2 的 NVIDIA GPU、合适的 NVIDIA 驱动、Docker Compose、NVIDIA Container Toolkit、systemd、udev 和 `python3-evdev`。可从 Windows 向导通过 SSH 部署，也可在 Linux 仓库根目录执行下面的一行命令。先把 WebUI 访问令牌存入当前终端的 `LUMINE_API_TOKEN` 环境变量。

```bash
bash deploy/linux-single-gpu/up.sh
```

`up.sh` 初始化独立输入设备，再启动三个服务。WebUI 使用 `LUMINE_WEBUI_PORT`，默认 8765。远程访问在信任的网络内使用，跨网络访问可交给 HTTPS 反向代理。浏览器可从 URL 的 `#token=` 片段导入 WebUI 令牌。视频 ICE 默认使用 8189，可用 `LUMINE_WEBRTC_HOSTS` 提供浏览器可达的宿主机地址。

`LUMINE_MODEL_DIR` 可指定宿主机上的完整模型目录。首次使用持久化模型卷时会下载权重并完成环境安装。兼容的 24 GB 显卡可设置 `LUMINE_MAX_LEN=65536`，为游戏留出显存。Steam 登录、游戏安装和 Proton 首次设置在游戏容器的持久化目录中完成。

## YAML、Cron 与导演指令

[任务模板](configs/tasks/daily_routine_example.yaml) 提供三个阶段和一个 Asia/Shanghai Cron 示例。系统提示包含一个 `<instruction>`。阶段切换先释放输入并调用 `POST /reset`，随后替换阶段指令。Watcher 支持思考正则和每 3–5 秒检查一次的 RGB 区域规则，`watch.match` 可设为 `any` 或 `all`。调度在当前后端进程存活期间执行。

导演功能默认关闭。启用前，将 [上游补丁](patches/server_director_inject.patch) 应用到 Lumine 2 提交 `149cc3eef35ed3289e6f9b0322eeb4cd749dea47`，并为本项目后端设置 `LUMINE_DIRECTOR_INJECT=1`。Linux 部署页上的开关会同时构建带补丁的推理镜像并启用后端功能。适配器通过 `/health` 确认可用能力，然后将临时指令附在下一帧，系统提示保持当前阶段内容。

## 验收

```powershell
.\.venv\Scripts\python.exe -m pytest -v
npm.cmd --prefix frontend run build
.\.venv\Scripts\python.exe .\tests\smoke_local.py
docker compose -f deploy/linux-single-gpu/docker-compose.yml config --quiet
```

[最终验收报告](ACCEPTANCE_REPORT.md) 记录阶段提交、已验证范围和实际硬件验收项。 [上游 Lumine 2 API](https://github.com/LumineResearch/Lumine2/blob/149cc3eef35ed3289e6f9b0322eeb4cd749dea47/server/docs/API.md)
