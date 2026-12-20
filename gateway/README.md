# 本机 SD 网关

服务在 `127.0.0.1:8790/realtime/sd` 接收 OpenSkydive 的 WebRTC 会话，默认用 Magpie 的 `genai/gpt-6.1-terra` 看截图。仅限可信本机环境，未实现远程鉴权和官方安全审核。不要暴露端口或用敏感任务测试。

## 启动

在仓库根目录运行。使用 `uv` 和 Python 3.12，锁文件使用官方 PyPI。默认语音模式还需要 Node.js，首次使用请按下文安装识别模型。仅用文字时可以跳过 npm 安装并在启动命令前加 `SD_ASR=off`。

```bash
npm ci --prefix gateway --ignore-scripts
uv run --directory gateway --frozen python server.py
```

如果网络无法访问 `files.pythonhosted.org`，可指定可信镜像，按锁文件中的版本和哈希安装。将 `UV_DEFAULT_INDEX` 设置为镜像的 `/simple` 地址，随后在仓库根目录执行以下命令。`--frozen` 本身仍使用锁文件中的原始下载地址。

```bash
(
  set -eo pipefail
  cd gateway
  : "${UV_DEFAULT_INDEX:?请设置可访问的 PyPI 镜像地址}"
  test -d .venv || uv venv --python 3.12
  uv export --frozen --no-emit-project --format requirements.txt | uv pip sync --require-hashes -
  uv run --frozen --offline python server.py
)
```

另开终端，在仓库根目录运行合成图探针。它只模拟输入，不操作真实桌面。

```bash
export SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd
app=dist/OpenSkydive.app/Contents/MacOS/OpenSkydive
"$app" --anonymous --realtime-probe --test-pattern --resize-pattern --latency-metrics
```

在相同终端运行 `"$app"` 可启动连接本机网关的 Mac 客户端，双击 Esc 停止任务。网关以 Ctrl+C 停止。`SD_CHAT_URL` 默认是 `http://127.0.0.1:3425/v1/chat/completions`，`SD_MODEL` 可以改成其他视觉模型。截图、任务、转写文字及最近动作会由 Magpie 转发到模型服务，上游可能收费。

## SGLang Streaming Session 后端

将 `SD_BACKEND=sglang` 与 `SD_SGLANG_URL`（默认 `http://127.0.0.1:30000`）一起设置，可切换为常驻增量 KV-Cache 模式（`sglang_session.py`）：

```bash
SD_BACKEND=sglang SD_SGLANG_URL=http://127.0.0.1:30000 uv run --directory gateway --frozen python server.py
```

- 每个 WebRTC 会话通过 `/open_session`（`streaming=True`）建立独立的 SGLang 流式会话，后续每轮仅向 `/generate` 发送增量块（显式时钟块、动作回执或 `NACK`、用户文字/语音以及最新 1 帧画面），不再重复发送 System Prompt 与历史上下文；断开时调用 `/close_session` 释放显存。
- 支持 `SVIEW v1` 多屏元数据解析、`<SILENT>` 静默等待、`computer.inspect` 高清帧请求与 `computer.inspect.started` 精确时间戳回显，以及按 `SD_CONTEXT_LIMIT`（默认 `131072`）与 `SD_CONTEXT_RESET_PERCENT`（默认 `0.8`）触发的**异步 Catch-up 无感上下文压缩**（默认开启 `SD_ASYNC_COMPACT=1`：旧会话不断流继续服务，后台通过 Radix Fork 摘要并开新会话倍速 Prefill 追平后原子切流；触达硬上限或设 `SD_ASYNC_COMPACT=0` 时回退同步滚动重置）。
- 通过 `SD_MODEL_PROFILE=auto` 可在建连时自动调用 SGLang `/get_model_info` 匹配模型模板与多模态占位符（内置 `qwen_vl`、`minicpm_o`、`gemma4`、`phi4mm`、`raw`）；设 `SD_COORD_MODE=norm1000` 可自动将 0–1000 归一化坐标换算为视频帧绝对像素。

