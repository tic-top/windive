# Windive

**Sign in to Codex, then let Skydive drive your Windows PC or Mac.**

Windive is an open-source desktop client that runs Skydive, the computer-use agent, with your existing Codex / ChatGPT sign-in. You give it a task by typing or speaking; it streams your screen to the realtime service and carries out the mouse and keyboard actions it gets back. Windows is the main target; macOS is supported from the same shared core.

Inside the code the app is still called **OpenSkydive** (binaries, bundle ids and project names keep that name).

> [!IMPORTANT]
> Windive is an unofficial community project. It is not affiliated with, endorsed by, or supported by OpenAI. "Skydive", "Codex" and "ChatGPT" are names of their respective owners and are used here only to describe what the client works with. The realtime interface it talks to is not public and may change or stop working at any time. Using it with an official account is subject to the provider's terms of use; you are responsible for how you use it.

## What it does

- Native realtime client on both platforms: local screen capture, H.264 encoding and WebRTC transport, with control commands executed locally (SendInput on Windows, CGEvent on macOS).
- Uses the ChatGPT session of your local Codex install. The client does not read credential files and never sends ChatGPT credentials to a non-official endpoint.
- Text and voice tasks, multi-display sharing, on-screen confirmation for sensitive actions, canvases and annotations, and an optional in-memory prompt history.
- Can also talk to any compatible self-hosted SD service (`SKYDIVE_SIGNAL`), including the offline replay gateway in `replay/` used by the tests.

The client streams your screen continuously while a session runs (and your microphone in voice mode), and actions run on your real desktop. Hide private information first and try it in an isolated environment. Press Esc twice to stop; actions already taken cannot be undone.

## Requirements

