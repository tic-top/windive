# OpenSkydive 开发与验证指南

[English overview](README.md) · [中文使用指南](README.zh-CN.md) · [本机合成测试](#先试两张合成图) · [Mac 验证](#mac-验证) · [轨迹录制与回放](#轨迹录制与回放对比)

[会话状态图](docs/skydive-states.html) · [架构与状态转换](core/APPLICATION.md) · [数据流与模型接入](docs/realtime-sd.md) · [Windows](clients/windows/README.md)

## 客户端分层

跟踪一次任务，从两端的 `SessionController` 开始。它把用户操作和服务端事件交给 [Rust 状态机](core/src/application/mod.rs)，再由 `EffectExecutor` 按顺序执行返回的动作。新增两端共用的行为时，先看[状态转换表](core/APPLICATION.md)和[回放夹具](core/tests/fixtures/application/)。

| 我要看什么 | macOS | Windows |
|---|---|---|
| 启动应用、组装窗口 | [OpenSkydiveApp](clients/macos/App/OpenSkydiveApp.swift) | [Program](clients/windows/App/Program.cs) · [Realtime](clients/windows/App/Realtime.cs) |
| 提交任务、暂停、断开 | [SessionController](clients/macos/Session/SessionController.swift) | [SessionController](clients/windows/Session/SessionController.cs) |
| 执行 Rust 返回的动作 | [EffectExecutor](clients/macos/Session/EffectExecutor.swift) | [EffectExecutor](clients/windows/Session/EffectExecutor.cs) |
| 执行命令、确认、用户接管 | [CommandRunner](clients/macos/Session/CommandRunner.swift) | [CommandRunner](clients/windows/Session/CommandRunner.cs) |
| 显示任务和语音状态 | [ViewState](clients/macos/UI/ViewState.swift) | [ViewState](clients/windows/UI/ViewState.cs) |

两端的 `Core/` 封装 Rust 接口，`Capture/` 采集和编码，`Transport/` 处理信令与媒体，`Input/` 执行系统输入，`Overlay/` 绘制指针和标注。平台探针放在 `Probes/`，两端共用[测试与回放](tests/)和[验证工具](tools/)。

## 两端原生实时链路

macOS 和 Windows 都在本地采集、筛帧、编码，再用 WebRTC 传输视频并接收控制命令。Windows 的实时构建方式见 [原生实时版](clients/windows/README.md#原生实时版)，无需浏览器运行时。

| 职责 | macOS | Windows |
|---|---|---|
| 采集 | `RealtimeScreenCapture.start`，ScreenCaptureKit | `NativeVideo.RunAsync`，Windows Graphics Capture |
| 帧节拍 | `ModelVideoCadence.delay` | `GpuVideo.cpp` 中的 `streamVideo` |
| 像素和编码 | CVPixelBuffer，VideoToolbox | D3D11，NV12，Media Foundation |
| 视频提交 | VideoToolbox → `TailRtcPeer` → `windive-rtc` | `NativeVideo.exe` → `TailRtcPeer` → `windive-rtc` |
| 控制 | `RealtimeCommands.swift`，CGEvent | `NativeCommands.AcceptAsync`，SendInput |

两端共用 [Rust core](core/README.md)，对外是 [C 接口](core/include/SkydiveCore.h)。共享部分负责会话事件、连接请求、命令队列、历史、输入接管、帧节拍、动作时间戳校验、H.264 STIME v3 和 SVIEW v1 编码。窗口和系统输入由原生层执行，WebRTC 由三端共享的 `windive-rtc` 处理。Swift 静态链接 `libSkydiveCore.a`（`build.sh` 先运行 `core/build-apple.sh`），Windows 主程序和 GPU 子进程加载同目录的 `SkydiveCore.dll`。构建需要 Rust（`brew install rustup` 或 `winget install Rustlang.Rustup`）。

`bash tools/equivalence-check.sh` 让两端输入适配器以演练模式跑同一组种子命令（`core/tests/fixtures/equivalence`），逐步比较各自记录的系统输入；Windows 上用 `--windows` 对照已提交的轨迹。`dotnet run --project tests/NativePeer` 可独立验证本地传输，最后一行列出每一步耗时，失败时报出卡住的步骤、已等时长和已完成的步骤。其中约 15 秒是等 helper 发现对端无声消失：先收到 ICE 断开，再按 libwebrtc 的 15 秒规则失败，见 [ICE 断开与失败](clients/tailrtc/README.md#ice-断开与失败)。新测试合并前可用 `node tools/repeat.mjs 5 -- dotnet run --no-build --project tests/NativePeer` 连续跑 5 次，报告失败次数和耗时，失败的输出存到临时目录。Mac 的 `--mac-probe` 和 Windows 的 `tests/WindowsSession` 回放同一组 `core/tests/fixtures/session`、`core/tests/fixtures/nack`；设置 `SKYDIVE_SESSION_FIXTURE` 为 `tests/SessionEvents.json` 的绝对路径时，Mac 也回放旧格式事件。

## 先试两张合成图

在 macOS 14+ 安装带 macOS 15 SDK 的 Xcode、Rust 和 Node.js 20+，在项目根目录运行以下命令。首次构建会下载依赖。测试只连接本机模拟服务，无需登录，不读取桌面或执行点击。

```bash
./build.sh
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
```

Windows 在 VS 2022 x64 Native Tools 命令提示符中从项目根目录执行，首次构建请使用新的输出目录。

```cmd
call clients\windows\BuildNative.cmd "%CD%\dist\win-x64"
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
```

探针会临时启动本机 SD 回放网关，发合成 H.264 视频，检查会话、输入确认、第一批动作回执及第二个目标。可在脚本后指定客户端可执行文件路径。通过回放不代表官方服务已授权或可用。

## 连接 SD 服务

两端默认 `https://chatgpt.com/realtime/sd`。请安装带 Codex 登录助手的 ChatGPT 或 Codex 桌面版，用有服务权限的 ChatGPT 账号登录。两端首次引导都会检查账号，点击 **Open desktop app** 可打开对应应用，登录后点 **Check again**。开始会话时会重新检查。自定义端点跳过账号步骤。

两端只使用通过系统验证的桌面应用内置助手。单独安装 CLI 或配置 API 密钥无法满足登录要求。`CODEX_CLI_PATH` 只能指定可信候选中的某个完整路径，指定不匹配时会报错。运行 `--login-helper-probe` 可单独检查定位结果，不启动助手或读取凭据。

本机已运行 Magpie 时，可用 `uv run --directory gateway --frozen python server.py` 启动 [Terra 实验网关](gateway/README.md)，再用下方命令测试。默认用本地 SenseVoice 转写语音，首次使用请运行 `npm ci --prefix gateway --ignore-scripts` 并按网关说明安装模型。仅用文字可设置 `SD_ASR=off`。`tests/replay/` 只做离线回放，不调用模型。

启动时用 `SKYDIVE_SIGNAL` 覆盖完整信令地址：允许 HTTPS，HTTP 仅限回环地址。自定义服务不会收到 ChatGPT 凭据。模型选择、供应商协议和鉴权都由[外部 SD 服务](docs/realtime-sd.md)处理。以下命令假设本机已有兼容服务，只用合成图测试：

```bash
SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd \
  dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --anonymous --realtime-probe --test-pattern
```

```powershell
$env:SKYDIVE_SIGNAL = "http://127.0.0.1:8790/realtime/sd"
.\dist\win-x64\OpenSkydive.exe --realtime --pattern
```

双击 `docs/replay.html` 可离线查看操作示意和实测数据。运行真实任务前请确认目标服务可信、收起私人信息，并在隔离环境测试。客户端会持续发送屏幕视频，语音模式还会发送麦克风音频。动作会在本机执行。双击 Esc 停止，已执行的操作无法撤回。

### 截图性能记录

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

## 运行 macOS 客户端

需要 macOS 14+ 和支持 macOS 15 SDK 的 Xcode。构建会核对应用和 `windive-rtc` 同时包含 arm64 和 x86_64。Windows x64 和 ARM64 的构建及运行方式见 [Windows 客户端](clients/windows/README.md)。

```bash
./build.sh
open dist/OpenSkydive.app
```

- 首次启动进入设置引导。欢迎动画和键盘图从本机的 ChatGPT Skydive 安装包读取。真实桌面操作需要屏幕录制和辅助功能权限，语音还需要麦克风权限。
- 默认通过 ChatGPT 或 Codex 桌面版内置的登录助手连接 `chatgpt.com/realtime/sd`。在 **Control computer** 输入任务后按 Return。点击麦克风可开启语音，点击波形可断开。信令地址由 `SkydiveRealtimeSignal` 注入，替换为其他兼容端点时客户端不会向该地址发送 ChatGPT 登录凭据。
- 用 `⌥Space` 或菜单栏图标打开浮条，快捷键可在 Settings 里改（升级前已在用的 `⌃Space` 会保留）。双击 Esc 或按 `⇧⌘.` 停止并隐藏浮条。语音工作时按方形停止按钮可保留语音连接，点击浮条外会收起为浮标。右键菜单栏图标或浮条可以打开 Settings。
- 默认仅共享主屏。Settings 中的 **Share all displays** 或 `--all-displays` 会在实时模式中把其他显示器缩略图、预览屏和鼠标所在屏的序号及鼠标全局坐标也发给服务端。横屏和方屏右侧显示缩略图，竖屏显示在底部。点击缩略图切换活动屏，切屏后须用绝对坐标重新定位。更改此开关会断开当前连接。
- Mac 默认从视频中排除 OpenSkydive 的浮条、设置、确认窗、标注和画布。**浮窗下方的其他应用内容仍会被拍到**。任务文字仍会单独发送，系统指针和模型箭头也可以出现在视频里。无法确认自身进程时停止采集。
- Settings 中的 **Include OpenSkydive windows in realtime video** 会将本应用界面也发给实时服务，每次启动默认关闭。**Draw the system pointer into realtime video** 会改用客户端合成的箭头并排除单独的模型指针窗口。改动任一选项会断开当前实时连接。
- 实时操作中，蓝紫色箭头指向模型落点，系统指针可能暂时隐藏，原位置显示用户箭头。移动鼠标会中断模型的指针操作，不影响正在进行的打字、按键和画图；按键会中断模型的键盘和指针操作；点击或滚动会中断全部输入。拖动中断会释放按钮，恢复后须重新定位。模型的每次移动按速度预设分 8 ms 一步缓动到目标（默认 balanced，在 Settings 的 Mouse speed 里选，下次会话生效）。
- 右键浮条的 **Canvases** 可重开、关闭和移除画布。正常完成后画布保留在内存，旧画布不进入新任务的列表。开启共享自身界面时，仍可能拍到留在屏幕上的画布。
- **Remember prompts, and session history until quit** 默认开启。发出的提示词存在本机，最多 100 条，重启后仍在；输入框光标在首行时按上键取回，按下键返回，越过最新一条时还原草稿。任务摘要及受支持的服务端历史项只留在内存。右键浮条可清空或把最近十条提示词填回输入框，清空和关闭开关都会删除本机记录，关闭的选择会保留。只有选择 **Resume checkpoint on next task**，且同一账号和端点确认检查点后，才会按请求返回历史页。纯本地任务笔记、提示词草稿及附件不会自动回传。
- 在设置中可以为新连接选择推理强度。语音暂停时停止提交画面并停用麦克风发送轨，按播放按钮或提交任务恢复。
- **Offer freehand ink** 默认开启。关闭后，新会话只在绘图能力列表中声明 `canvas` 和 `canvas.list`，方便对照服务端绘图选择。该选项不保证模型使用某条指令。
- 需要确认时，核对橙色标记的位置和动作。只有在时限内点击 **Allow once** 才能通过当前确认。拒绝、超时或撤回会停止后续操作。

### Mac 验证

```bash
app=dist/OpenSkydive.app/Contents/MacOS/OpenSkydive
"$app" --mac-probe
"$app" --session-replay
"$app" --window-probe
"$app" --voice-probe
"$app" --exclusion-probe
```

`--mac-probe` 离线检查事件顺序、接管、任务和历史、合成多屏、确认、画布、高清检查及 H.264 编码。`--ink-benchmark` 用 1024 条标记和一条正在播放的橡皮擦，对比整屏重画与缓存分层的每帧耗时（离屏位图）；Windows 用 `OpenSkydive.exe --ink-benchmark` 测同一场景，`--windows-probe` 的笔迹耗时部分只检查长笔迹每帧中位数不超过 200 ms，不再计时整屏重画。`--window-probe` 和 `--session-replay` 需要屏幕录制权限，仅采集本进程创建的测试窗口，点击只投递给该窗口。后者用本地协议事件驱动正式会话，检查高清编码与确认、超时、用户接管、两次点击和真实画布关窗重开。`--voice-probe` 通过 macOS 自带的 `say` 和 Samantha 语音生成测试音轨并检查合成 PCM 输入。`--exclusion-probe` 在显示器上临时叠放两个进程的测试窗，裁取测试区域，对照过滤前后和 H.264 解码后的像素。以上均不联机，不向系统全局投递输入。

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
"$app" --realtime-probe --test-pattern --reconnect-pattern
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

绘图和检查探针可加 `--probe-prompt "…"` 换成自定义测试指令，`--probe-seconds N` 延长等待，检查模式下其他动作回 `skipped/unsupported` 并打印原始字段。前两项分别验证同尺寸和变尺寸的两轮定位。`--detail-pattern` 由本地触发，只发一帧高清蓝色目标，核对官方返回的采集时间和映射后的坐标。`--inspect-pattern` 额外要求服务端主动请求高清检查。`--nack-pattern` 发送一次模拟的鼠标移动接管通知。`--window-pattern` 让官方模型操作独立测试窗口，`--action-pattern` 只在内存中模拟输入。绘图测试在离屏表面执行，必须收到对应动作才通过。模型可能选择不同动作，未触发目标命令会报告失败。

`--voice-pattern` 和 `--voice-window-pattern` 用 48 kHz 单声道合成语音通过 Opus 下达任务，不发送文本提示，不使用麦克风。后者要求点击事件命中本进程的 AppKit 窗口且引用当前画面。输出中的 `beforeEnd=true` 表示点击时合成语音仍在送入。`--display-pattern` 和 `--portrait-pattern` 分别合成横屏和竖屏，要求命中蓝色缩略图后在新帧中点击白框。

`--session-pattern` 和 `--voice-session-pattern` 使用正式会话的调度、帧节拍、命令队列和回执，分别传入文字与合成语音。测试用单窗口过滤器只采集本进程 640×480 测试卡，输入只交给测试窗。开始前检查输入框聚焦、暂停与恢复，要求暂停时没有提交帧，恢复后等到新帧才能操作。卡片角落有一个交替变色的小方块，用于持续产生新帧。

`--reconnect-pattern` 用 `SessionController.beginRealtime` 和 `SessionLink.live` 的登录、连接与传输验证断线自动重连，只把采集换成本进程的 640×480 测试窗，不开麦克风。测试窗依次出现 8 个绿色方块，模型点中第 2 个后，探针对本进程启动的 `windive-rtc` 子进程发 `SIGSTOP`，默认 40 秒后 `SIGCONT`（`--outage-seconds N` 可改），让 helper 自己按 ICE 超时发现断线。之后等待应用进入重连倒计时、建立新会话并继续点完方块。会话记录写入 `SKYDIVE_TRACE`（未设置时为临时目录，默认不存视频），探针按记录逐条打印断开、发现、每次连接、恢复和完成的时间，并给出五项结论：首次连接被接受并开始操作、发现断线并倒计时、新 `session.created` 接受续接历史、任务在新连接上继续完成、已回执的文字不重发且同一点击不执行两次。任务存储放在临时目录，默认按 Remember tasks 关闭运行（本次会话用临时任务库），`--remember-tasks` 按开启运行。待发表默认打开（Remember tasks 关时用本次会话的临时任务库），首个请求以 `session.input` 带文字；`--no-outbox` 关掉它，文字回到首帧后直接发送。`--second-text` 在第一条文字提交后立即再提交一条不需要操作画面的文字，用来看排队的第二条；`--outage-at offer|accepted|update` 选断线时机：首个请求发出后 0.3 s、收到 `input.accepted` 后、点中第 2 个方块后（默认）。每次运行打印 `outbox_record`（文字是否在首个请求里、提交号、每条连接的文字、回执和 `memory.updated` 数、每个提交号对应的任务、点击和错误），单连接模式另有 `outbox_verdict`。`--resend-text` 在重连时把第一条文字以原 `submission_id` 随首个请求再发一次，用来看服务端是否按提交号去重。`--no-outage` 不断线，只看首次连接：从 `input.accepted` 起 60 秒内没有任何 computer 命令记为卡住，之后继续录到回执后 120 秒，方块点完或到时结束，最后打印 `first_connection_result`（回执、首条命令、完成时间和是否卡住），点完才通过。它前一行的 `first_connection_memory_updated` 统计从会话记录里数出的出站 `memory.updated`（committed、rejected 各几条、最后一条的 revision）和入站 `error` 事件；首个请求带 history 的运行里，没有发出 `memory.updated`、出现 rejected 或收到任何 `error` 都记为不通过，真实重连的总结论里也有同样的第 6 项。`memory.updated` 的 outcome、revision 和 reason 不含任务内容，不开 `SKYDIVE_TRACE_MEMORY` 也会留在记录里。`SKYDIVE_TRACE_MEMORY=1` 让会话记录保留 `memory.*` 事件内容和请求里的 `history`、`state_snapshot`、`input`（含任务原文，只在测试时用），探针据此打印每次任务更新里的任务号、状态和提交号。每次运行提交一条真实任务。

`--canvas-list-pattern` 要求收到真实的创建、列表两条指令，并在回执中逐个核对打开的画布 ID。`--canvas-pattern` 还要求收到带目标 ID 的绘图指令且该画布确有笔迹。`--without-ink` 仅供画布、列表、标签和高清检查对照使用。

## 更新后的传输测量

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

Windows x64 的 `--rtc-loopback` 在 2.15 秒内完成启动、H.264 双目标解码和四条回执校验，没有驱动真实鼠标。远程桌面断开时没有可供 DXGI 采集的活动输出。

第二台 Windows x64 机器在交互式 Console 会话中也通过了回环。GDI 测试 100 次，采集 P50/P95 为 47.22/58.60 ms，PNG 编码为 581.17/658.27 ms，合计为 629.02/713.59 ms。此测试不包含网络和推理。DXGI 在静态桌面与临时动画测试中都只获得首帧，其中一次采集 45.42 ms，含回读 29.21 ms。没有连续帧样本，无法计算呈现间隔。WebRTC 回环的合成画面不经过 GDI 或 DXGI，不能代表真实桌面到模型的控制延迟。

## 轨迹录制与回放对比

以下是可选的基准对比，需要自备 `tests/replay/fixtures/official-pattern-1/` 参考录制。公开源码不附带该录制；[本机合成测试](#先试两张合成图)会自动使用合成事件，仍然验证收到的 H.264 帧时间戳和命令回执。

设置 `SKYDIVE_TRACE=<目录>` 后，Mac 客户端会写出 `events.jsonl` 和 `video.h264`。`events.jsonl` 记录双向控制事件、请求里的 `session` 对象和每个编码帧的元数据（采集 NTP、字节数、是否关键帧、编码耗时、在码流中的偏移），`video.h264` 是实际发出的 Annex B 码流。`SKYDIVE_TRACE_VIDEO=0` 时不存码流。轨迹可能包含输入内容和屏幕上的私人信息，请只用合成画面复现问题，不要上传真实会话。

[`tests/replay/gateway.mjs`](tests/replay/gateway.mjs) 是本机 `/realtime/sd` 回放网关：它按录制里的时间间隔，把官方服务端发出的事件原样重放给任意客户端。每个事件跟在它在录制中的触发事件之后（任务文字或上一批回执），间隔相同。命令引用的帧会换成这个客户端自己的帧，帧龄尽量和官方一致。网关用同样的格式记录客户端的行为。Mac 与 Windows 都通过 `SKYDIVE_SIGNAL` 连接网关，凭据只会发给官方端点。

```sh
app=dist/OpenSkydive.app/Contents/MacOS/OpenSkydive
npm ci --prefix tests/replay --ignore-scripts
node tests/replay/gateway.mjs --trace tests/replay/fixtures/official-pattern-1 --out traces/replay-mac-1 --once &
SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd "$app" --realtime-probe --test-pattern
node tests/replay/compare.mjs --out traces/compare.html "官方=tests/replay/fixtures/official-pattern-1" "Mac 回放=traces/replay-mac-1"
```

在 Windows 上，按[合成图示例](#先试两张合成图)构建后，从仓库根目录运行 `powershell -ExecutionPolicy Bypass -File tests\replay\run-windows.ps1 -Exe .\dist\win-x64\OpenSkydive.exe`。脚本会启动网关、运行 `--realtime --pattern`，并把结果写到 `traces\replay-win-1`。新版 Windows 码流携带 STIME，旧版缺少该字段时网关用帧到达时间估计采集时间。`tests/replay/compare.mjs` 生成单文件 HTML，含指标表、时间线，以及用 WebCodecs 解码 H.264 的同步播放器（需要 Chrome 或 Edge）。
