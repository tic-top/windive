# Windive RTC 实验版

`windive-rtc` 是 macOS、Windows 和 Linux 共用的独立媒体进程。它不取代已发布的应用，不读取登录信息，不采屏、不录音、不执行输入。宿主负责授权、交换 SDP、提供编码画面、播放声音、执行动作及清理会话。当前桌面应用尚未接入，Linux 也没有图形客户端。

| 组件 | 分工 |
|---|---|
| [TailRemote](https://github.com/LewisOrton/tailremote/tree/1337acd67440b6a2463724e3be6c0294875066b2) | 使用原版 `rtp_rtcp.c` 分割 H.264 载荷，使用 `TailOpus.c` 编码 PCM。只取载荷，不把上游的临时 RTP 头发到网络。 |
| [SkydiveCore](../../core/APPLICATION.md) | 计算 AUD 后的插入位置、写入 STIME v3 和可选 SVIEW v1、校验会话并返回有序效果。 |
| [str0m](https://github.com/algesten/str0m) | 主动创建 Offer，处理 ICE、DTLS、SRTP、RTCP 和 SCTP，管理序号、包头、双向音频与预协商通道 0。上游 TailRTC 是回答 Offer 的媒体发送端，不能直接承担这些客户端职责。 |

## 本机构建和回环

在仓库根目录使用 Node.js 22、稳定版 Rust、C11 编译器（Windows 用启用 C11 原子操作的 VS 2022 开发环境）。`--test` 还需 .NET 8 SDK，测试使用已有的 SIPSorcery 对端，仅在回环地址交换合成音视频和 JSON。

```sh
node clients/tailrtc/build.mjs
node clients/tailrtc/build.mjs --test
```

默认输出在 `.build/tailrtc/target/release`。首次构建需要联网获取固定版本的上游文件和包依赖。`TAILREMOTE_DIR` 可指向已有的 TailRemote 检出；两种方式都验证逐文件 SHA-256。该独立程序整体按 AGPL-3.0 分发，构建会附带上游许可和第三方声明。对外分发还须提供相应源码和所有依赖的许可，不属于现有桌面发布流程。

## 本地进程协议

每个进程处理一条连接，标准输入输出均为 UTF-8 JSON，每行一条，输入连换行最多 12 MiB，二进制字段用标准 Base64。默认只绑定 `127.0.0.1`，`--bind` 可显式指定本地网卡 IP。只有 UDP host candidate，无 TURN。默认双向 Opus；不发送麦克风时用 `--recv-audio-only`。宿主应持续读取输出并按实时速率写入，勿记录媒体、SDP 或完整消息。

1. 读取 `{"type":"offer","sdp":"…"}`。宿主交换信令，30 秒内写入 `{"type":"answer","sdp":"…","sessionId":"…"}`。`sessionId` 为信令返回的会话 ID；只有不需要 SD 状态机的纯传输回环才省略它。
2. `{"type":"ready"}` 仅代表有序通道 0 已打开。双向 `data` 的 `text` 是 UTF-8 消息，最多 65536 字节。提供了 `sessionId` 时，入站 `data` 另带核心快照 `state`，只有核对过 `session.created` 后的 `state.connection == "ready"` 才表示 SD 会话就绪。协议错误会结束进程。
3. 发送 `video` 时提供 `annexB`（单个 H.264 访问单元，最多 8 MiB，不预插入 SD 前缀）、`capture`（无符号 64 位采集标记）、`submittedUs`、`displayUs`、可选 `view`（10 个字节的数组）和 `timestamp`（90 kHz）。`keyframe` 输出通知宿主请求 IDR。采集刷新和动作后的新鲜度检查仍由宿主处理；RTP 时间戳不能替代采集时钟。
4. 音频可发送 `pcm` 的 `samples`（20 ms、48 kHz、双声道交错 PCM16LE，3840 字节）或 `audio` 的 `opus`（单包最多 1200 字节）。接收端输出 `audio` 的 `opus`。音频 `timestamp` 为 48 kHz。两条轨道的 RTP 时间戳均为独立递增的无符号 32 位整数，允许回绕。
5. `{"type":"close"}` 或输入 EOF 结束进程。中途断开、非法输入或超时以非零状态退出。