## 语音

默认用 SenseVoice 本地识别。原始音频留在本机，转写文字随截图发给 Magpie。更换模式前先停掉当前网关。

- `SD_ASR=native` 不经任何外部 ASR，直接用 PyAV 将 WebRTC Opus 实时重采样为 16 kHz 单声道 PCM 存入环形缓冲，检测到语音能量即唤醒单模型并随 `audio_data`（WAV base64）增量送入 SGLang 流式会话；收到 `audio_clear` 立即清空缓冲。
- `SD_ASR=sensevoice` 使用网关自身锁定的 `sherpa-onnx-node` 在本机转写，约每 1.5 秒更新一次中间结果。首次安装时执行下方下载命令。

```bash
(
  set -e
  mkdir -p ~/.cache/openskydive/sensevoice
  cd ~/.cache/openskydive/sensevoice
  base=https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main
  curl -fLO "$base/model.int8.onnx"
  curl -fLO "$base/tokens.txt"
  shasum -a 256 -c <<'SUM'
c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51  model.int8.onnx
f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc  tokens.txt
SUM
)
uv run --directory gateway --frozen python server.py
```

在已设置 `SKYDIVE_SIGNAL` 的终端运行 `"$app" --anonymous --realtime-probe --test-pattern --voice-pattern`。此探针只发送合成语音和画面。中间识别结果可提前触发视觉请求，修订时取消旧请求，最终转写确认后才下发动作。连续语音最多每 30 秒切段，约 800 ms 静音也会结束一段。分段可能早于语义结束。

## 时序和边界

1. `server.py` 协商 H.264、Opus 和预协商 DataChannel 0。aiortc 可能把 RTP 填充交给解码器，进程启动时过滤空 H.264 包，避免 PyAV 将其解释为流结束。
2. 仅保留带递增 STIME v3 采集时间的最新画面。`terra.py` 给模型发送一张 JPEG、用户任务和最近成功动作。模型返回单步 JSON。点击自动拆成绝对移动和点击，两条命令共用原帧时间。
3. 完整收到动作回执后，等待更新画面。通过缩略图像素差判断变化，短暂稳定后取帧，约 850 ms 未稳定则再观察最新帧。模型响应时画面大幅改变会重新规划。时间戳不能保证页面已加载，局部变化也可能漏检。
4. 显式服务端状态机（`IDLE / PERCEIVING / THINKING / ACTING / WATCHING / INSPECTING / INTERRUPTED`）：静止屏幕下发文字或语音可直接复用最新画面槽；使用 RGB 缩略图差分避免纯色变化漏检；模型输出 `<SILENT>` / `wait` 时进入 `WATCHING`，无新语音/文字时也能靠画面变化、原生音频到达或 `SD_WATCH_HEARTBEAT_S`（默认 `2.0` s）自主唤醒；支持 `drag / hold / release / confirm / inspect` 动作、`audio_clear` 清空在途语音缓冲，以及 `SD_MAX_STEPS`（默认 `24`，设为 `0` 不限步数）。未实现多屏切换、历史恢复和官方审核。

本目录用于调用真实模型。只想验证客户端协议时，按[合成图示例](../DEVELOPMENT.zh-CN.md#先试两张合成图)构建客户端并安装回放依赖，再从仓库根目录运行 `node tools/sd-probe.mjs`。探针使用 `tests/replay/` 下的离线回放服务。网关自身的离线回归测试用 `uv run --directory gateway --frozen python -m unittest -v`。

公开源码使用 `tests/replay/sd-probe-scenario.mjs` 合成事件，不附带真实服务的会话录制。若有 `tests/replay/fixtures/official-pattern-1/`，两套测试还会读取合成视频，逐帧对照 `events.jsonl` 的采集时间。Python 测试另用 `core/tests/fixtures/` 中的两端信令、会话创建和动作回执样例验证网关。