| | Windows | macOS |
|---|---|---|
| OS | Windows 10 version 2004 (build 19041) or later, x64 (ARM64 and x86 cross-build only) | macOS 14 or later (universal arm64 + x86_64 build) |
| Sign-in | [Codex](https://openai.com/codex) installed and signed in with ChatGPT (`codex.exe`, found automatically or via `SKYDIVE_CODEX`) | The ChatGPT desktop app with its bundled Codex sign-in helper, signed in |
| GPU | An NVIDIA or AMD hardware H.264 encoder (Media Foundation). Intel is untested and there is no software-encoder fallback ([Windows/NativeVideo.md](Windows/NativeVideo.md)) | VideoToolbox (built in) |
| Permissions | none beyond a normal interactive desktop; do not run as administrator | Screen Recording, Accessibility, and Microphone for voice |

On macOS the welcome animation and keyboard artwork in onboarding are read from a local Skydive install if one is present.

## Quick start

### Download

Prebuilt builds, when published, are on the [Releases](https://github.com/tic-top/windive/releases) page:

- **Windows:** `Windive-windows-x64.zip`, a self-contained x64 build. Unzip it and run `OpenSkydive.exe`; no .NET install is needed. The build is not code-signed, so Windows SmartScreen may warn about an "unknown publisher".
- **macOS:** `Windive-macos-universal.zip`, a universal app (arm64 and x86_64). It is only ad-hoc signed and not notarized by Apple, so the first time right-click `OpenSkydive.app` and choose **Open**, or run `xattr -dr com.apple.quarantine OpenSkydive.app`.

On first launch the setup guide walks through permissions, the shortcut, and voice. Open the bar with `Ctrl+Alt+Space` (Windows) or `⌃Space` (macOS), type a task and press Send / Return.

### Build from source on Windows

Requirements: Visual Studio 2022 with the C++ workload (x64 Native Tools prompt), Windows SDK, C++/WinRT, .NET 8 SDK, and Rust (`winget install Rustlang.Rustup`).

```cmd
:: from a "x64 Native Tools Command Prompt for VS 2022", in the Windows folder
call BuildNative.cmd bin\native-x64
bin\native-x64\OpenSkydive.exe --realtime
```

`BuildNative.cmd` builds the Rust core (`SkydiveCore.dll`), the GPU video helpers (`NativeVideoAMD.exe`, `NativeVideoNVIDIA.exe`) and a self-contained `dotnet publish` of the app into a new output folder. See [Windows/README.md](Windows/README.md) for the probes, other architectures and diagnostics.

### Build from source on macOS

Requirements: macOS 14+, Xcode with the macOS 15 SDK, Rust (`brew install rustup`), and Node.js for the tests.

```bash
./build.sh                 # builds core/, runs the doc checks, swift build, writes dist/OpenSkydive.app
open dist/OpenSkydive.app
```

### Try it offline first

Both clients can run a full session against a local replay gateway with a synthetic test card: no sign-in, no screen capture, no real input.

```bash
npm ci --prefix replay --ignore-scripts
node scripts/sd-probe.mjs                                              # macOS: dist/OpenSkydive.app
node scripts/sd-probe.mjs Windows/bin/native-x64/OpenSkydive.exe       # Windows
```

## Configuration

Settings live in the app's Settings window. These environment variables are read at startup:

| Variable | Platform | Meaning |
|---|---|---|
| `SKYDIVE_SIGNAL` | both | Full signaling URL of another SD service (default `https://chatgpt.com/realtime/sd`). HTTPS, or HTTP on a loopback address only. ChatGPT credentials are never sent to it. |
| `SKYDIVE_CODEX` | Windows | Path to the `codex.exe` used as the sign-in helper. When set, only this file is used; otherwise the usual install locations and `PATH` are searched. |
| `SKYDIVE_ACCOUNT_ID` | Windows | Owner of the in-memory history and checkpoints; on the official endpoint the signed-in account must match it. |
| `SKYDIVE_CURSOR_SPEED` | Windows | Model pointer speed preset: `deliberate`, `balanced` (default) or `fast`. On macOS use `defaults write` with the key `skydive.cursorSpeed`. |
| `SKYDIVE_TRACE` | both | Directory for a local session trace (`events.jsonl`, plus `video.h264` on macOS). May contain what you typed; it stays on your machine. |
| `SKYDIVE_TRACE_VIDEO` | macOS | `0` skips writing `video.h264` in a trace. |
| `SKYDIVE_TIMING` | Windows | `1` prints one JSON timing line per successful command to stderr. |
| `SKYDIVE_FFMPEG` | Windows | Absolute path of a trusted `ffmpeg.exe`, used only by the loopback tests. |

Useful flags: `--realtime`, `--execute "task"`, `--voice`, `--latency-metrics`, `--all-displays` (macOS). The experimental self-hosted gateway in [`gateway/`](gateway/README.md) has its own settings (`SD_ASR`, `SD_MODEL`, `SD_CHAT_URL`).

## Architecture in brief

```
            ┌──────────────── core/ (Rust) ────────────────┐
            │ session events, command queue, keymap, motion │
            │ frame cadence, history, display layout, STIME │
            └───────▲───────────────────────────────▲──────┘
          C ABI     │ (per-frame C calls,            │ per-event JSON handles)
     ┌──────────────┴───────────┐        ┌──────────┴───────────────────┐
     │ macOS shell (Swift)      │        │ Windows shell (C# + C++)      │
     │ ScreenCaptureKit,        │        │ WGC, D3D11, Media Foundation, │
     │ VideoToolbox, LiveKit    │        │ SIPSorcery WebRTC, SendInput  │
     │ WebRTC, CGEvent          │        │                               │
     └──────────────────────────┘        └───────────────────────────────┘
```

All platform-neutral logic lives once in the [Rust core](core/README.md) behind a [C interface](core/include/SkydiveCore.h); the Swift and C# shells only capture, encode, transport and execute. Language-neutral JSON fixtures in `core/tests/fixtures/` are replayed by `cargo test`, a Swift probe and a C# test, so both clients behave the same. The reference behaviour is the original macOS Skydive app, documented in the notes below.

## Documentation

Most deeper docs are in Chinese:

- [AGENTS.md](AGENTS.md): engineering rules and the per-PR check list (also for coding agents)
- [core/APPLICATION.md](core/APPLICATION.md): architecture and state transitions
- [scripts/sd-probe.mjs](scripts/sd-probe.mjs): data flow and how to plug in your own model service
- [Windows/README.md](Windows/README.md): Windows build, probes and measurements

## Contributing

Issues and pull requests are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md) first; all tests run locally (there is no CI). Security issues: see [SECURITY.md](SECURITY.md). This project follows the [Code of Conduct](CODE_OF_CONDUCT.md).

## License

[Apache License 2.0](LICENSE). Third-party components keep their own licenses; read `licenses/SIPSorcery.md` in the Windows build output before redistributing.

---

## 详细说明（中文）

用语音或文字让 AI 操作桌面。macOS 和 Windows 都是原生 SD 实时客户端，自定义模型由外部 SD 服务接入。OpenSkydive 是独立社区项目，与 OpenAI 无隶属关系。官方实时接口未公开，兼容性可能变化。

[Agent 规则](AGENTS.md) · [项目主页源码](docs/index.html) · [架构与状态转换](core/APPLICATION.md) · [数据流与模型接入](scripts/sd-probe.mjs) · [Windows](Windows/README.md) · [点击延迟实测](#点击延迟实测)

### 两端原生实时链路

macOS 和 Windows 都在本地采集、筛帧、编码，再用 WebRTC 传输视频并接收控制命令。Windows 的实时构建方式见 [原生实时版](Windows/README.md#原生实时版)，无需浏览器运行时。

| 职责 | macOS | Windows |
|---|---|---|
| 采集 | `RealtimeScreenCapture.start`，ScreenCaptureKit | `NativeVideo.RunAsync`，Windows Graphics Capture |
| 帧节拍 | `ModelVideoCadence.delay` | `GpuVideo.cpp` 中的 `streamVideo` |
| 像素和编码 | CVPixelBuffer，VideoToolbox | D3D11，NV12，Media Foundation |
| 视频提交 | `SkydiveRealtimePeer.pushVideo`，LiveKit WebRTC 编码器回调 | `NativePeer.Push`，SIPSorcery 接收已编码帧 |
| 控制 | `RealtimeCommands.swift`，CGEvent | `NativeCommands.AcceptAsync`，SendInput |

两端共用 [Rust core](core/README.md)，对外是 [C 接口](core/include/SkydiveCore.h)。共享部分负责会话事件、连接请求、命令队列、历史、输入接管、帧节拍、动作时间戳校验、H.264 STIME v3 和 SVIEW v1 编码。窗口、WebRTC 传输和系统输入由原生层执行。Swift 静态链接 `libSkydiveCore.a`（`build.sh` 先运行 `core/build-apple.sh`），Windows 主程序和 GPU 子进程加载同目录的 `SkydiveCore.dll`。构建需要 Rust（`brew install rustup` 或 `winget install Rustlang.Rustup`）。

`bash scripts/equivalence-check.sh` 让两端输入适配器以演练模式跑同一组种子命令（`core/tests/fixtures/equivalence`），逐步比较各自记录的系统输入；Windows 上用 `--windows` 对照已提交的轨迹。`dotnet run --project Tests/NativePeer` 可独立验证本地传输。Mac 的 `--mac-probe` 和 Windows 的 `Tests/WindowsSession` 回放同一组 `core/tests/fixtures/session`、`core/tests/fixtures/nack`；设置 `SKYDIVE_SESSION_FIXTURE` 为 `Tests/SessionEvents.json` 的绝对路径时，Mac 也回放旧格式事件。

### 先试两张合成图

在 macOS 14+ 安装带 macOS 15 SDK 的 Xcode 和 Node.js，在项目根目录运行以下命令。首次构建会下载依赖。测试只连接本机模拟服务，无需登录，不读取桌面或执行点击。

```bash
./build.sh
npm ci --prefix replay --ignore-scripts
node scripts/sd-probe.mjs
```

探针会临时启动本机 SD 回放网关，发合成 H.264 视频，检查会话、输入确认、第一批动作回执及第二个目标。可在脚本后指定客户端可执行文件路径。通过回放不代表官方服务已授权或可用。

### 连接 SD 服务

两端默认 `https://chatgpt.com/realtime/sd`。官方直连需要可用的登录和服务权限：Mac 用 ChatGPT 桌面版内置的 Codex 登录助手，Windows 用已安装的 Codex（或 `SKYDIVE_CODEX` 指定的 `codex.exe`）。未登录时开始会话会提示登录，不会自动回退。

本机已运行 Magpie 时，可用 `uv run --directory gateway --frozen python server.py` 启动 [Terra 实验网关](gateway/README.md)，再用下方命令测试。默认用本地 SenseVoice 转写语音，首次使用请运行 `npm ci --prefix gateway --ignore-scripts` 并按网关说明安装模型。仅用文字可设置 `SD_ASR=off`。`replay/` 只做离线回放，不调用模型。

启动时用 `SKYDIVE_SIGNAL` 覆盖完整信令地址：允许 HTTPS，HTTP 仅限回环地址。自定义服务不会收到 ChatGPT 凭据。模型选择、供应商协议和鉴权都由外部 SD 服务处理。以下命令假设本机已有兼容服务，只用合成图测试：

```bash
SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd \
  dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --anonymous --realtime-probe --test-pattern
```

```powershell
$env:SKYDIVE_SIGNAL = "http://127.0.0.1:8790/realtime/sd"
.\dist\win-x64\OpenSkydive.exe --realtime --pattern
```

双击 `docs/index.html` 可离线查看操作示意和实测数据。运行真实任务前请确认目标服务可信、收起私人信息，并在隔离环境测试。客户端会持续发送屏幕视频，语音模式还会发送麦克风音频。动作会在本机执行。双击 Esc 停止，已执行的操作无法撤回。

#### 截图性能记录

2026-12-16 本地实测，单位为 ms。每行是独立计时的总耗时，不含模型、网络或动作执行。Mac 的持续采集已预热，Windows 为逐次 GDI 采集。

| 平台和路径 | 输出 | 样本 | P50 | P95 |
|---|---|---:|---:|---:|
| Mac 单次截图 + PNG | 1600×900 | 50 | 66.74 | 73.77 |
| Mac 单次截图 + JPEG | 1600×900 | 50 | 40.03 | 46.66 |
| Mac 等新回调和新时间戳 + JPEG | 1600×900 | 50 | 9.95 | 12.28 |
| Windows x64 GDI + PNG | 2560×1600 | 100 | 634.67 | 741.78 |
| Windows x64 GDI + JPEG | 2560×1600 | 100 | 70.56 | 79.66 |
| Windows x64 GDI 缩放 + JPEG | 1600×1000 | 100 | 62.79 | 78.65 |

以上为旧截图路径的独立测量，不代表 SD 视频吞吐或真实点击到下一动作的延迟。

### 运行

需要 macOS 14+ 和支持 macOS 15 SDK 的 Xcode。编译会下载 LiveKit WebRTC SDK，并检查应用同时包含 arm64 和 x86_64。Windows x64、ARM64 和 x86 的构建及运行方式见 [Windows 客户端](Windows/README.md)。

```bash
./build.sh
open dist/OpenSkydive.app
```

- 首次启动进入设置引导。欢迎动画和键盘图从本机的 ChatGPT Skydive 安装包读取。真实桌面操作需要屏幕录制和辅助功能权限，语音还需要麦克风权限。
- 默认使用本机 Codex 已登录的 ChatGPT 会话直连 `chatgpt.com/realtime/sd`。在 **Control computer** 输入任务后按 Return。点击麦克风可开启语音，点击波形可断开。信令地址由 `SkydiveRealtimeSignal` 注入，替换为其他兼容端点时客户端不会向该地址发送 ChatGPT 登录凭据。
- 用 `⌃Space` 或菜单栏图标打开浮条。双击 Esc 或按 `⇧⌘.` 停止并隐藏浮条。语音工作时按方形停止按钮可保留语音连接，点击浮条外会收起为浮标。右键菜单栏图标或浮条可以打开 Settings。
- 默认仅共享主屏。Settings 中的 **Share all displays** 或 `--all-displays` 会在实时模式中把其他显示器缩略图、预览屏和鼠标所在屏的序号及鼠标全局坐标也发给服务端。横屏和方屏右侧显示缩略图，竖屏显示在底部。点击缩略图切换活动屏，切屏后须用绝对坐标重新定位。更改此开关会断开当前连接。
- Mac 默认从视频中排除 OpenSkydive 的浮条、设置、确认窗、标注和画布。**浮窗下方的其他应用内容仍会被拍到**。任务文字仍会单独发送，系统指针和模型箭头也可以出现在视频里。无法确认自身进程时停止采集。
- Settings 中的 **Include OpenSkydive windows in realtime video** 会将本应用界面也发给实时服务，每次启动默认关闭。**Draw the system pointer into realtime video** 会改用客户端合成的箭头并排除单独的模型指针窗口。改动任一选项会断开当前实时连接。
- 实时操作中，蓝紫色箭头指向模型落点，系统指针可能暂时隐藏，原位置显示用户箭头。移动鼠标、按键或按下鼠标按钮会中断模型操作。拖动中断会释放按钮，恢复后须重新定位。模型的每次移动按速度预设分 8 ms 一步缓动到目标（默认 balanced，Mac 用 `defaults write` 设 `skydive.cursorSpeed`，Windows 用环境变量 `SKYDIVE_CURSOR_SPEED`，取值 `deliberate`、`balanced`、`fast`）。
- 右键浮条的 **Canvases** 可重开、关闭和移除画布。正常完成后画布保留在内存，旧画布不进入新任务的列表。开启共享自身界面时，仍可能拍到留在屏幕上的画布。
- **Keep prompts and session history in memory until quit** 默认关闭。开启后保留十条不同提示词、任务摘要及受支持的服务端历史项。右键浮条可清空或把提示词填回输入框。只有选择 **Resume checkpoint on next task**，且同一账号和端点确认检查点后，才会按请求返回历史页。纯本地任务笔记、提示词草稿及附件不会自动回传。
- 在设置中可以为新连接选择推理强度和帧遥测。有服务端用量数据时，浮条右键菜单显示输入和输出 token。语音暂停时停止提交画面并停用麦克风发送轨，按播放按钮或提交任务恢复。
- **Offer freehand ink** 默认开启。关闭后，新会话只在绘图能力列表中声明 `canvas` 和 `canvas.list`，方便对照服务端绘图选择。该选项不保证模型使用某条指令。
- 需要确认时，核对橙色标记的位置和动作。只有在时限内点击 **Allow once** 才能通过当前确认。拒绝、超时或撤回会停止后续操作。

#### Mac 验证

```bash
app=dist/OpenSkydive.app/Contents/MacOS/OpenSkydive
"$app" --mac-probe
"$app" --session-replay
"$app" --window-probe
"$app" --voice-probe
"$app" --exclusion-probe
```

`--mac-probe` 离线检查事件顺序、接管、任务和历史、合成多屏、确认、画布、高清检查及 H.264 编码。`--window-probe` 和 `--session-replay` 需要屏幕录制权限，仅采集本进程创建的测试窗口，点击只投递给该窗口。后者用本地协议事件驱动正式会话，检查高清编码与确认、超时、用户接管、两次点击和真实画布关窗重开。`--voice-probe` 通过 macOS 自带的 `say` 和 Samantha 语音生成测试音轨并检查独立的 WebRTC 音频设备。`--exclusion-probe` 在显示器上临时叠放两个进程的测试窗，裁取测试区域，对照过滤前后和 H.264 解码后的像素。以上均不联机，不向系统全局投递输入。

以下命令会使用登录会话向官方服务发送合成画面和测试指令，不发送其他窗口内容或麦克风音频。

```bash
"$app" --realtime-probe --test-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --resize-pattern
"$app" --realtime-probe --test-pattern --detail-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --nack-pattern
"$app" --realtime-probe --test-pattern --window-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --voice-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --voice-window-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --session-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --voice-session-pattern --latency-metrics
"$app" --realtime-probe --test-pattern --display-pattern
"$app" --realtime-probe --test-pattern --portrait-pattern
"$app" --realtime-probe --test-pattern --action-pattern
"$app" --realtime-probe --test-pattern --ink-pattern
"$app" --realtime-probe --test-pattern --canvas-pattern
"$app" --realtime-probe --test-pattern --canvas-list-pattern --without-ink
"$app" --realtime-probe --test-pattern --label-pattern --without-ink
"$app" --realtime-probe --test-pattern --label-pattern
"$app" --realtime-probe --test-pattern --inspect-pattern
```

绘图和检查探针可加 `--probe-prompt "…"` 换成自定义测试指令，`--probe-seconds N` 延长等待，检查模式下其他动作回 `skipped/unsupported` 并打印原始字段。前两项分别验证同尺寸和变尺寸的两轮定位。`--detail-pattern` 由本地触发，只发一帧高清蓝色目标，核对官方返回的采集时间和映射后的坐标。`--inspect-pattern` 额外要求服务端主动请求高清检查。`--nack-pattern` 发送一次模拟的鼠标移动接管通知。`--window-pattern` 让官方模型操作独立测试窗口，`--action-pattern` 只在内存中模拟输入。绘图测试在离屏表面执行，必须收到对应动作才通过。模型可能选择不同动作，未触发目标命令会报告失败。详见[高清检查](inspect-notes.md)和[历史与任务](history-notes.md)。

`--voice-pattern` 和 `--voice-window-pattern` 用 48 kHz 单声道合成语音通过 Opus 下达任务，不发送文本提示，不使用麦克风。后者要求点击事件命中本进程的 AppKit 窗口且引用当前画面。输出中的 `beforeEnd=true` 表示点击时合成语音仍在送入。`--display-pattern` 和 `--portrait-pattern` 分别合成横屏和竖屏，要求命中蓝色缩略图后在新帧中点击白框。

`--session-pattern` 和 `--voice-session-pattern` 使用正式 `RunState` 调度、帧节拍、命令队列和回执，分别传入文字与合成语音。测试用单窗口过滤器只采集本进程 640×480 测试卡，输入只交给测试窗。开始前检查输入框聚焦、暂停与恢复，要求暂停时没有提交帧，恢复后等到新帧才能操作。卡片角落有一个交替变色的小方块，用于持续产生新帧。

`--canvas-list-pattern` 要求收到真实的创建、列表两条指令，并在回执中逐个核对打开的画布 ID。`--canvas-pattern` 还要求收到带目标 ID 的绘图指令且该画布确有笔迹。`--without-ink` 仅供画布、列表、标签和高清检查对照使用。

### 模型与格式

- **Skydive 服务** 使用 GPT‑6.1 Terra。客户端通过 `chatgpt.com/realtime/sd` 交换 SDP，使用 WebRTC 媒体轨传输 H.264 屏幕视频与 Opus 音频，使用 DataChannel 传输 `SkydiveEvents/1` JSON，包括 `computer.commands` 和 `computer.command.results`。OpenAI 公开了 `gpt-6.1-terra` 的文本和图片 API，服务端流式会话的具体模型路由 ID、服务端权重格式与部署细节未公开。[官方系统卡](https://deploymentsafety.openai.com/gpt-6-1-terra/skydive) · [公开 API](https://developers.openai.com/api/docs/models/gpt-6.1-terra)


### 更新后的传输测量

Mac 端使用采集时间戳过滤动作前的帧，以完整帧回调唤醒命令执行器。两秒无新帧时沿用已有几何信息，`--latency-metrics` 会输出 `unchanged_timeout`。这项回退不能证明动作已显示。

下表为打开 WebRTC 统计后的六次合成图测试，每次使用 640×480 视频并命中两个目标。编码时间为 `totalEncodeTime / framesEncoded`，ICE RTT 为选中候选对的末次统计。帧率为发送端报告值，无法推断模型消费频率。

| 轮次 | 已编码 / 已发送 | FPS | 平均编码 ms | ICE RTT ms | 蓝框到点击命令 ms |
|---|---|---|---|---|---|
| 1 | 152 / 152 | 56 | 3.43 | 315 | 788 |
| 2 | 146 / 146 | 57 | 3.83 | 230 | 760 |
| 3 | 158 / 158 | 56 | 3.84 | 315 | 658 |
| 4 | 151 / 151 | 56 | 3.81 | 314 | 801 |
| 5 | 133 / 133 | 56 | 3.83 | 232 | 554 |
| 6 | 158 / 158 | 57 | 3.84 | 313 | 839 |

一台 Windows x64 云端开发机的 `--rtc-loopback` 在 2.15 秒内完成启动、H.264 双目标解码和四条回执校验，没有驱动真实鼠标。远程桌面断开时没有可供 DXGI 采集的活动输出。

第二台 Windows x64 机器在交互式 Console 会话中也通过了回环。GDI 测试 100 次，采集 P50/P95 为 47.22/58.60 ms，PNG 编码为 581.17/658.27 ms，合计为 629.02/713.59 ms。此测试不包含网络和推理。DXGI 在静态桌面与临时动画测试中都只获得首帧，其中一次采集 45.42 ms，含回读 29.21 ms。没有连续帧样本，无法计算呈现间隔。WebRTC 回环的合成画面不经过 GDI 或 DXGI，不能代表真实桌面到模型的控制延迟。

### 轨迹录制与回放对比

设置 `SKYDIVE_TRACE=<目录>` 后，Mac 客户端会写出 `events.jsonl` 和 `video.h264`。`events.jsonl` 记录双向控制事件、请求里的 `session` 对象和每个编码帧的元数据（采集 NTP、字节数、是否关键帧、编码耗时、在码流中的偏移），`video.h264` 是实际发出的 Annex B 码流。轨迹不含 SDP、请求头或凭据。`SKYDIVE_TRACE_VIDEO=0` 时不存码流。

[`replay/gateway.mjs`](replay/gateway.mjs) 是本机 `/realtime/sd` 回放网关：它按录制里的时间间隔，把官方服务端发出的事件原样重放给任意客户端。每个事件跟在它在录制中的触发事件之后（任务文字或上一批回执），间隔相同。命令引用的帧会换成这个客户端自己的帧，帧龄尽量和官方一致。网关用同样的格式记录客户端的行为。Mac 与 Windows 都通过 `SKYDIVE_SIGNAL` 连接网关，凭据只会发给官方端点。

```sh
npm ci --prefix replay
node replay/gateway.mjs --trace replay/fixtures/official-pattern-1 --out traces/replay-mac-1 --once &
SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd "$app" --realtime-probe --test-pattern
```

在 Windows 上，`powershell -ExecutionPolicy Bypass -File replay\run-windows.ps1 -Exe <OpenSkydive.exe>` 会启动网关、运行 `--realtime --pattern`，并把结果写到 `traces\replay-win-1`。新版 Windows 码流携带 STIME，旧版缺少该字段时网关用帧到达时间估计采集时间。`compare.mjs` 生成单文件 HTML，含指标表、时间线，以及用 WebCodecs 解码 H.264 的同步播放器（需要 Chrome 或 Edge）。
