# gamerX — 开箱即用的 AI 游戏代打

基于 [llama.cpp](https://github.com/ggml-org/llama.cpp) 和 [Lumine 2](https://github.com/LumineResearch/Lumine2) 实现的原生桌面游戏智能体客户端与推理服务端。

- **开箱即用**：下载 Release 解压双击即可启动；本机 GPU 模式仅需安装 [CUDA Toolkit](https://developer.nvidia.com/cuda/toolkit)，远端分离模式本机零依赖。
- **远端自动部署**：填入带 GPU 的 Linux 服务器 SSH 信息后，自动上传安装 `gamerXserver`、按远端显卡编译核心并完成连接配置（首次编译与模型下载耗时稍长）。
- **后续规划**：面向自动化测试继续完善远端虚拟化托管模式（客户端已预留入口，敬请期待）。

欢迎各位同好提交 PR 与建议；顺带一提，猫猫我不是故意压力你的。

<img title="" src="docs/assets/cat.jpg" alt="摸摸猫猫" width="137" />

---

## 核心调整

基于原版 `llama.cpp` 与 Lumine2 协议做了全链路低延迟改造，目标是在纯 `llama.cpp` 后端下将 720p 游戏画面推理压进 **5 Hz（200 ms）** 实时节拍：

- **视觉特征 GPU 直通**：视觉编码后的图像特征不再回传 CPU 内存，直接在同卡显存内送入语言模型 Prefill，并加大 `uBatch`（默认 1024）让 720p 约 900 个视觉 token 一次 Prefill 完成。
- **多跳 MTP 投机解码 + CUDA Graph 复用**：利用 Qwen3.5 原生 MTP 头在动作段一次前推多 token（命中率约 89%），并复用显存缓冲避免 CUDA Graph 重建。
- **动作段稀疏输出头 + GPU 语法约束**：非思考阶段仅计算合法动作子词表（数字、符号与键名，不足全词表 0.5%），语法掩码与采样全部留在 GPU 完成，仅回传最终 Token ID，消除大词表回读开销。
- **异步记忆压缩（SASH）**：仅在产生中文思考的回合后台异步回滚并压缩历史状态，直接复用缓存视觉特征，把清理耗时隐藏在客户端动作播放窗口内。
- **KV Cache 量化与官方对齐采样**：支持 `F16 / BF16 / FP8 / Q8_0 / Q4_0` KV 缓存，默认对齐 Lumine 2 官方采样参数（`Temperature = 1.00`、`Top-P = 0.95`，先温度缩放再 Top-P）与大容量上下文记忆（服务端 `65536` / 本机 `32768`），并支持热更新采样参数。
- **二进制低延迟链路与 30 Hz 执行**：会话级下发提示词 + 每帧原始二进制 JPEG 上传，动作到达后立即执行首帧，并按 30 Hz 精确时钟播放后续切片；切窗自动暂停并丢弃过期指令。
- **一体化核心与提示词管理**：
  - **「设置 → 核心」** 统一管理 **本机核心**（默认置顶不可删除）与 **远端服务器核心**，实时显示显卡/CUDA、连接通道、推理核心等组件状态，并可为每个核心独立配置模型、设备、KV 缓存与采样参数。
  - **「任务提示词」** 直接对应 Lumine 2 官方游戏 System Prompt，内写基础按键介绍、玩法攻略与默认目标（内置《星露谷物语》等模板）。

---

## 实测耗时拆分

测试环境：本地 Windows 客户端 ↔ AutoDL **RTX 5090 (32 GB, CUDA 12.8)**，`Lumine2.Q8_0.gguf` + `Lumine2.mmproj-Q8_0.gguf`，输入 `1280×720` 原图 JPEG（~48 KB），`FP8 / F16` KV Cache，`uBatch = 1024`，Instant 实时动作模式：

| 链路阶段                             | 实测耗时       | 说明                                                                     |
|:------------------------------------ |:-------------- |:------------------------------------------------------------------------ |
| **1. 客户端抓屏 + JPEG 编码**        | ~6–10 ms       | 1280×720 画面捕获并编码为二进制帧（本地运行无需此项编码）                |
| **2. 网络传输（上传 + 回传 RTT）**   | ~45–55 ms      | 公网 SSH 隧道往返（48 KB 图像上行 + 动作 JSON 下行；局域网/本机 < 2 ms） |
| **3. 服务端图像解码 + ViT 视觉编码** | ~52–60 ms      | 720p 图像解码与多模态视觉编码                                            |
| **4. 语言模型视觉 Prefill**          | ~74–82 ms      | GPU 显存直通 + 单批 1024 uBatch 一次完成                                 |
| **5. 动作序列 Decode**               | ~38–41 ms      | 多跳 MTP 投机解码（8/9 命中）+ 稀疏动作输出头 + GPU 语法约束             |
| **6. 后台异步记忆压缩等待**          | < 0.001 ms     | 压缩任务在 200 ms 动作播放窗口内并行完成，几乎零阻塞                     |
| **7. 客户端动作唤醒与播放**          | < 1 ms 启动    | 收到动作立刻执行第 1 帧，随后按 30 Hz（每 33.3 ms）连续执行 6 帧         |
| **服务端纯推理合计（3 + 4 + 5）**    | **167–183 ms** | 最低实测 **166.7 ms**，稳压在 5 Hz（200 ms）实时节拍内                   |
| **远端分离端到端合计（含公网）**     | **219–240 ms** | 最低实测 **219 ms**；本机 / 局域网直连可压至 **< 190 ms**                |

> `FP8 (E4M3)` KV Cache 实测速度与 `F16` 持平（~167.5 ms），同时 KV 显存占用减半；`BF16` KV Cache 与官方报告复现配置一致，在 32 GB 显存下兼顾长上下文与推理质量。

---

## 怎么使用

### 方式一：从 Release 下载（推荐，解压即用）

1. 前往仓库 **Releases** 页面下载 `GamerX-<版本>-win-x64.zip`，解压到任意**普通可写目录**（避免 `C:\Program Files`）。
2. 双击 **`GamerX.App.exe`** 即可直接启动：
   - 压缩包已内置自包含 `.NET 8` 运行时、`VC++ 2022` 运行库、CUDA 版 `gamerx_core.dll` 以及自动上传用的 Linux 服务端 `server/gamerXserver`，**无需安装 .NET 或 Visual Studio**。
   - **远端分离模式（SSH 连 Linux GPU 服务器）**：本机甚至无需显卡和 CUDA，解压双击即用。
   - **本机 GPU 推理模式**：本机需有 NVIDIA 显卡驱动与 [CUDA Toolkit 12.x](https://developer.nvidia.com/cuda/toolkit)（支持 RTX 20/30/40/50 系，启动时自动探测安装路径）。

### 方式二：配置与开始游玩

1. **配置核心（本机 / 远端服务器）**：
   - 打开客户端 **「设置 → 核心」**，列表默认置顶 **本机**（不可删除），点击进入可查看本机显卡、CUDA、抓屏与模型组件状态，下载/切换主模型（`.gguf`）与视觉投影（`mmproj*.gguf`），并配置计算设备、KV Cache（推荐 `BF16` / `FP8` / `F16`）、`uBatch`（推荐 `1024`）、`Temperature`（默认 `1.00`，对齐官方）与 `Top-P`（默认 `0.95`）。
   - 如需使用远端 GPU，点击 **「+ 添加服务器」**：
     - **SSH 自动部署**：填入 Linux GPU 服务器 SSH 信息，保存并连接后会自动上传 `gamerXserver`、按远端显卡架构编译核心、下载所选模型并切换为原生协议通信；点进该服务器即可查看远端组件状态并独立调整其 KV Cache、采样与显卡配置。
     - **直连 / 隧道**：若远端已运行 `gamerXserver`，直接填写 HTTP 地址或隧道地址即可接入。
2. **编写或选用任务提示词**：
   - 在 **「任务提示词」** 中编写对应游戏的 System Prompt（直接包含基础按键介绍、玩法攻略与默认目标，系统会自动补全 Lumine 2 动作协议头；已内置《星露谷物语》等模板）。
3. **添加游戏与启动**：
   - 在 **「游戏管理」** 添加目标游戏，选择 **本地运行** 或 **远端分离**（绑定对应服务器）与默认任务提示词后点击查看并启动。
   - 建议将游戏设为 **窗口模式 / 无边框窗口**（避免部分 DX12 独占全屏抓屏黑屏），切入游戏窗口自动开始 5 Hz 观察 + 30 Hz 键鼠控制，切出窗口自动暂停并丢弃过期指令。
   - 随时按 **`Ctrl + F12`** 触发全局急停。

### 方式三：从源码构建

环境依赖：Windows 10/11、Visual Studio 2022（MSVC x64）、CUDA Toolkit 12.8+、CMake 3.24+、Ninja、.NET 8 SDK。

```powershell
# 1) 拉取 llama.cpp 对应提交并应用补丁
git clone https://github.com/ggml-org/llama.cpp.git third_party/llama.cpp
git -C third_party/llama.cpp checkout 7258196bf3df9cd7d78e8a00111f5412cf8c55da
git -C third_party/llama.cpp apply ..\..\patches\llama_cpp_gamerx.patch

# 2) 编译本地 Windows 核心并运行测试
cmd /c native\build.cmd
.\native\build\gamerx_protocol_tests.exe

# 3) 打包原生源码并发布 Linux x64 单文件服务端
powershell -ExecutionPolicy Bypass -File server\pack_native_src.ps1
dotnet publish server\GamerX.Server\GamerX.Server.csproj -c Release -r linux-x64 --self-contained true /p:PublishSingleFile=true -o server\publish-linux
Copy-Item -Force server\publish-linux\gamerXserver app\GamerX.App\server\gamerXserver

# 4) 编译并启动 WPF 客户端
dotnet build app\GamerX.sln -c Release
.\app\GamerX.App\bin\Release\net8.0-windows\GamerX.App.exe
```

> 仓库已配置 GitHub Actions：推送至 `main` 自动执行双平台 CI（[.github/workflows/ci.yml](.github/workflows/ci.yml)），推送 `v*` 标签自动构建含 CUDA 12.8 的便携版压缩包并发布 Release（[.github/workflows/release.yml](.github/workflows/release.yml)）。

---

## 贡献者

<table>
  <tr>
    <td align="center">
      <a href="https://github.com/2659848223">
        <img src="https://github.com/2659848223.png" width="76" alt="2659848223" /><br />
        <sub><b>2659848223</b></sub>
      </a><br />
      <sub>发起人 · 架构与产品设计</sub>
    </td>
    <td align="center">
      <img src="docs/assets/contributor-cat.png" width="76" alt="Gemini" /><br />
      <sub><b>Gemini</b></sub><br />
      <sub>AI 结对开发 · 引擎优化与工程实现</sub>
    </td>
  </tr>
</table>

---

## 许可证

遵循仓库根目录 `LICENSE`；`third_party/llama.cpp` 遵循其上游 MIT 许可证。
