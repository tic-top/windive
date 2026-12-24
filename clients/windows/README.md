# OpenSkydive Windows

## 启动和任务编辑

引导页可选 Ctrl+Space、Ctrl+Shift+Space 或 Ctrl+Alt+Space。沿用现有默认 Ctrl+Alt+Space。若新组合注册失败，原快捷键继续生效。停止键 Ctrl+Shift+. 不可用时可从通知区菜单停止。任务框支持 Shift+Enter 换行、Enter 发送及 Ctrl+Enter 发送后在任务完成时重新打开输入框。

## 安装与更新

统一 RTC 预览版用便携 ZIP，不覆盖稳定安装。请在 Windows 的「设置 → 系统 → 系统信息」确认系统类型：Intel 和 AMD 的 x64 系统用 `Windive-RTC-win-x64.zip`，骁龙等 ARM64 系统优先用 `Windive-RTC-win-arm64.zip`（若该版本提供）。解压到空目录，运行 `OpenSkydive.exe`，不要在不同架构或版本的包之间混用 DLL 或程序。

要使用自动更新，请从 [Windive Releases](https://github.com/tic-top/windive/releases) 选择提供 `Windive-win-Setup.exe` 的稳定版。安装版不需要另装 .NET。便携 ZIP 和未安装的本地构建没有后台检查，通知区的 **Download Updates…** 打开发行页。迁移时先退出旧版，再安装并使用新的快捷方式。

安装版在启动时及之后约每 6 小时检查更新，也可以右键通知区图标选择 **Check for Updates…**。如果正在运行会话，先结束会话。客户端校验更新清单签名及完整包的 SHA-256，下载完成后选择 **Restart and Update** 重新启动；不会因为发现新版而自动中断任务。更新只从 Windive 的最新稳定 Release 获取，仓库未公开或未提供签名清单时无法自动更新。

从仓库根目录运行 `dotnet run --project tests/WindowsUpdates` 验证签名、版本选择与缓存校验。测试使用合成清单和本地临时目录，不安装软件，也不访问发行服务。

## 日常增量构建

从 VS 2022 x64 Native Tools 命令提示符进入 `clients/windows`，安装下文的构建工具和 Node.js 后，可重复运行同一条命令。

| 命令 | 输出 |
|---|---|
| `.\BuildNative.cmd --dev --desktop` | `bin\dev-desktop-x64\OpenSkydive.exe` |
| `.\BuildNative.cmd --dev` | `bin\dev-console-x64\OpenSkydive.exe` |

Windows ARM64 统一实验版：安装 VS 2022 MSVC ARM64 工具、Windows SDK 和 `clang-cl`，执行 `rustup target add aarch64-pc-windows-msvc`。在 x64 主机的 **x64_arm64 Cross Tools** 命令行（`vcvarsamd64_arm64.bat`）确认 `VSCMD_ARG_TGT_ARCH=arm64`，从仓库根目录运行 `node clients/tailrtc/desktop.mjs`。该命令用 VS 目标架构而不是 Node 进程架构选择 .NET 自包含运行时、Rust 目标和视频组件，并检查五个原生文件的 PE 架构。运行 `dist\unified\win-arm64\OpenSkydive.exe`。x64 使用独立输出和缓存，正式安装包仍只构建 x64。

首次构建并行编译 .NET 主程序、C++ 视频组件、Rust 核心和 [RTC 进程](../tailrtc/README.md)。随后按源码内容、构建配置和输出文件检查变化。只改 C# 时复用原生组件，项目依赖和还原结果未变时跳过 NuGet 还原。只改原生代码时复用主程序。无改动时直接显示 `Up to date`。若发现旧版依赖，请清理对应的 `bin\dev-*` 输出后重建。

`--dev` 仅为 Rust 构建动态库，使用 16 个代码生成单元、增量编译并关闭链接时优化（LTO）。分发和正式性能测试请用下文的全新输出目录，保留完整 Release 优化。两者的 Rust 和 C++ 缓存分开存放。

NMAKE 分别缓存视频程序和探针的 C++ 主体，各编译一次，再链接 AMD 和 NVIDIA 版本。切换工具链或需要全量排查时，可在退出程序后清理 `obj`、对应的 `bin\dev-*-x64` 和 `..\..\core\target\win-dev` 目录。

## 桌面浮条

在 VS 2022 x64 Native Tools 命令提示符中进入 `clients/windows` 目录，运行 `.\BuildNative.cmd bin\desktop-x64 --desktop` 构建无控制台窗口的桌面版。诊断脚本仍使用下文默认的控制台构建，两者输出到不同目录。

- 打开桌面版 `OpenSkydive.exe`，或按 Ctrl+Alt+Space 唤出顶部浮条。输入任务按 Enter 发送。左侧省略号打开菜单。多显示器时可在共享前选屏。
- 拖动空输入框、浮条空白处、状态提示或收起条左端的圆点可移动窗口。展开和收起共用拖动位置，退出应用后恢复默认位置。工作或语音期间点左上角 × 收起，空闲时点 × 隐藏窗口并保留输入草稿。点击收起条的小图标展开编辑器；工作期间点通知区图标则停止并隐藏。
- 报错时点击提示右侧的复制图标，可复制完整错误（包括被省略的文字），再按 Ctrl+V 粘贴。粘贴给他人前请确认内容适合分享。
- 语音监听期间断线会自动重连，规则在 `core/src/application/reconnect.rs`。延迟监测的 `stop` 行记录服务错误码和类型（`serverCode`、`serverType`），只保留形如 `rate_limit_exceeded`、`http_403` 的原值，其他值记为 `other`，缺失值为 `null`，不记录错误正文。
- 发送后状态条不抢焦点，点击文字展开。文字任务中点 Stop 结束会话，语音监听中点 Stop 暂停，点 ▶ 恢复。物理接管不需要手动恢复。模型指针在状态条覆盖区域操作时，状态条暂时隐藏。无法应用窗口采集策略时回退到最小化。通知区菜单 Quit 退出。
- 浮条默认位于顶部中央。Windows 展开时为共享提示和选屏保留空间，收起态参照 Swift 的 `compactControls`。正常启动不显示测速窗。

## 实时延迟监测（本机可选）

右键浮条勾选 **Latency monitor (next session)**，下一次建立连接时生效，退出应用后恢复默认关闭。也可以用 `OpenSkydive.exe --latency-metrics` 启动。诊断小窗每秒刷新一次，关闭小窗后本次会话继续记录。无法把小窗排除在屏幕采集之外时只写日志。监测不改变服务器参数。

测速时每次连接单独写入 `%LOCALAPPDATA%\OpenSkydive\Latency\<UTC时间>-<随机值>.jsonl`。每行含事件类型、相对时间（ms）、累计丢弃的日志条数和测量值。不开测速时，只有视频助手异常退出或管道超时导致会话停止，才在同一目录写一份精简记录（`start.data.failureOnly=true`），不会启动测速或弹出小窗。日志仅保存在本机。写入开始和结束时后台清理已关闭的日志，按最后写入时间保留最近 7 天、合计最多 100 MiB，优先保留新日志。正在写入、无法访问或无法识别的文件跳过，不计入上限；未再次写入时不定时清理。

排查视频故障可查看 `kind=stop` 的 `data.video`：`site` 是失败位置，`hresult` 是原生错误码，`exitCode` 是助手退出码，`frames` 是已交付帧数。`values` 按可用性记录源码行号、GPU 的 PCI 厂商和型号代码（不是设备序列号）、刷新率、采集尺寸、编码器类别和错误参数。`site=clockLead` 时对比 `leadUs` 与 `limitUs`。其他错误中的 `leadUs` 只记录首次超过 20 ms 的偏移，不是退出原因；例如 `frameSize` 应对比 `expectedWidth/Height` 与 `actualWidth/Height`。只有退出码而没有具体位置时为 `helperExit`。不写异常原文、设备名称、聊天内容、事件 ID、画面、音频或凭据。不要上传 `SKYDIVE_TRACE` 的 `events.jsonl`，它是独立的完整控制事件记录，可能包含输入内容。

| 指标 | 含义 |
|---|---|
| RTT / Jitter / Loss | 视频 RTCP 接收报告。等待首份报告时为 waiting，超过 10 秒没有新序号为 stale。未取得有效统计时留空。 |
| PLI/FIR | 会话内请求视频关键帧的反馈次数。持续增加时结合丢包与解码情况排查。 |
| Encode / Cap→queue | 从 Media Foundation 提交到编码输出，以及采集到本机视频入队的区间均值。后者包含编码。 |
| Cap→pipe / Pipe write | 采集至开始写入 RTC 管道、写入管道本身的区间均值。写入完成不能说明接收端已经显示。 |
| Text ACK / Next act | 最后一次发文字到匹配的输入确认、到下一批 ready 动作。命令没有提示词 ID，连续发消息时无法判断具体对应哪条。包含网络与服务端时间，不能分离纯推理耗时。 |
| Frame age | 命令批到达客户端时首个 ready 动作引用的画面已经过去多久。 |
| Queue / Execute / Wait | 最近成功动作进入客户端队列到开始执行、执行本身、执行后到回执前的耗时。排队可能包含人工确认，最后一项可能包含等待新帧。 |

日志的 `sample` 和 `end` 记录视频区间均值和最近的事件值。分析分位数时用独立的 `accepted`、`ready` 和 `action` 记录，不能重复统计每秒显示的旧值。`—` 或 JSON null 表示尚无有效数据。下文的 `NativeSession` 回环只测本机，不测量外网或模型。

### 如何判断会话为什么结束

从 `start.data.version = 2` 起，按 `elapsedMs` 查看同一个连接中的事件。

- `ready` 的 `frameAgeMs` 是收到这批命令时的值。`sample` 的 `sinceReadyMs` 和小窗的 Last ready batch 表示距上一次收到命令批的时间。暂停时，上一批的画面年龄不能当作实时延迟。
- `sameCaptureBatches` 统计连续几批命令的首个 ready 动作携带相同的采集时间戳。无效或缺失时中断计数，日志不写原始时间戳。连续引用同一时刻不代表客户端停止发帧。
- `action` 的 `data.action` 只标注共享核心的动作类别。最后一个动作本身不能证明关闭原因。
- `stop` 记录首次进入客户端关闭流程的来源。`TaskFinished` 表示核心在任务结束时要求断开，`SessionClosed` 表示收到关闭事件。`reason` 只保留 `client_closed`、`expired`、`protocol_error`、`server_closed`，其他字符串归为 `unknown`。异常只记类型。来源标签用于本机诊断，不参与重连或超时决策。
- `cleanupMs` 是从 `stop` 到监测器开始释放资源的时间。`end` 是最后一次采样，不代表任务成功或进程退出。精简记录不采样，没有 `end`。旧版日志、进程突然退出或日志丢失时可能缺少关闭记录。

### 焦点、恢复和接管的证据范围

- Windows 对恢复后的第一帧沿用关键帧、单调时间戳、动作刷新与高清检查限制。聚焦对象参照 [Composer.swift](../macos/UI/Composer.swift#L174) 的文本编辑器绑定。窗口激活不代表编辑器获得焦点。
- 指针交还与输入仲裁 区分用户与模型位置、指针输入与点击。Windows 在模型持有指针时核对预期位置，没有模型指针时核对相邻的系统位置。位移检查不能识别设备来源或没有位移的触控手势。物理接管由 core 中的统一效果中断当前批次、释放模型输入并清除旧指针目标；视频不中断。Windows 特有的原始输入/HID 映射仍由原生层提供。
- 监测日志新增 `gate`（语音暂停、输入框焦点）、`pointerInterruption`（指针中断）和 `framesSkipped`（采样间隔内未提交的普通帧按原因计数），都不记录坐标或输入内容。

## 原生实时版

Windows 通过 WGC、D3D11 和 Media Foundation 采集并编码，WebRTC 只由 `windive-rtc.exe` 建连，不支持切回旧后端。主进程通过匿名管道接收 Annex B H.264 和 QPC 时间戳，给 RTC 进程发送带时间戳的原始二进制帧和 PCM，接收 Opus。macOS 和 Windows 共用 Rust core（`core/`）的帧节拍、批号及动作时效校验、STIME 和 SVIEW 编码。麦克风默认关闭。

在 VS 2022 x64 Native Tools 命令提示符中进入 `clients/windows`，使用 .NET 8 SDK、Windows SDK 和 C++/WinRT 构建。选择新的输出目录。

```cmd
call .\BuildNative.cmd bin\native-x64
cd bin\native-x64
OpenSkydive.exe --windows-probe
OpenSkydive.exe --input-probe
OpenSkydive.exe --ink-benchmark
cd ..\..\..\..
dotnet run --project tests/NativeSession -- --rtc-loopback clients/windows/bin/native-x64 --stats --steady
dotnet run --project tests/NativeSession -- --rtc-loopback clients/windows/bin/native-x64
```

- `--stats` 通过两个本机 WebRTC 对端收发 1600×1000 合成动态图。预热 2 秒后计 8 秒，`--steady` 改为预热 10 秒后计 20 秒。`receiveFps` 统计重组的 H.264 帧，不含解码。`payloadKbps` 不含网络协议开销。
- 无 `--stats` 的回环通过 FFmpeg 解码绿蓝目标，从收到的视频提取 STIME，回送对应帧的命令，验证四条动作回执。设置 `SKYDIVE_FFMPEG` 为可信 `ffmpeg.exe` 的绝对路径，或将它放在 PATH。正常实时会话不启动 FFmpeg。
- `--windows-probe` 使用本进程窗口验证排除标志、预览、透明标注和画布关闭重开，并按 [`controls/composer.json`](../../core/tests/fixtures/controls/README.md) 对浮条的真实控件回放悬停、按下、移出、松开和输入。它还在临时目录用虚构任务读写加密任务库，走真实的 DPAPI 和 `winsqlite3`，结束后删除目录，不打开用户的任务库。`--input-probe` 使用模拟输入。这两项均不调用真实屏幕捕获或麦克风。`--ink-benchmark` 在窗口测试的桌面锁内打印 1024 条标记时整屏重画和缓存图层加窗口更新的每帧耗时，除笔迹在计时中途放完会报错外不做判定，CI 不运行；长笔迹每帧中位数不超过 200 ms 的检查仍在 `--windows-probe` 里。
- `--ui-snapshots <目录> [--dpi-unaware]` 用假数据把本进程自己的窗口（各步引导、控制窗各状态、右键菜单、设置、确认面板）画到 PNG：窗口放在屏幕外，用 `PrintWindow` 只打印自己的 HWND，不读桌面、不联网、不开麦克风、不注册热键、不写设置。`--dpi-unaware` 按 96 DPI 排版，相当于 100% 缩放。macOS 的 `--ui-snapshots <目录>` 输出同名文件，对照图在 `docs/ui-snapshots/`。
- 和 Mac 一样，默认信令地址是 `https://chatgpt.com/realtime/sd`。两端首次引导都检查 ChatGPT 账号，选择 **Open desktop app** 登录后点 **Check again**。开始会话时再次调用内置助手 `codex app-server`，不读凭据文件。发往官方端点的 offer 和 User-Agent 使用 Mac 平台标识。
- Windows 查找当前用户安装的 Codex 或 ChatGPT 桌面应用，仅接受包族匹配、Store 签名且状态正常的 MSIX 包。助手应在包内 `app\resources\codex.exe` 或 `app\resources\codex-cli\bin\codex.exe`。`CODEX_CLI_PATH` 只能指定其中一个可信候选的完整路径。系统 PATH、独立 CLI、npm 启动脚本及旧的 `SKYDIVE_CODEX` 不参与查找。`OpenSkydive.exe --login-helper-probe` 只检查定位，不启动助手或读取登录信息。
- 也可以在启动时将 `SKYDIVE_SIGNAL` 设为可信 SD 服务的完整 HTTPS 地址或回环 HTTP 地址，此时不发送 ChatGPT 凭据，offer 用 Windows 平台标识。服务需接受 Windows 的 WebRTC offer，支持 H.264、Opus 和有序数据通道 0，返回匹配的 `session.created`。真实控制要求连续 `batch_seq` 及命中已发送帧的 `input_video_capture_ntp_ms`。
- `--realtime --pattern` 只发送合成图。若使用上面的构建路径，在仓库根目录运行 `npm ci --prefix tests/replay --ignore-scripts` 后执行 `node tools/sd-probe.mjs clients/windows/bin/native-x64/OpenSkydive.exe`，可在本机自动启动回放网关并检查双目标命中及回执，不需要官方授权。
- 不带参数启动或 `--realtime` 时，首次先显示引导窗，然后打开控制窗，任务框为空。`--realtime --execute "任务"` 会预填任务。`--realtime --voice` 直接开始只用语音的会话。流程和文案与 macOS 浮条相同，见 macOS baseline：选择显示器，点 Send 开始文字任务，点 Speak to Skydive 开始语音会话；任务、画布和检查点在右键菜单中，采集选项、推理强度、快捷键、自定义指令、默认保存文件夹和 ChatGPT 登录在设置中，保存于 `%LOCALAPPDATA%\OpenSkydive\preferences.json`。通知区菜单的 Quit 退出，Ctrl+Alt+Space 重新打开。按 Ctrl+Shift+. 或 1 秒内按两次 Esc 停止并隐藏窗口。
- 单独 `dotnet publish` 只构建主程序。实时模式还需要同目录的 `SkydiveCore.dll`、`NativeVideo.exe` 和 `windive-rtc.exe`，详见 [原生视频源](NativeVideo.md)。它实测后选用编码器，所有显卡的硬件编码器都不可用时才用 Windows 软件编码，不要求独立显卡。
- SIPSorcery 只作为测试项目里的本机回环应答端，不随产品分发。回环命令使用指定构建目录中的两个辅助程序，不会采集桌面、录音或调用模型。运行不带 `--rtc-loopback` 的 `NativeSession` 和 `NativePeer` 测试前，先从仓库根目录执行 `node clients/tailrtc/build.mjs` 构建宿主平台的测试助手。

### 动作时序

`client_action_freshness=true`。同一帧可关联多个动作。真实控制拒绝帧归属不明、时间倒退、未来或已失效的动作。`computer.inspect` 只在确认已提交的高清帧后才使用高清坐标，三秒未匹配即超时。恢复普通画面需要新的 IDR。命令支持增量预览、撤回、安全检查及限定目标和期限的单次确认。

成功回执的 `timestamp` 记录动作完成时的单调秒数。`computer.wait` 使用同一时钟，最多提前 5 秒。`computer.sleep` 接收非负毫秒数，上限 5000，执行时向上取整到毫秒。

Windows 将有设备句柄的 `WM_INPUT` 键鼠按放、滚轮、移动和设备移除事件交给 Rust，过滤没有设备句柄的模型 `SendInput`。精确式触控板的滚动和轻点到达应用时没有设备句柄，因此使用其 HID 报告（`Input/RawInput.cs`），保留同一消息中每份报告的按放变化。静止手指和手掌不算输入。客户端还核对系统指针与预期位置，补充检测未收到原始鼠标事件的位移。

Rust 决定 `computer.input.nack` 的范围（`pointer/keyboard/all`）和接管效果。与正在执行的命令冲突的活动会取消当前命令、跳过旧队列、释放模型按键并清除旧指针及检查目标；不冲突的活动只跳过冲突的命令，例如移动鼠标不打断打字和按住的键。视频继续提交。用户仍按住键或按钮时，即使有新画面也不允许普通模型动作。所有按键和按钮松开后，还需满足静默期和画面时效条件。输入框聚焦期间暂停画面、麦克风提交和命令执行，仍跟踪设备按放。失焦、隐藏或最小化只解除焦点限制，不解除语音 Stop。

模型指针单独绘制。控制窗、用户指针、动作预览和透明标注层请求系统排除采集；设置中开启 “Include OpenSkydive windows in realtime video” 后，除指针窗外的这些窗口进入画面。独立画布留在共享画面中，可在任务结束后重开。

### 光标和多屏

与 macOS 相同，放置规则都来自 core（`core/src/display/`）。默认采集系统光标（WGC `IsCursorCaptureEnabled`），模型指针窗留在画面中，对应 Mac `includeUI=false`、`compositeCursor=false`。在设置中勾选 “Draw the system pointer into realtime video” 后关闭采集光标、排除模型指针窗，helper 按 `GetCursorPos` 在活动区合成一个系统箭头（`OCR_NORMAL`，按显示器 DPI 取尺寸和热点），位置由 `skydive_cursor_rect` 计算。

指针与 macOS 相同：`computer.move` 沿 core 的运动路径移动系统指针（应用能收到 hover），从第一次指针动作起系统指针归模型，用户位置显示为用户箭头；最后一次移动、点击、拖动、滚动或释放 350 ms 后（拖动中不算）交还：指针仍在目标屏内就回到用户原位，不管用户是否已经推动鼠标；已离开目标屏，或归还途中用户又移动了鼠标，就留在用户移到的地方（`RealtimePointer.ReturnWhenIdle`，对应 Mac `returnWhenIdle`）。Windows 普通模型移动用 `SendInput` 产生 hover，不在 UI 线程同步轮询光标；物理输入和未达位置都交由 core takeover 仲裁。系统指针交还和点击前定位沿 `handover` 使用 `SetCursorPos`，对应 Mac 的 `CGWarpMouseCursorPosition`。Mac 在模型控制期间隐藏系统指针，Windows 不能隐藏别的进程的光标，所以屏幕上系统光标仍在模型箭头下方；视频里默认模式在这段时间关闭 WGC 光标采集（helper 命令 `H`/`S`），画面只有模型箭头，与 Mac 一致。合成模式照常画箭头，也与 Mac 一致。SendInput 产生的移动没有设备句柄，不算用户输入（`Realtime.PhysicalInput`）。

两块以上显示器时可在设置中勾选 “Share all displays with Skydive for this app run”。显示器按左、上、设备名排序，活动屏另加 112 像素缩略栏，竖屏用底栏，其余用右栏。helper 为每块屏各开一个 WGC 会话，约每秒刷新一次缩略图，GPU 上用 VideoProcessor 缩放、D2D 绘边框，再转 NV12 编码。只有鼠标所在屏描红框，还没有画面的缩略图填灰色。每帧附带 helper 按当时指针位置算出的 SVIEW，单屏不发 SVIEW。模型移到缩略图上只预看，左键点击后切到该屏，等新屏首帧送出后才回执。高清帧同样带栏，栏宽按比例放大，坐标经 `skydive_display_remap` 映射回普通帧。布局、命中、路由和 SVIEW 载荷都调用与 Mac 相同的 C ABI。

`NativeVideo.exe --compose-probe <目录>` 不需要第二块屏。它在主屏旁虚构横屏和竖屏显示器，用纯色纹理检查红框、缩略图、活动区、栏底、箭头和编码，再用 WGC 仅采集探针自己创建的测试卡窗口，检查绿色目标。每组写出画布 `.bmp` 与编码后的 `.h264`，标准输出逐组打印 `PASS/FAIL`、布局、SVIEW 和缩略图矩形。

最后一组必须有可绘制的交互桌面。`windowProbe=disconnected` 或 `locked` 表示未完成窗口验证，须重连并解锁远程桌面，保持窗口可见再运行；前三组成功不代表 WGC 通过。探针先画测试卡，再开始采集。若 1 秒内未看到绿色目标，重建一次帧池和会话，总等待仍为 3 秒。`noFrame`、`stale`、`wrongColor` 分别表示未取得帧、只收到旧帧、取得新帧但未看到预期色块，`wrongColor` 附 `pixel=` 为最后一帧取样点的 RGB。所有未通过情况均返回非零，不用离屏图替代窗口帧。测试卡窗口用自有窗口类在 `WM_PAINT` 里以 GDI 绘制，每帧重绘，不用 Direct2D：无显卡的 Hyper-V 虚拟机经 RDP 使用时（只有 Basic Render Driver 和 Remote Display Adapter），硬件和软件 Direct2D 窗口渲染目标画的内容都会间歇性不进窗口，WGC 和 `PrintWindow` 都只取到 STATIC 底色 `f0f0f0`，即 2026-12-24 多轮 `wrongColor` 的原因。

2026-12-16 测试机 接了第二块屏，两块屏都是 144 dpi（150%）、横屏：`\\.\DISPLAY1` 2560×1600 接 AMD 610M，`\\.\DISPLAY6` 3840×2160 接 RTX 4070 Laptop，测过两种排列（DISPLAY1 主屏在左，以及 DISPLAY6 主屏、DISPLAY1 在 (-2560,550)）。合成探针 `--compose-probe` 在两块 GPU 上均通过：横屏 1056×590（活动区 944×590，右栏，缩略图 `(950,28,100,56)`、`(950,137,100,63)`），竖屏 532×1056（活动区 532×944，底栏），鼠标在活动屏时 SVIEW 为 `02 02 00 00 05 00 00 00 03 20`，在虚构左屏时为 `02 01 ff ff f9 ac 00 00 00 50`。实时两屏测试先用不透明的全屏测试卡盖住两块屏，管道读写，每块屏轮流作活动屏（两种顺序），指针在两屏间移动（SetCursorPos），两块 GPU、system 和 composite 两种光标模式都测了。DISPLAY1 活动时解码帧为 1056×590，缩略图 `(950,25,100,63)`、`(950,140,100,56)`；DISPLAY6 活动时为 1184×604（点 2560×1440 → 1072×604），缩略图 `(1078,25,100,63)`、`(1078,140,100,56)`。两者都与 C# `VideoSize`/`DisplayLayout` 和 core `skydive_display_layout` 一致。第二种排列下 8 组共 598 帧，SVIEW 零错误，例如 DISPLAY1 活动、指针在 DISPLAY6 (1920,1080) 时为 `01 02 00 00 07 80 00 00 04 38`。红框跟着指针所在的屏走，箭头只在指针位于活动屏时出现在活动区（composite 模式为 helper 画的箭头）。另一屏测试卡变色后，最慢 1.054 秒进入缩略图。用真实的 `RealtimeInspection` 和 GPU helper 做带缩略栏的 inspect，两块屏都成功：DISPLAY1 解码 IDR 1490×832（活动区 1332×832，栏 158），DISPLAY6 为 2010×1024（活动区 1820×1024，栏 190），等于 `DetailLayout`；栏内点经 `Remap` 落回普通帧的同一缩略图。仿照 `SwitchDisplay` 停掉旧屏、启动新屏，到新屏第一帧分别用了 788 ms 和 775 ms，首帧就是新布局，在 10 秒等待之内。实测还发现 WGC 时间戳系统性超前（见 [NativeVideo.md](NativeVideo.md)），`captureCounter` 会把它截到取帧时刻。仍未验证的有三项：OEM 箭头热点为 `(0,0)`，非零热点的缩放没测；完整客户端由模型驱动切屏、inspect 没经回放网关跑（测试机 的 `replay/node_modules` 缺 `werift`）；没有物理竖屏。

官方端点上历史归属于登录账号（令牌里的 `chatgpt_account_id`，与 macOS 相同），开始会话读到登录后才打开历史，因此无需设置即可续接检查点并保留最近的提示；换了账号时，上一账号的最近提示会被清除，续接也会失败。其他网关需要跨连接恢复时，在启动前将 `SKYDIVE_ACCOUNT_ID` 设为网关所用账号的稳定非敏感标识。它仅用于本地隔离，不提供登录能力。缺少账号标识时不保留可恢复的检查点。官方端点上若设置了它，它必须等于登录账号，否则开始会话时报错，历史和检查点不会发往另一个账号。历史只保存在当前进程内，选择继续并重新确认共享后，才向同一网关提交检查点。仅当会话回显匹配时响应历史分页，附件请求返回 `unavailable`。清除历史会撤销检查点。

### 手动检查（本人在场）

合成测试不碰真实指针和桌面，下面几项要本人在 测试机 上看一次。网关按 `tests/replay/hand-check.mjs` 的脚本发命令（不是录制轨迹），测试页由网关在 `http://127.0.0.1:8790/` 提供；坐标按页面报告的位置和客户端帧的尺寸（SPS）换算。

```powershell
# 仓库根目录；主程序按上文 BuildNative.cmd bin\native-x64 构建（或 -Exe 指定）
powershell -ExecutionPolicy Bypass -File tests\replay\hand-check.ps1
```

脚本打开全屏 Edge 测试页，再启动 `OpenSkydive.exe --realtime --execute "hand check"`。首次运行先出现引导窗（welcome、shortcut、microphone、ready），按顺序点完 Continue、Continue without voice、Open Skydive。先把控制窗拖进页面中间的虚线框（窗口盖住的方块收不到悬停：第 2 次实测 B1、B2 就在控制窗下面），再选 Edge 所在的显示器。“Share all displays” 在右键菜单的 Settings… 里，默认关闭，保持关闭。点 Send，然后松开鼠标，手离开触控板（触控板的双指滚动会混进滚动距离，触碰也可能挡掉交还）。约 3 秒后模型依次移到 B1–B4（每次停 250 ms），移到滚动点 `scroll dy=-120`，停 1.5 秒，移到“终点”，再停 1.5 秒；4 秒后每秒走一格 T1–T8，走到 T3 时两指在触控板上轻轻滚一下（检查触控板接管；没有触控板就动一下鼠标）。页面顶部实时给出结论，右侧是毫秒日志；第一条模型命令之前的指针事件（去点 Share、Send）不计。页面的记录在 `page.jsonl`，网关的命令时间在 `status.json`，`node tests\replay\hand-check.mjs --judge traces\hand-check-win` 用同一个 `judge()` 重算结论；`node tests/replay/hand-check.mjs --self-test` 在 `tests/replay/fixtures/hand-check-*` 的实测记录上检查它。网关结束后脚本关掉 OpenSkydive（关闭窗口只会隐藏到通知区），打印客户端诊断摘要，Edge 打开 `traces\hand-check-win.html`，播放发给模型的视频。

客户端诊断：脚本给 OpenSkydive 设 `SKYDIVE_TRACE=traces\hand-check-win\client`，客户端写 `events.jsonl`（与 Mac 同格式，Windows 不存视频），只留在本机。`note` 记录：`wheel`（每次发出的滚轮：轴、点数、每格行数、delta、进位前后），`handback`（每次空闲交还：moved 或 skipped 及原因、距上次指针动作的毫秒、当时指针位置与预期位置、用户位置），`input`（物理输入设备、活动类型及 core takeover 结果；没有设备句柄的注入输入只记按键和滚轮），`pointer_moved`（系统指针离开模型放下的位置）。`node tests\replay\hand-check.mjs --summary traces\hand-check-win` 打印摘要。

| 看什么 | 通过 |
|---|---|
| 悬停 | B1–B4、终点、T 行随模型箭头依次变黄，B 行之间系统指针不跳回；页面“悬停”为 ✓：模型去过的每个方块按命令顺序都进入过（途经别的方块不算错，T 步之间约 350 ms 的交还是 Mac 行为，不算跳回）。没进入的方块若当时指针不在页面上，结论会说被窗口挡住 |
| 用户箭头 | 模型控制期间，你放下指针的地方显示用户箭头 |
| 交还 | 滚动后、终点后约 350 ms，系统指针回到你放下的位置；“交还”两个数都在 300–700 ms；诊断摘要里两条 `handback moved` |
| 接管 | T 行走动时两指滚触控板（或动鼠标），当前动作批被中断、旧指针目标失效，视频继续；“接管”为 ✓：NACK 之后第 2 批其余命令为 `skipped:user_input`，之后不再进入 T，结论注明“由滚动接管”；诊断摘要里有 `input touchpad report → takeover` |
| 滚动 | “滚动”只算模型那次滚动的时间窗内的 wheel 事件：1 个、110–130 px，与 Mac 相同；窗口外的滚轮（触控板）单独列出 |
| 视频 | `hand-check-win.html` 里模型控制期间只有模型箭头，没有系统光标；交还后系统光标回来 |

Mac 对照：`bash tests/replay/hand-check.sh`（Safari 按 Ctrl-Cmd-F 全屏；首次运行先走完引导；在 OpenSkydive 输入框随便输入任务，点 Send；客户端诊断在 `traces/hand-check-mac/client`）。Mac 交还用 `CGWarpMouseCursorPosition`，不产生鼠标事件，页面“交还”可能为“未见”，以肉眼为准。`-DryRun`（Mac 上 `--dry-run`）只打印命令，不连接客户端。

### 对齐验证

从仓库根目录使用 .NET 8 运行 `dotnet run --project tests/项目名`。项目包括 `NativeCommands`、`NativePeer`、`NativeSession`、`WindowsPointer`、`WindowsCanvas`、`WindowsHistory`、`WindowsSession`、`WindowsInspection`。`NativeSession` 需要 `SKYDIVE_FFMPEG` 绝对路径。依赖共享核心的测试需在 VS x64 Native Tools 环境或装有 C 编译器的 macOS / Linux 上运行。高清硬编测试见 [Inspect 验证](../../tests/WindowsInspection/README.md)。

2026-12-16，测试机 的 Windows x64 合成测试通过 GPU 普通帧、单帧高清 IDR 与恢复 IDR 切换。最终主程序 `OpenSkydive.dll` 的 SHA-256 为 `d4c03c7fb8b57877fb2a3c5e8b7af7829d4b2deecb02389b076ced9aeb4f690e`。窗口、模拟输入、两次带 STIME 的双目标解码与四条有序回执均通过。稳态回环 20.013 秒重组 1,201 帧，约 60.01 FPS。窗口探针核对系统排除标志及画布重开，未检查真实桌面上传像素。真实多屏、持续 WGC、系统键鼠接管、真实麦克风和官方服务仍需单独验证。

### 早期原生回环实测

2026-12-16 在 测试机 Windows x64 上使用原生版和合成画面，三组退出码均为 0。总耗时包含冷启动、建连和预热。主程序 `OpenSkydive.dll` 的 SHA-256 为 `56fe8c5cafe973ea0c1b1181dacf4744bcdf19700eec7a88bdded92e39a5c1bc`。

| 参数 | 验证内容 | 结果 | 总耗时 |
|---|---|---|---|
| `--rtc-loopback` | 640×480，解码绿蓝目标并核对动作 | 两次命中，四条有序回执 | 5.01 秒 |
| `--rtc-loopback --stats` | 1600×1000，约 8 秒统计 | 481 帧，60.12 FPS | 14.92 秒 |
| `--rtc-loopback --stats --steady` | 1600×1000，约 20 秒统计 | 1200 帧，59.997 FPS | 33.88 秒 |

统计模式测量接收端重组帧率，不要求每帧解码。绿蓝测试另行验证解码。两者都没有测量主屏采集、外网、模型推理、真实输入或显示延迟。浏览器基线的测试卡、限速和统计位置均有差别，不能用两组 FPS 的比值直接推算交互提速。

## 独立截图性能探针

在 Windows 10 2004（19041）或更高版本的普通交互式桌面运行。使用 .NET 8 SDK 从本目录构建，复制整个 publish 目录即可运行。实时版的 `BuildNative.cmd` 还需要 Rust（`winget install Rustlang.Rustup`），用于构建 `SkydiveCore.dll`。

```powershell
dotnet publish -c Release -r win-x64 --self-contained true
cd .\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish
.\OpenSkydive.exe --wgc --capture-only
.\OpenSkydive.exe --wgc --fast --capture-only
.\OpenSkydive.exe --capture-only > capture.jsonl
.\OpenSkydive.exe --jpeg --capture-only > jpeg.jsonl
.\OpenSkydive.exe --fast --capture-only > fast.jsonl
.\OpenSkydive.exe --fast --dxgi --capture-only > fast-dxgi.jsonl
.\OpenSkydive.exe --input-probe
.\OpenSkydive.exe --dxgi --capture-only > dxgi.jsonl
```

ARM64、32 位 x86 构建分别将命令和路径中的 `win-x64` 换为 `win-arm64`、`win-x86`。

这些探针不请求模型。截图默认无损 PNG。`--jpeg` 使用质量 90 的全分辨率 JPEG。`--fast` 使用可复用的 DIB 缓冲区，长边最多 1600 像素并编码 JPEG。GDI 用 StretchBlt 直接写入。`--dxgi --fast` 从 D3D11 映射行直接缩放到同一类缓冲区，仍有 GPU 回读。`--dxgi --capture-only` 默认跳过编码，添加 `--jpeg` 或 `--fast` 才包含 JPEG 编码。

## Windows Graphics Capture 持续采集

`--wgc` 仅支持本地 `--capture-only` 测量。该入口不会调用模型、建立 WebRTC、执行桌面操作或保存画面。Windows 可能显示系统采集边框。无法采集时直接报错，不修改系统设置或切换到其他路径。

- `--wgc --capture-only` 在主显示器对应的 D3D11 设备上创建自由线程三帧缓冲池。收到通知后最多取三帧，只保留最新帧。仅检查 GPU 帧及其时间戳，跳过 CPU 回读、JPEG、H.264 和网络。
- `--wgc --fast --capture-only` 额外回读 GPU 纹理，按行跨度缩放到长边最多 1600 的内存位图，编码质量 90 的 JPEG。与 `--fast --capture-only` 的 GDI 路径使用同样的图像尺寸和编码器。
- 加 `--fast --gpu` 时，D3D11 VideoProcessor 先在 GPU 将 BGRA 缩到目标尺寸，再复制到 staging 纹理并 Map。输入先复制到无绑定标志的兼容纹理。两条路径均含一次写入内存位图。
- 加 `--fast --compare` 时，固定第一张源纹理，两条路径交替先后各做 100 次，`full_replay_total` 和 `gpu_replay_total` 只计处理耗时。该模式不能验证更新或推算采集 FPS。
- 加 `--card` 采集带动画卡片的主屏，加 `--window` 只采集自绘大窗口。`card_paints` 只记录重绘次数。加 `--fast` 后，`marker_changes` 记录编码前位图上固定位置红色分量的相邻变化次数。测试时保持标记可见。
- 持续采集最多 100 帧或 6 秒，Esc 停止。至少 11 个递增时间戳才报告 FPS。卡片 JPEG 测试还要求至少 11 个经像素验证的递增绘制编号，且取出的帧均已释放。
- `callbacks` 是收到的通知次数。`n` 是实际消费的不同时间戳帧数，`discarded` 是本轮取到更新帧时主动释放的旧帧数，`repeated` 是时间戳重复或倒退的帧数。帧池内部丢失的帧无法由这两个计数推断。
- `interval` 是消费帧之间的源时间戳差，`fps` 为首末帧时间跨度内的消费速率。`arrival` 是取帧时的 QPC 减源帧 `SystemRelativeTime`，保留负值以识别时间偏差。`full_map_scale` 和 `gpu_scale_map` 包括缩放、回读和位图写入。`jpeg` 和 `gpu_jpeg` 只计编码，`frame_to_jpeg` 和 `gpu_frame_to_jpeg` 从源时间戳计至 JPEG 完成。`startup_ms` 单独记录首次取帧等待。
- WGC 的 `frame_to_jpeg` 包含源画面到取帧的时间，GDI 的 `total` 从主动请求截图开始计时。两者均不包含模型。实时 WebRTC 使用独立的原生 H.264 链路。

### 持续更新诊断

`--capture-only --gdi-card`（可加 `--large`）预热卡片 250 ms，全屏 GDI 缩放取样，最多 12 秒，要求读到 100 个严格递增的有效编号。卡片不写盘，屏幕内容仅在进程内存中处理。`--wgc --capture-only --fast --card` 在释放第一帧后用 GDI 额外取样一次，两个样本有时间差，只比较卡片是否出现，不要求编号相等。可加 `--gpu` 或 `--large`。

`affinity` 为窗口显示亲和性，`cloaked` 为 DWM 隐藏状态，`inside` 检查客户区是否在主屏范围内，`exposed` 是采集前 12 个编号采样点命中本窗口的数量。首帧只输出黑白点数、校验位、标记颜色匹配和整体验证结果。验证要求编号对应已绘制样本、校验位和颜色均匹配。

以 `--wgc --capture-only --fast --gpu` 为基础，分别追加 `--card` 和 `--window`。默认三缓冲、等待事件。`--pool1` 只用一个缓冲区，`--poll` 在事件等待超时 10 ms 时也尝试取帧，两者可以独立组合。

- `target_match` 比较卡片所在 HMONITOR 与主屏对应的 DXGI 输出，不匹配时退出。`acquired` 和 `returned` 分别统计取出和显式释放的帧对象，包括主动丢弃的帧。计数相等不能证明驱动内部资源已回收。`recovered` 是无通知超时后主动取到帧的次数。
- `interval` 使用源时间戳，`receipt_interval` 使用本地实际取帧时刻。`native_age` 直接调用 QueryPerformanceCounter 与 `arrival` 交叉检查，两者共用 QPC 时基。`negative` 统计负帧龄，不做归零或固定偏移补偿。
- 卡片在绘制开始时记录本机 Stopwatch 时间，并在画面写入黑白编号和校验位。只计校验位正确、编号递增、存在对应绘制记录的样本，数量为 `verified`。`paint_to_receipt` 和 `paint_to_jpeg` 从该次绘制开始计至取帧和编码结束，包含绘制及合成等待。它们独立于 WGC 源时间戳，不代表物理屏幕发光时间。只打印聚合计时和计数。

### 测试机 显示与时钟复测

后续遮挡复测修正了早期对全屏结果的解释。卡片 `affinity=0 visible=True cloaked=0 inside=True`，线程与输入桌面、活动 Console、当前虚拟桌面均匹配。但左上、中心、右下三个位置的 12 个采样点均命中其他进程的置顶窗口。没有移动或关闭该窗口。

左上小卡和大卡分别在 12 秒内取得 250 和 240 次 GDI 样本，中心和右下小卡分别取得 266 和 254 次，均验证 0 个编号。WGC 全屏三组（GPU 小卡、大卡，整帧 Map 小卡）各只取到一帧，与紧接的 GDI 取样一样，黑白点 0/12、校验位和颜色不匹配。直接采集窗口首帧 12/12，100 帧均通过验证。两种全屏 API 都没有看到测试图案，当前环境不满足全屏动态对照条件。不能据此判定 WGC 在无遮挡的动态桌面上也会停帧。

Console 会话活动，输入桌面 Default，电源通知 `console_display_state=1`。唯一活动路径为 AMD Radeon 610M 的 DISPLAY1，2560×1600，DWM 刷新和合成均为 164.688 Hz。六组均匹配 adapter 0/output 0 和卡片所在主屏。

`--card` 按默认、`--pool1 --poll`、`--poll`、`--pool1` 顺序分别重绘 296、261、266、261 次。每组均只有一次回调，取出和释放各一帧，校验通过零帧。两个主动轮询组分别超时 379、377 次，均未补取到帧。用同尺寸大卡片复测（独立副本强制绘制大窗，现可用 `--card --large` 复现），重绘 294 次仍只得一帧，校验通过零帧。直接采集该尺寸窗口得到 100 帧。现有数据不支持选错屏、显示器关闭、单纯漏通知或应用未释放帧的解释。无法据此定位驱动或系统内部原因。

窗口诊断，P50/P95，单位 ms。最后一行是大卡片对照中的单窗口复跑。

|窗口组|源帧间隔|实际取帧间隔|两种 QPC 帧龄|绘制至取帧|绘制至 JPEG|
|---|---|---|---|---|---|
|默认|24.29/36.43|24.66/36.19|−1.57/−0.77|15.87/24.32|30.97/40.23|
|`--pool1 --poll`|24.29/30.36|24.17/31.65|−1.38/−0.37|16.23/28.39|29.30/43.96|
|默认复跑|24.29/36.43|24.21/36.99|−1.18/10.45|16.67/33.33|30.92/52.40|

前两组均验证了 100 个递增画面编号，分别为 38.91、39.57 FPS，取出和释放分别为 101/101、100/100，负帧龄分别占 97/100、99/100。QPC 频率 10 MHz。原生 QPC 与 Stopwatch 相对 WGC 时间戳的分位数一致，未发现托管换算偏差。WGC 时间戳为何领先仍未确定。评估本机合成卡延迟时以绘制计时为准，不能用含负帧龄的总计推断可见更新延迟。

### 测试机 实测

Windows x64 Release，内屏 2560×1600，Radeon 610M 驱动显示，另有 RTX 4070 Laptop。公共参数 `--wgc --capture-only --fast`，输出 1600×1000。每格为 P50/P95，单位 ms。总计直接按每个样本统计。

|追加参数与路径|帧龄|回读及缩放|JPEG|总计|
|---|---|---|---|---|
|`--compare` 整帧 Map|不计|13.19/18.20|11.89/14.95|25.19/34.38|
|`--compare` GPU 先缩小|不计|7.62/8.92|8.97/12.18|16.58/21.00|
|`--window` 整帧 Map|−1.32/9.16|11.68/15.84|8.52/9.51|18.53/34.88|
|`--window --gpu`|−1.50/−0.49|6.62/8.14|8.55/9.42|13.79/16.01|

- 对照重放同一张全屏纹理各 100 次，唯一源帧龄 42.43 ms。两种缩放的像素可能不同，JPEG 耗时变化不能全部归因于回读。
- 自绘窗口 1920×1200，两次均重绘 119 次、消费 100 帧。整帧 Map 收到 102 次回调、主动丢弃 1 帧，标记变化 99 次，39.67 FPS。GPU 收到 100 次回调、未主动丢弃，标记变化 98 次，39.77 FPS。两组源帧间隔中位数均为 24.29 ms。负帧龄说明源时间戳可能晚于取帧时刻，含帧龄总计可能偏低，不能据此认定达到 16.7 ms 端到端延迟。
- 主屏外部动画首轮四次只取到 1、2、1、1 帧。同轮 GDI fast 100 帧采集 43.61/52.90，JPEG 12.12/15.51，总计 56.21/68.34 ms。改用 `--card` 后，跳过编码时重绘 267 次只收到 2 帧。整帧 Map 和 GPU 分别重绘 262、261 次，各只收到 1 帧，标记均未变化。全屏持续交付仍受阻，原因未定位。

### NV12 实时编码评估

参考 LewisOrton/tailremote 的 `windows/host/media/DesktopCapture.cpp` 和 `Encoder.cpp`。原生实时链路可在显示适配器上保留 D3D11 纹理，缩放并转 NV12，交给同适配器的 Media Foundation 硬件 H.264 编码器，开启低延迟并关闭 B 帧。优先验证同卡路径以避免跨卡复制。计时应覆盖提交到收到对应码流，另计排队和传输。JPEG 仅用于独立采集诊断。

测试机 的 FFmpeg 8.1.1 使用 `lavfi testsrc2` 1600×1000、60 FPS 转 NV12，禁 B 帧，输出到 null。`h264_nvenc` 和 `h264_amf` 各成功 120 帧，进程耗时分别 2.598 秒和 0.705 秒，含启动、生成和转换。AMF 自动关闭了 CQP 下不支持的 VBAQ。这里只验证合成源硬编可用，尚未验证 WGC 到编码器的 GPU 直连、单帧延迟或接入 WebRTC。

## 历史对照和独立探针

以下浏览器参数、测试命令和数据仅对应迁移前版本。旧 JS 固定在 `tests/BrowserBaseline` 作为离线比较样本，不参与主程序构建。原生版本的 FFmpeg 独立吞吐探针使用 GDI+ 生成测试卡。

### 合成视频性能对照

#### 稳态测试

使用 `--rtc-loopback --stats --steady`，默认合成源 1600×1000，加 `--small` 固定源为 800×500。分别保留默认策略或加 `--maintain` 设置发送端 `degradationPreference=maintain-resolution`。`preference` 是设置后读取的值。源尺寸和偏好均不能代替实际编码尺寸。测试从本机视频可解码开始等待 10 秒，再按约一秒间隔采样 20 次。原短测默认不变。

- `link` 给出采样均值。通过视频 `outbound-rtp.transportId` 找到 `selectedCandidatePairId`，读取该候选对的 `availableOutgoingBitrate` 和 `currentRoundTripTime`，以及发送流的 `targetBitrate`。码率以十进制 kbps 表示，RTT 以 ms 表示。`kbps` 顶层值按全段 `bytesSent` 增量计算，包含重传负载，不代表整个连接的线速。
- `packets`、`received`、`lost`、`retransmitted`、`retransmittedBytes` 分别是视频发包、收包、接收端报告丢包、重传包与重传字节的增量。`waitMs` 是 `totalPacketSendDelay` 增量，`waitPerPacketMs` 按发送包数均摊。`framesReceived`、`framesDecoded`、`framesDropped` 分别计接收、解码、丢帧增量。收发采样边界可能相差在途数据。字段缺失、对象变化或累计计数回退均标 `null`，不按零计算。
- `groups` 只把区间两端编码和解码尺寸一致、当前视频尺寸匹配、未报告分辨率变化的样本归到同一尺寸；其他归入 `transition`。一秒采样无法排除秒内切换。`textPsnrDb` 将解码画面中的固定文字区域还原到 960×120，和 1600×1000 基准画布相同区域按 RGB 均方误差计算 PSNR，越高表示该区域误差越低。它包含源栅格化、缩放、编码和解码误差，不代表整帧或运动质量。`qp` 是 `qpSum` 增量除以编码帧数。

#### 测试机 稳态结果

WebView2 本机合成 H.264 回环，顺序 ABCD DCBA。A、B 是 800×500 源，C、D 是 1600×1000 源。A、C 默认，B、D 指定且回读 `maintain-resolution`。每轮 20 个采样区间。表中码率为每秒采样均值，实际码率按视频负载字节差计算，包数为该轮收发均相等的计数，等待是所有包的累计值。

|轮次|采集/编码发送/解码 FPS|编码 ms|可用/目标/实际 kbps|RTT ms|发送字节|包数|等待 ms|收帧/解码/丢帧|
|---|---|---:|---|---:|---:|---:|---:|---|
|1 A|57.85/41.11/41.06|2.02|4495/1581/1052|1.0|2655618|3069|219.82|830/829/0|
|2 B|58.01/20.74/20.69|6.98|4004/1867/2009|1.0|5074459|5114|12.32|419/418/0|
|3 C|58.40/34.49/34.44|4.06|5508/1612/1384|1.1|3499458|3830|6.62|697/696/0|
|4 D|58.09/20.15/20.20|18.66|5635/2390/2504|1.0|6369402|6133|114.69|410/411/0|
|5 D|58.38/20.20/20.25|18.36|5844/2390/2496|1.0|6349128|6091|17.65|411/412/0|
|6 C|57.85/34.10/34.10|3.99|6058/1607/1395|1.0|3518398|3866|6.42|688/688/0|
|7 B|57.96/20.89/20.94|6.62|3960/1846/1997|1.0|5044374|5123|11.68|422/423/0|
|8 A|58.05/41.12/41.12|1.97|4450/1579/1067|1.0|2695924|3119|633.93|831/831/0|

所有 160 个采样点报告 `bandwidth`。每轮丢包、重传包、重传字节及接收端丢帧均为 0，解码标记变化 19/19。最慢一轮每包平均等待约 0.203 ms。发送量低于候选对可用估计，未见回环链路饱和证据。采集约 58 FPS，编码帧率与发送帧率一致，解码紧跟发送。帧率缺口主要在媒体源与编码输出之间。仅凭这些指标无法分离浏览器码率分配、主动降帧、缩放与编码器负载。

按实际尺寸分组，剔除各默认轮 4 个切换区间。下表为两轮等样本均值，PSNR 针对固定文字区。

|实际尺寸|组别|区间数|发送 FPS|文字 PSNR dB|
|---|---|---:|---:|---:|
|400×250|A|16|58.12|18.18|
|400×250|C|10|58.33|18.52|
|600×372|A|16|23.83|16.12|
|600×372|C|16|23.20|16.52|
|800×500|B|40|20.81|20.41|
|800×500|C|6|21.58|22.01|
|1600×1000|D|40|20.17|45.60|

默认组没有在源尺寸稳定输出的区间，不能作同源同尺寸的策略因果比较。800×500 实际输出下，C 比 B 多约 0.77 FPS、文字误差更低，但源尺寸不同且 C 只维持了 6 个区间。600×372 与源宽高比略有差别，缩放对齐也影响文字误差。保持分辨率能稳定尺寸，未证明能提速。保留默认设置。

#### D3D11 与 Media Foundation 实时探针

以下是早期独立探针 `GpuProbeAMD.exe`/`GpuProbeNVIDIA.exe` 的记录。该探针已删除：视频助手改用 TailRemote 编码器后，每次启动由 `tv::selectEncoder` 实测选择编码器（见 [原生视频源](NativeVideo.md)），`Probes/GpuProbe.cpp` 只保留助手共用的采集源。需要复现时从 git 历史取回。

默认直接在选定适配器的 BGRA 纹理上绘制 1920×1200 的动态文本、帧号及移动色块。`--window` 改为 WGC 采集进程自己创建的无焦点窗口，无外部窗口句柄或显示器入口。WGC 帧池绑定选定设备，窗口合成可能涉及系统跨卡复制。两种模式均由 D3D11 VideoProcessor 在 GPU 上缩放并转成 1600×1000 NV12，按适配器 LUID 筛选硬件 H.264 MFT，将同一设备通过 DXGI Device Manager 交给编码器。未配置软件回退、网络或文件输出。按 Esc 终止。

- H.264 Baseline，目标 4 Mbps，60 Hz。请求低延迟和 0 个 B 帧，分别打印设置媒体类型前后的 HRESULT。每个非空输出检查 Annex B 首个视频切片的类型。`b_frames` 或 `unparsed` 非零时测试不通过。
- 以单调时钟调度 720 个时隙，跳过错过的截止点，不突发补帧。输入样本使用每个时隙对应的 100 ns 单位 PTS，输出按 PTS 精确查找对应提交。前 120 个时隙预热，后 600 个时隙取稳定统计。`ready_ms`、`first_submit_ms`、`first_output_ms` 都从进程内计时起点算起；独立进程启动不等于驱动或硬件冷启动。
- `latency_ms` 为调用 `ProcessInput` 前至 `ProcessOutput` 返回的 P50/P95，含驱动等待和应用轮询，不含提交前的绘制、取帧及转换调用。未完成的 GPU 工作仍可能在提交后耗时。`depth` 为成功提交后尚未匹配的样本数 P50/P95/最大值，含刚提交的样本。`fps` 用稳定期首末输出间隔计算，`kbps` 为同一时段内除首帧外的编码负载位数除以毫秒数。
- `late` 是调度跳过，`blocked` 是没有输入请求或没有空闲纹理，`no_source` 是窗口未提供递增时间戳帧，`discarded` 是主动释放的旧窗口帧。`pending` 是结束时未匹配的输入，`unknown` 是未找到输入的输出。`missed` 为 720 减全部匹配数，`stable_missed` 为 600 减稳定匹配数。WGC 只检查时间戳更新，未逐帧解码识别文字。

测试机 首轮使用 Windows SDK 10.0.26100.0 和 VS 2022 x64。AMD 610M 选中 `AMDh264Encoder`。RTX 4070 Laptop 上唯一的 `NVIDIA H.264 Encoder MFT` 最初在 `ActivateObject` 返回 `0x8000FFFF`。仅加入探针进程的 `NvOptimusEnablement` 导出后成功，但相同程序在 AMD 上激活失败，返回 `0x8007000E`。因此构建脚本用同一源码生成两个独立程序，仅 NVIDIA 版定义 `GPU_PROBE_OPTIMUS`，不改系统 GPU 偏好。视频助手曾照此分为两个程序，现已合并为一个不带导出的 `NativeVideo.exe`，打不开的编码器由 `tv::selectEncoder` 跳过。以下是各路径首次成功的数据。

|适配器与源|就绪/首提交/首包 ms|稳定匹配/600|FPS|提交到码流 P50/P95 ms|实际 kbps|
|---|---|---:|---:|---|---:|
|AMD 纹理|2523.69/2577.06/2589.29|600|60.001|10.00/10.52|7926.37|
|AMD 自绘窗口|1257.10/1278.94/1293.53|593|59.296|10.03/12.03|7922.11|
|NVIDIA 纹理|2535.89/2554.44/2558.89|600|59.985|2.35/5.04|4038.49|
|NVIDIA 自绘窗口|1633.79/1889.94/1894.26|586|58.583|2.36/3.92|3963.54|

上述四轮稳定队列 P50/P95/最大值均为 1/1/1，全部提交均有精确 PTS 匹配。按表中顺序，全程匹配 717、708、719、688 帧。`late/blocked/no_source` 分别为 2/1/0、0/1/11、0/1/0、5/0/27。NVIDIA 窗口额外主动释放 3 个旧帧。低延迟设置均返回成功。NVIDIA 的显式 B 帧数量设置返回 `0x80070057`，四轮首切片检查均为 0 个 B 帧、0 个无法解析的样本。AMD 实际码率接近请求值两倍，未强制 CBR，不能作等码率画质比较。

**最终构建复测**。用当时的 `BuildGpuProbe.cmd` 从同一份源码构建两个 x64 程序。下表按实际运行顺序记录。四组退出码均为 0。稳定期深度 P50/P95/最大值全为 1/1/1；未匹配、未解析和 B 帧均为 0。NVIDIA 对 B 帧设置的返回值与首轮相同。

|适配器与源|就绪/首提交/首包 ms|首帧提交耗时 ms|稳定匹配/600|FPS|提交到码流 P50/P95 ms|实际 kbps|全程提交并匹配|late/blocked/no_source|
|---|---|---:|---:|---:|---|---:|---:|---|
|AMD 纹理|2498.31/2546.73/2561.99|15.26|600|60.008|10.01/10.43|7927.26|717|2/1/0|
|NVIDIA 纹理|2550.77/2568.11/2573.70|5.59|600|59.981|2.36/5.02|4038.22|719|0/1/0|
|AMD 自绘窗口|1468.46/1485.77/1499.73|13.96|594|59.383|10.03/12.06|7812.97|709|0/1/10|
|NVIDIA 自绘窗口|1597.93/1852.64/1857.76|5.12|584|58.350|2.32/3.97|3958.59|687|6/0/27|

NVIDIA 窗口组还主动释放了 3 张旧帧。全程时隙缺口均发生在提交前。保持窗口源时，NVIDIA 编码更快但本轮取得的新帧更少。

此探针只验证编码链路。接入 WebRTC 仍需协商 H.264 profile 和封包格式、传递 SPS/PPS 和关键帧、映射 RTP 时间戳、分片和发送节奏控制、响应带宽和关键帧反馈、处理重传与加密，并在接收端核对解码及显示延迟。现有 WebView2 发送路径未使用该探针。

#### FFmpeg 原生编码探针

仅在进程环境中设置 `SKYDIVE_FFMPEG` 为可信 `ffmpeg.exe` 的绝对路径。运行 `--rtc-loopback --amf` 或 `--rtc-loopback --nvenc`，可追加 `--small`。这两个入口只调用合成绘制函数，不启动共享或交换 SDP。WebView2 在内存生成前 60 张动态 PNG，通过本地管道交给 FFmpeg。转换成 NV12 后循环 40 次，以 60 FPS 的源时间戳、目标 4 Mbps、GOP 120、无 B 帧、低延迟设置尽快编码，不按实时速度限流。

`firstMs` 从启动 FFmpeg 前至首个 `framecrc` 数据行，含进程启动、喂入、解码与初始化，不含画布生成。`warmMs` 是从启动到第 400 包。`steadyFps` 按第 400 到 2400 包的 2000 个间隔计算。只在内存里计数，结果不含帧、校验和或码流。该吞吐包含内存循环、GPU 上传、编码和输出统计开销，不能换算成单帧交互延迟或推断 WebView2 使用了哪款编码器。

测试机 独立 x64 构建，每组一次，均输出 2400 包并正常退出。启动和预热时间均从进程启动前算起，不能相加。

|合成源|编码器|首包 ms|第 400 包 ms|后 2000 包 ms|稳态 FPS|
|---|---|---:|---:|---:|---:|
|800×500|AMF|307.20|605.37|1557.81|1283.86|
|800×500|NVENC|817.12|953.01|762.51|2622.91|
|1600×1000|AMF|158.58|1060.25|4553.12|439.26|
|1600×1000|NVENC|950.70|1379.11|1473.81|1357.03|

两种硬编均有超过 60 FPS 的批量吞吐余量。原生组复用相同的画布绘制函数，但使用预生成循环帧、独立码率及低延迟预设，没有 WebRTC 自适应控制，不能当成直接接入后的速度或等质量比较。

#### 短测基线

`--rtc-loopback --stats` 只在本机两个 WebView2 WebRTC 对端间传输合成画布。默认 1600×1000，加 `--native` 使用主屏尺寸绘制合成图。加 `--motion` 仅为这次回环设置 `track.contentHint="motion"`。`--fps30` 将 `canvas.captureStream` 的请求速率从 60 调至 30，绘制定时器保持不变。去掉参数即恢复。该入口不请求选屏或建立外部信令连接，不执行真实输入。

解码启动后预热 2 秒，每秒采样一次，共 8 段。`paintFps` 统计绘制次数，`captureFps`、`encodeFps`、`sendFps`、`decodeFps` 按各自 `getStats()` 对象累计计数差除以时间差计算。`encodeMs` 为累计编码秒数增量除以编码帧数增量再换算成毫秒，不含排队、传输与解码。缺失或重置的计数返回 `null`。`source`、`encoded`、`decoded` 分别为源、末次编码、末次解码尺寸，`sizes` 为各采样点编码尺寸集合，`limits` 为限制原因采样次数。`changes` 统计相邻解码标记采样间显著变化的次数，最多 7 次。从仓库根目录用 `node tests/BrowserBaseline/peer-test.mjs` 校验统计计算和实时控制模拟。

测试机 x64 Release，H.264 合成回环。先验证默认回环的两个目标和四条回执，再按 ABCD DCBA 顺序运行。每行是一轮，编码与发送 FPS 在这批结果中相同。末次编码和解码尺寸一致。

|组别及源尺寸|提示|采集 FPS|编码/发送 FPS|解码 FPS|平均编码 ms|末次尺寸|
|---|---|---:|---:|---:|---:|---|
|A 1600×1000|默认|57.56|23.89|23.89|14.43|800×500|
|B 1600×1000|motion|57.43|24.01|24.01|14.22|800×500|
|C 2560×1600|默认|56.32|26.50|25.43|282.59|2560×1600|
|D 2560×1600|motion|57.84|23.89|23.89|74.97|1280×800|
|D 2560×1600|motion|58.21|23.65|23.65|67.98|1280×800|
|C 2560×1600|默认|57.77|22.82|23.06|123.32|1280×800|
|B 1600×1000|motion|58.16|31.00|32.49|20.93|1600×1000|
|A 1600×1000|默认|57.80|24.01|24.13|13.88|800×500|

八轮全部通过，解码标记变化 6–7 次。64 个采样点均为 `bandwidth`，仅反向 B 组在所有采样点保持源尺寸。`qualityLimitationResolutionChanges` 的增量为零，但实际采样尺寸有变化，因此看 `sizes` 判断缩放。`encoderImplementation` 未返回，不能判断软硬编码。编码耗时使用浏览器累计计数，可能大于帧间隔，不能直接当成端到端延迟。`motion` 在两种尺寸都没有稳定的等画质提速证据。

`--fps30` 对照按小、大、大、小顺序执行，四轮解码标记均变化 7 次。采集达到目标速率，发送 FPS 降低，因此保留默认 60 FPS 请求。

|源尺寸|采集 FPS|编码/发送 FPS|解码 FPS|平均编码 ms|末次尺寸|
|---|---:|---:|---:|---:|---|
|1600×1000|30.07|11.88|11.88|16.09|1200×750|
|2560×1600|29.74|11.56|11.44|39.95|1920×1200|
|2560×1600|29.92|11.14|11.14|35.51|1920×1200|
|1600×1000|29.95|16.83|17.57|18.19|1600×1000|

`--start12` 仅在本地统计回环中给 H.264 应答的格式参数加 `x-google-start-bitrate=12000`，尝试从 12 Mbps 起步。参数不保证被采用，不修改真实信令或系统网络配置。

|源尺寸|采集 FPS|编码/发送 FPS|解码 FPS|平均编码 ms|末次尺寸|
|---|---:|---:|---:|---:|---|
|1600×1000|57.93|24.26|24.26|13.77|800×500|
|2560×1600|57.73|23.16|23.16|98.20|1280×800|
|2560×1600|57.72|24.56|24.56|86.76|1280×800|
|1600×1000|58.55|24.63|24.51|13.51|800×500|

两组补测使用独立构建，分别只改采集速率或本地应答，仓库版通过参数选择相同的实验行为。16 轮均退出 0，128 个采样点均报告 `bandwidth`。1600×1000 源的起始码率组平均发送 24.45 FPS，默认 23.95 FPS，均降到 800×500。每组仅两次，原分辨率组未见同向收益。限制原因是浏览器的报告，无法据此推断物理网络瓶颈。未将实验参数用于真实控制。

### 控制与回环

当前原生版本使用协商 ID 0 的有序数据通道。回环测试不请求屏幕权限。

网关需要接受 `platform=windows` 的 Skydive SDP 请求并处理鉴权。程序不读取登录凭据。`--realtime --pattern` 按 Esc 或关闭窗口可停止；控制窗用 Ctrl+Shift+.、两次 Esc 或 Stop。

`--dxgi --capture-only` 选择 Desktop Duplication，要求主屏未旋转，支持 D3D11。只测新画面，不编码 PNG，最多 100 帧。请在主屏播放动画，静止桌面可能只有首帧。`present` 统计画面呈现时间戳差，`readback` 包含 GPU 回读及复制到位图，`capture` 还包含等待新帧。两种采集模式的 total 不能直接比较。

- `--capture-only` 在内存中采集主屏并编码 PNG 100 次，不请求模型。静止画面也会重复计数，不能据此推断显示刷新率。

## 实时动作和打断

以下是 WebRTC 通道收到的 `computer.*` 结构化命令。

| 官方合成卡观察 | Windows 对应行为 |
|---|---|
| `click`、`click` | 两个 ID 各发一次按下和抬起。双击由目标窗口结合位置和系统阈值识别 |
| `drag {button:"left"}` → `move` → `release` | 在系统指针处按下，按住移动，逆序释放 |
| `scroll {dx:0,dy:-120}` | Windows 垂直滚轮值 −120。实际滚动行数取决于系统设置和应用 |
| `text {text:"sample"}` | UTF-16 Unicode 输入，保留 `type` 别名 |
| `hold {key:"shift"}` → `press {key:"tab"}` → `release` | Shift 按下、Tab 按下和抬起、Shift 抬起。保持仅开放 Shift、Ctrl、Alt、Win |

`move` 每个轴独立解释 `absolute` 或 `relative`，以编码尺寸和当前物理指针换算，拒绝越界和尺寸变化。相对轴为零时保留真实位置。网关应将命令映射回编码尺寸。

只串行执行 `ready`，按字符串 `command_id` 去重，最多 100 条。移动、睡眠、保持状态和批内中间动作不逐条等画面。批末需要观察结果时等待采集时间晚于动作的帧送入 WebRTC。成功回执含 `timestamp`，单位为本地单调时钟毫秒。这无法证明远端已解码新帧，`client_action_freshness` 仍为 `false`。

会话就绪且首帧已送入 WebRTC 后才发送任务。启动视频后最多等待首帧 32 秒，覆盖双卡依次初始化。运行中连续两秒没有新帧则停止。静止屏幕停送帧也可能触发。已执行的动作不会撤销。

实时执行期间收到物理键鼠消息或检测到指针意外移动时，core 中断当前命令批、跳过旧动作并释放本会话保持的输入；视频继续，NACK 在下一帧前发送。Ctrl+Shift+.、两次 Esc 或 Ctrl+C 时停止，尝试发 `skipped/user_input`。不记录物理按键内容。与 macOS 相同，会话没有时长上限；最后一个动作后输入仍按住 5 秒时释放输入并跳过排队的动作，会话继续。关闭窗口、视频故障、断连及未支持的动作会结束会话并尝试释放。连接已断时无法保证回执送达。进程被强杀或系统阻止 SendInput 时无法保证清理。不要以管理员权限运行。

## 不操作桌面的验证

从仓库根运行 `dotnet run --project tests/NativeCommands` 验证动作队列。设置 `SKYDIVE_FFMPEG` 后运行 `dotnet run --project tests/NativeSession`，使用带 libx264 的 FFmpeg 合成、解码两张目标帧，经过本机 WebRTC 和原生动作队列，不要求 Windows GPU。Windows 构建后运行 `--input-probe` 和 `--rtc-loopback` 验证原生输入计划及硬编回环，不调用真实 SendInput。`tests/WindowsPointer` 还用虚拟时钟验证指针运动：按 96 / DPI 换算成桌面点后与 Mac 共用 core 的计划，拖动时系统指针逐步跟随，取消和用户接管立即停止。速度预设在设置的 Mouse speed 里选，默认 balanced。

### 计时口径

在启动进程前设置 `$env:SKYDIVE_TIMING = '1'`，WebRTC 模式每条成功命令在标准错误输出一条 JSON。默认关闭。计时记录不含输入文本、命令或截图。

- `captureAgeMs` 是收到命令时的 Unix 毫秒数减去 `input_video_capture_ntp_ms - 2208988800000`。首批可能为 0，缺失、0、非整数、早于 Unix 纪元或换算后处于未来的值均记为 `null`。时钟偏差影响此项，它不参与动作筛选。
- `queueMs`、`performMs` 和 `frameWaitMs` 以 `Stopwatch` 计量排队、本地执行与回调等待。成功回执的 `timestamp` 是单调时间，不能与 NTP 值直接相减。
- `dxgi acquired` 是成功取得的帧数，`timeouts` 是等待超时次数。`no_present` 表示没有桌面呈现时间，`repeated` 表示重复或倒退的时间戳，`before_action` 是早于或等于动作完成时刻的帧。只用实际通过过滤的帧计算采集耗时。

### 2026-12-16 真机记录

测试机 Windows x64 Release，主屏 2560×1600，输出 1600×1000。GDI `--fast --capture-only` 的两次独立运行均为 100 帧。各列为 P50 / P95，单位 ms。计时不含模型、网络、动作执行和等待画面变化。

| 运行 | 采集 | JPEG | 合计 |
|---|---:|---:|---:|
| 首轮复用 DIB | 47.19 / 57.37 | 13.31 / 16.35 | 60.30 / 73.52 |
| 加入 DXGI 缩放后的 GDI 对照 | 47.75 / 56.48 | 13.07 / 16.44 | 60.99 / 72.63 |

此前相同输出尺寸的 GDI 快速模式合计为 62.79 / 78.65 ms。本轮的主要耗时仍是桌面采集。DXGI 静态桌面及已确认可见的无焦点动画窗口各仅获得 1 帧，单次总计分别为 220.39 和 73.57 ms。不能据此估算持续帧率或声称达到 16.7 ms。

`--input-probe`、`--rtc-loopback`、`commands-test.mjs` 在 测试机 通过，首轮本机模拟服务验证通过 5 项。Windows ARM64 和 x86 仅交叉构建。未对真实应用发出键鼠动作，系统双击识别、应用滚动距离、真实拖放、物理打断和官方服务端回执接受情况仍需在交互式隔离桌面上验证。

诊断版再次运行时，测试机 为未锁定的本机 Console，输入桌面为 Default。AMD Radeon 610M 报告内屏当前模式，另有 NVIDIA RTX 4070 Laptop GPU。无焦点动画窗口可见，`--fast --dxgi --capture-only` 输出 `acquired=1 timeouts=34 no_present=0 repeated=0 before_action=0`。首帧采集 173.59 ms、JPEG 16.50 ms、总计 190.10 ms。后续阻塞于 `AcquireNextFrame` 等待输出更新，未观察到客户端过滤丢帧。仍无法区分驱动、桌面合成或动画呈现的影响。辅助窗口和进程已关闭。

诊断版 `peer-test.mjs` 和 H.264 回环通过。下表是一次回环中四条合成命令的本地计时，单位 ms。合成画面绕过真实桌面和 SendInput，未提供模型帧时间。0 表示低于记录精度或未等待。不能用这些数据估算模型延迟或真实输入延迟。

| 回执 | 排队 | 执行 | 等帧 |
|---|---:|---:|---:|
| 1 移动 | 0.10 | 0.40 | 0 |
| 2 点击 | 0.70 | 0 | 1.00 |
| 3 移动 | 0 | 0.10 | 0 |
| 4 点击并结束 | 0.20 | 0 | 0 |
