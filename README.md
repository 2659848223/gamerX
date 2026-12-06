# gamerX

基于 [llama.cpp](https://github.com/ggml-org/llama.cpp)（含 `mtmd` 多模态视觉后端）和 [Lumine2](https://github.com/LumineResearch/Lumine2)（Qwen3.5-9B 混合架构视觉游戏控制模型）实现的原生 AI 游戏控制端与远端推理服务端。

全程使用 C++20（Windows `gamerx_core.dll` / Linux `libgamerx_infer.so`）+ .NET 8（WPF 客户端 `GamerX.App` / Linux 单文件服务端 `gamerXserver`），不依赖 Python、PyTorch 或 SGLang。

---

## 做了哪些修改

### 1. 对 `llama.cpp` 与 `mtmd` 的定制补丁（[patches/llama_cpp_gamerx.patch](patches/llama_cpp_gamerx.patch)，15 files, +301/-17）

- **视觉 Prefill GPU 直通**：
  - `mtmd` 新增 `mtmd_set_keep_embd_on_device`、`mtmd_get_output_embd_tensor`、`mtmd_copy_output_embd_to_host`，跳过常规帧 14 MB 视觉特征的 D2H 主存回读。
  - `llama_context` / `llm_graph_input_embd` 新增 `llama_set_external_embd_dev`，配合 `llama_batch_ext_add_embd_row` 与 4 维 M-RoPE，直接通过 `ggml_backend_tensor_copy` 在同卡显存内完成视觉特征拷贝。
- **动作段稀疏 `lm_head`（Qwen3.5 主模型 + MTP 头）**：
  - 新增 `llama_set_sparse_lm_head` 与 `llama_set_sparse_lm_head_active`。加载模型时通过 `ggml_get_rows + ggml_cast(F16)` 将 `ActionGrammar` 合法动作子词表（数字、符号、85 键名子串与特殊标记，占 24.8 万词表不到 0.5%）预提取为常驻 GPU 的小型 F16 权重矩阵。
  - `src/models/qwen35.cpp` 的 `graph` 与 `graph_mtp` 在非思考阶段切换至稀疏输出头，采样链按 `t_logits->ne[0]` 自动对齐，结果与全词表严格等价。
- **混合缓存（Hybrid KV + GDN）容量查询**：暴露 `llama_memory_seq_used_cells` 用于 SASH 状态校验。

### 2. 推理引擎改造（`native/src/engine/lumine_engine.cpp`）

- **多跳 MTP 投机解码 + CUDA Graph 复用**：
  - 动作阶段启用 **3 跳（T=4）**，中文思考阶段启用 **1 跳（T=2）**；`cparams.n_rs_seq = 4`、`n_outputs_max_per_seq = 4`。
  - Hop 0 使用 `llama_set_embeddings_nextn_dev` + `llama_set_ctx_state_src` 显存直传隐藏态；Hop 1..2 将 `ctx_mtp_` 输出写入 `ctx_->h_nextn_dev` 的 scratch 行（`row = n_batch_`），统一走 `set_embd_state_row`，避免 `ctx_mtp_` 反复重建 CUDA Graph。
  - `ctx_mtp_` 维护 2048 token 滑动窗口跨帧复用；验证拒绝后通过 `llama_memory_seq_rm` 回滚目标尾部并清理临时 draft KV。
- **六槽位字节级 `ActionGrammar` + GPU 仅回传 Token ID**：
  - 在 GPU 采样链挂载 4 槽独立语法掩码（`gx_action_mask_0..3`）与 `gpu_sample_token_only`，消除 24.8 万词表 logits/probs 主机回读；动作段配合稀疏头将单槽掩码上传压至 ~3 KB。
- **多模态异步 Clean-GDN SASH**：
  - 使用 host RAM 的 `LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY` 同时维护 `system_checkpoint_` 与 `boundary_checkpoint_`（避免 `ON_DEVICE` 单槽覆盖）。
  - 仅在真正产生思考的回合（约 5% 帧）从 GPU 延迟读取一次视觉特征并缓存 `CachedEpisode`；推理返回动作后由后台 `compact_thread_` 异步回滚 24L GDN + 8L GQA 并用缓存向量直接重放（0 ms ViT 重编码），把压缩耗时藏进客户端 200 ms 动作播放窗口。
- **单批 720p 视觉 Prefill 与 KV Cache 量化**：
  - 默认 `n_ubatch = 1024`（可选 `512 / 1024 / 2048`），将 1280×720 约 900 个视觉 token 合并为单次 prefill。
  - 支持 `F16 / BF16 / FP8 (F8_E4M3) / Q8_0 / Q4_0` KV Cache 与 GPU `Greedy` / `Top-P + Temperature + Dist` 采样，可在客户端设置页调整并热更新采样参数。

### 3. 协议、传输与控制链路

- **对齐 Lumine2 官方中文 Prompt 与显式模式开关**：完整对齐 `Instant` / `Adaptive Thinking`、`按键约束`、`当前游戏的基础按键介绍`，通过显式 `reasoningMode` 字段控制模式。
- **二进制帧上传 + 会话级提示词**：`POST /api/infer/session` 会话开始时下发一次提示词，每帧走 `POST /api/infer/step-bin` 原始二进制 JPEG（移除 Base64 编码和服务端低分辨率强制放大）。
- **零等待 30 Hz 动作执行**：`SplitModeRunner` 与本地 `ControlLoop` 在动作到达后信号量即时唤醒执行 Slice 0，其余 5 片按绝对时钟（`Stopwatch` / `steady_clock` + `timeBeginPeriod(1)`）调度；暂停、切窗或响应过期时立即丢弃旧动作。
- **长下载防断连**：`SshClient` 启用 15s `KeepAliveInterval`，移除客户端 30 分钟进度轮询硬上限，支持断线自动重连。

---

## 实测效果

测试环境：AutoDL **RTX 5090 (32 GB, SM120, CUDA 12.8)**，`Lumine2.Q8_0.gguf` + `Lumine2.mmproj-Q8_0.gguf`，输入 `1280×720` 原图 JPEG（48.4 KB），纯 `llama.cpp` 后端：

| 指标 | 优化前（T=1 全头，uBatch=512） | 中期（T=4 全头，uBatch=512） | **当前 F16 KV（uBatch=1024）** | **当前 FP8 KV（uBatch=1024）** | **当前 Q8_0 KV（Temp=0.2）** |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Instant `prefillMs`** | 95.8–111.0 ms | 94.5–112.5 ms | **74.4–79.0 ms** | **73.9–81.7 ms** | **74.3–82.8 ms** |
| **Instant `decodeMs`** | 84.5–92.5 ms（5/6） | 72.1–74.8 ms（8/9） | **37.5–41.0 ms（8/9）** | **38.0–39.3 ms（8/9）** | **40.2–41.2 ms（8/9）** |
| **Instant 总推理 `inferenceMs`** | 244.7–302.7 ms | 232.9–280.8 ms | **166.7–219.5 ms** | **167.5–219.2 ms** | **168.6–220.2 ms** |
| **端到端 `wall`（含网络）** | 307–378 ms | 296–358 ms | **最低 219 ms** | **最低 227 ms** | **最低 222 ms** |
| **Reasoning 动作帧 `decodeMs`** | 105.5–117.6 ms | 92.2–133.8 ms | **45.6–75.0 ms** | **61.0–72.3 ms** | — |
| **异步 SASH 压缩后下帧 `lockWaitMs`** | 同步阻塞 | 4.3–12.1 ms | **0.0004–0.0006 ms** | **0.0004–0.0005 ms** | — |

说明：
- 纯 `llama.cpp` Q8_0 单帧推理最低 **166.7 ms**（解码从 85–92 ms 压至 **37.5 ms**，prefill 从 ~105 ms 压至 **74 ms**）。
- `FP8 (F8_E4M3)` KV 与 F16 速度持平（167.5 ms），KV 显存减半，适合在 32 GB 显存下搭配原生 F16/BF16 模型或更长上下文。
- 两次连续 Sawtooth 思考压缩均在 250 ms 播放窗口内完成，下帧锁等待 < 0.001 ms。

---

## 怎么使用

### 1. 构建

依赖：Windows 10/11、Visual Studio 2022（MSVC x64）、CUDA Toolkit 12.8+、CMake 3.24+、Ninja、.NET 8 SDK。

```powershell
# 1) 拉取 llama.cpp 对应提交并应用补丁
git clone https://github.com/ggml-org/llama.cpp.git third_party/llama.cpp
git -C third_party/llama.cpp checkout 7258196bf3df9cd7d78e8a00111f5412cf8c55da
git -C third_party/llama.cpp apply ..\..\patches\llama_cpp_gamerx.patch

# 2) 编译本地 Windows 核心并运行单测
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

### 2. 配置与运行

1. **下载 / 指定模型**：打开客户端「设置 → 核心」，填写 GGUF 仓库地址（如 Lumine2 GGUF 仓库），刷新并下载主模型（`.gguf`）与视觉投影（`mmproj*.gguf`）。
2. **调整推理参数（可选）**：在「设置 → 推理参数」中设置 `Temperature`（`0.00` 为确定性 Greedy）、`Top-P`、`KV Cache`（推荐 5090/4090 选 `FP8 (E4M3)` 或 `F16`）与 `uBatch`（推荐 `1024`），点击 **保存并应用** 即可同步到本机与已连接的远端服务器。
3. **选择运行模式**：
   - **本地模式**：直接在本机游戏上启动，使用本机 GPU 推理与 30 Hz 键鼠操控。
   - **远端分离模式（SSH 自动部署）**：在「设置 → 服务器」新增 SSH 服务器（如 AutoDL Linux GPU 机），点 **连接** 后会自动上传 `gamerXserver`、检测本机 SM 架构编译 `libgamerx_infer.so`、下载模型并切为原生 HTTP 协议通信；随后在游戏详情页绑定该服务器即可开始。
   - **远端直连 / Colab**：如果远端已手动运行 `gamerXserver`（或通过 `colab ssh --proxy-mode` 转发 `127.0.0.1:17650`），选择 **gamerXserver（直连）** 填入地址即可。
4. **控制与安全**：
   - 切入目标游戏窗口后自动开始 5 Hz 观察 + 30 Hz 执行，切出游戏窗口自动暂停并丢弃过期动作。
   - 按 **`Ctrl + F12`** 触发全局急停。

---

## 许可证

遵循仓库根目录 `LICENSE`；`third_party/llama.cpp` 遵循其上游 MIT 许可证。
