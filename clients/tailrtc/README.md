# Windive RTC 实验版

统一版的 macOS、Windows 和 Linux 宿主共用 `windive-rtc`：文字、屏幕、语音输入和下行音频都经过这个进程，不按会话类型切回另一套 RTC。媒体进程不读取登录信息、不采屏、不录音、不执行输入。宿主负责授权、信令、原生设备和清理，收到与信令 ID 一致的 `session.created` 后才开始传媒体。Linux 是只读命令行宿主，支持声音，不执行输入，没有图形界面或官方登录。

| 组件 | 分工 |
|---|---|
| [TailRemote](https://github.com/LewisOrton/tailremote/tree/1337acd67440b6a2463724e3be6c0294875066b2) | 使用原版 `rtp_rtcp.c` 分割 H.264 载荷，使用 `TailOpus.c` 编码 PCM。只取载荷，不把上游的临时 RTP 头发到网络。 |
| [SkydiveCore](../../core/APPLICATION.md) | 计算 AUD 后的插入位置、写入 STIME v3 和可选 SVIEW v1、校验会话并返回有序效果。 |
| [str0m](https://github.com/algesten/str0m) | 主动创建 Offer，处理 ICE、DTLS、SRTP、RTCP 和 SCTP，管理序号、包头、双向音频与预协商通道 0。上游 TailRTC 是回答 Offer 的媒体发送端，不能直接承担这些客户端职责。 |
| [opus-decoder](https://crates.io/crates/opus-decoder) | 给 macOS、Linux 返回 48 kHz 双声道 PCM。Windows 复用原有 Opus 播放设备和解码器。 |

## 构建独立实验版

在目标平台的仓库根目录执行 `node clients/tailrtc/desktop.mjs`。需要下面的 RTC 工具链和对应桌面构建依赖，不会安装或发布应用。输出在 `dist/unified/`。

| 平台 | 启动入口 | 范围 |
|---|---|---|
| macOS | `macos-universal/Windive RTC.app` | 需 Apple Silicon 和 Intel 两个 Rust target。独立应用标识、本机临时签名、无自动更新。保留 ScreenCaptureKit、VideoToolbox 和 LiveKit 编码接口。 |
| Windows | `win-x64/Windive-RTC.cmd` 或 `win-arm64/Windive-RTC.cmd` | 在 VS 2022 开发者命令行按 [Windows 构建说明](../windows/README.md) 构建。启动器传入 `--realtime --tailrtc`，同目录 `OpenSkydive.exe` 也识别这个启动器。保留 WGC、原生编码、QPC 约束和动作后 R 刷新。旧 RTC 的 RTCP 延迟统计不可用。 |
| Linux | `linux-x64/windive.mjs`（目录按 Node 架构命名） | 需要 Hyprland、`hyprctl`、wlr-screencopy、VA-API 或 NVENC，非通用 Wayland/X11。构建需 Git、GNU sed、pkg-config、Wayland 客户端开发包、协议 XML、`wayland-scanner` 和支持 `pthread_cond_clockwait` 的 GNU/Linux。 |

Linux 构建前把 `TAILREMOTE_DIR` 设为上表链接版本的干净 Git 检出。构建脚本仅在临时副本中调整上游：禁止切换到其他屏幕、唤醒显示器、修改光标和阻止休眠，限制 VA-API 为基线配置。进入输出目录运行 `node windive.mjs --list`，在自己的可信网关上使用 `node windive.mjs --display ID --signal https://example.org/realtime/sd --prompt '描述画面'`。收到与信令 ID 匹配的 `session.created` 后才采集指定屏幕，Ctrl+C 停止。网关需接受 `platform=linux`、minimal offer 和无凭据信令；未验证官方服务支持。只读模式对 ready 动作返回 `failed:unsupported`。

Linux 默认不打开音频设备。`--listen` 播放下行声音，`--voice` 还开启麦克风且可省略 `--prompt`。`--audio-backend pipewire` 使用 `pw-cat`，`--audio-backend alsa` 使用 `alsa-utils`。`--pattern` 只接受回环信令，仅用合成画面和声音。采集按显示器刷新率请求，未知时按 60 Hz；编码前由 Rust VideoCadence 限制到刷新率与 60 fps 的较小值。真实新帧可提前，定时器重试必须到时；被替代或缓存重发的画面不消费关键帧请求。

Linux 真机先执行 `node windive.mjs --list`，再单独执行 `node windive.mjs --check ID`。后者只查询指定输出及 wlr-screencopy 协议，用三张合成 SHM 帧验证实际编码器、Baseline SPS/PPS、Annex B、PTS、首帧及再次请求 IDR，不接网关、不开录屏或麦克风。它不证明 DMA-BUF、真实采集或持续帧率可用。持续采集验证需独立的合成画面显示器和受控测试环境。

统一版构建时排除旧 RTC 的会话发起入口，不依赖 Windows 启动器文件或 Mac 的 plist 标志来选择传输。缺少 `windive-rtc` 时直接报错，不会自动切回旧传输。SIPSorcery 仍用作独立回环对端，LiveKit 仍提供 Mac 编码接口。若要退回原实现，请启动实验目录外的普通应用，不带 `--tailrtc`。实验程序 `windive-rtc` 与 `windive-capture` 整体按 AGPL-3.0 分发；本机构建不是可公开发布的安装包。

Linux 的隔离合成屏验收见 [Linux 合成屏验收](../linux/README.md)。`SKIP` 不算硬件通过。

## 采集和语音约定

原生宿主负责显示切换时丢弃旧代帧。Windows 主画面及缩略图共用按 TailRemote 改写的帧池，帧只在回调内借用。主画面读取 WGC 原始 SystemRelativeTime，用 QPC 限制超前，重复帧不能改写待发时间。R 必须重建会话和池，不给缓存画面换时间。Mac 保留 ScreenCaptureKit 原始 PTS 和窗口排除，VideoToolbox 在 Baseline、无重排和原有关键帧间隔下尝试零帧延迟，不启用会强制 High Profile 的低延迟码控。用 `--latency-metrics` 查看实际硬编与延迟配置。Rust cadence 控制准入，原生编码回执和 IDR 请求仍归宿主；STIME/SVIEW 只插一次，不用 RTP 时间替代采集时间。

上行 20 ms 语音首包和暂停后恢复包设置 RTP marker。Mac 和 Linux 的 PCM 下行按 SSRC、序号、时间戳和 marker 判断单包丢失，最多补偿 20 ms，不补长暂停；Windows 维持原生 Opus 播放路径。

## 本机构建和回环

在仓库根目录使用 Node.js 22、稳定版 Rust、C11 编译器（Windows 用启用 C11 原子操作的 VS 2022 开发环境）。`--test` 还需 .NET 8 SDK，测试使用已有的 SIPSorcery 对端，仅在回环地址交换合成音视频和 JSON。

分发时必须通过 `build.mjs` 构建。脚本核验 `opus-decoder` 0.1.1 的 crate SHA-256，用 `tar` 解出临时副本，仅移除 CELT 调试文件写入，经 Cargo `paths` 覆盖构建并检查产物。不会改写 Cargo 缓存或锁文件。直接运行 `cargo build` 不包含这项清理。

```sh
node clients/tailrtc/build.mjs
node clients/tailrtc/build.mjs --test
npm ci --prefix tests/replay --ignore-scripts
node --test clients/linux/audio.test.mjs
node clients/tailrtc/voice-probe.mjs --linux-view
node clients/tailrtc/voice-probe.mjs --linux-view --interrupt
node tools/sd-probe.mjs --linux-view
bash clients/linux/build-capture.sh --test
```

`build.mjs --test` 断言默认 SDP 只提供一个回环 host 候选，并验证通道 0、双向 Opus 和带 STIME/SVIEW 的视频。最后一条需设置 `TAILREMOTE_DIR`，在 Mac 或 Linux 用真实 Rust 核心及模拟采集设备测试节拍、原始采集时间、关键帧及停机。其余回环不依赖 Linux 桌面。在 Mac 构建实验应用后，执行：

```sh
app="$PWD/dist/unified/macos-universal/Windive RTC.app/Contents/MacOS/OpenSkydive"
"$app" --voice-probe
node clients/tailrtc/voice-probe.mjs "$app"
node clients/tailrtc/voice-probe.mjs "$app" --test-pattern
node tools/sd-probe.mjs "$app" --tailrtc
```

Windows 实验目录运行 `OpenSkydive.exe --rtc-loopback --tailrtc` 验证本机编解码、STIME 和四个有序回执（需 FFmpeg），加 `--stats` 单测持续收帧。`node tools/sd-probe.mjs dist/unified/win-x64/OpenSkydive.exe --tailrtc` 可从仓库根目录运行本机信令回放。均使用合成图，不调用真实服务。

默认输出在 `.build/tailrtc/target/release`。首次构建需要联网获取固定版本的上游文件和包依赖。`TAILREMOTE_DIR` 可指向已有的 TailRemote 检出；两种方式都验证逐文件 SHA-256。该独立程序整体按 AGPL-3.0 分发，构建会附带上游许可和第三方声明。对外分发还须提供相应源码和所有依赖的许可，不属于现有桌面发布流程。

## 本地进程协议

每个进程处理一条连接，标准输入输出均为 UTF-8 JSON，每行一条，输入连换行最多 12 MiB，二进制字段用标准 Base64。默认只绑定 `127.0.0.1`。`--bind auto` 按默认 IPv4 路由选择一个本地地址，也可用 `--bind IP` 指定单个本地地址。ICE 报告断开后进程直接报错退出，由宿主处理。默认双向 Opus；不发送麦克风时用 `--recv-audio-only`。宿主应持续读取输出并按实时速率写入，勿记录媒体、SDP 或完整消息。

1. 读取 `{"type":"offer","sdp":"…"}`。宿主交换信令，30 秒内写入 `{"type":"answer","sdp":"…","sessionId":"…"}`。桌面宿主已用核心核对 ID，省略 `sessionId`，避免运行两份状态机。`--linux-view` 则输出包含 `request` 的 offer，强制传回 `sessionId`，通过 `outbound` 的 `id` 和 `request` 让核心产生文字、结果或关闭消息。非回环宿主用 `--bind auto`。
2. `{"type":"ready"}` 仅代表有序通道 0 已打开。双向 `data` 的 `text` 是 UTF-8 消息，最多 65536 字节。提供了 `sessionId` 时，入站 `data` 另带核心快照 `state`，只有核对过 `session.created` 后的 `state.connection == "ready"` 才表示 SD 会话就绪。协议错误会结束进程。
3. 发送 `video` 时提供 `annexB`（单个 H.264 访问单元，最多 8 MiB，不预插入 SD 前缀）、`capture`（无符号 64 位采集标记）、`submittedUs`、`displayUs`、可选 `view`（10 个字节的数组）和 `timestamp`（90 kHz）。`keyframe` 输出通知宿主请求 IDR。采集刷新和动作后的新鲜度检查仍由宿主处理；RTP 时间戳不能替代采集时钟。
4. 音频可发送 `pcm` 的 `samples`（20 ms、48 kHz、双声道交错 PCM16LE，3840 字节）或 `audio` 的 `opus`（单包最多 1200 字节）。接收端输出 `audio` 的 `opus`，加 `--pcm-output` 改为 `playback` 的 `samples`。音频 `timestamp` 为 48 kHz。两条轨道的 RTP 时间戳均为独立递增的无符号 32 位整数，允许回绕。`--no-video` 不协商视频；`--linux-view` 默认仅收音，加 `--duplex` 开启双向音频。
5. `{"type":"close"}` 或输入 EOF 结束进程。中途断开、非法输入或超时以非零状态退出。

桌面宿主用 `encoded` 传入已含 STIME/SVIEW 的 `annexB` 和 `timestampUs`，仅分包，不再插入前缀。Linux `windive-capture` 输出小端长度（4 字节）、单调微秒（8 字节）和 Annex B，标准输入 `K` 请求关键帧。宿主校准 NTP 后用 `captured` 传 `annexB`、`captureNtpUs`、`submittedUs`、`displayUs`，由核心添加 STIME。两条路径均将微秒换算为 90 kHz RTP 时间戳，忽略过期帧。
