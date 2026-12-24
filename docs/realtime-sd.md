# Skydive Realtime 协议

## 选哪条接入路径

macOS 和 Windows 默认将信令发往 `https://chatgpt.com/realtime/sd`。可在启动时通过 `SKYDIVE_SIGNAL` 设置完整的 HTTPS 地址或回环 HTTP 地址。请求体没有 `model` 字段，客户端只实现 SD；选模型和协议转换由外部服务负责。

| 需求 | 需要的服务 | 客户端怎么接 |
|---|---|---|
| 官方实时控制 | 官方服务和有权使用它的 ChatGPT 会话 | Mac 已验证；Windows 经 Codex 登录助手取得会话，以 Mac 平台标识发出 offer，尚待 Windows 实机验证 |
| 其他模型 | 支持 SD 信令、媒体、动作和回执的服务 | 两端设置 `SKYDIVE_SIGNAL`，自建端点自行鉴权，不会收到 ChatGPT 凭据 |
| 离线互通测试 | 仓库内的合成图回放网关 | [SD 探针](../DEVELOPMENT.zh-CN.md#先试两张合成图)在本机临时启动网关，不验证云端授权 |

## 哪些数据离开 Mac

| 阶段 | 客户端发出 | 客户端收到 |
|---|---|---|
| HTTPS 建连 | 仅向官方端点提供 ChatGPT 会话令牌和可用的账户 ID。请求体含平台、时序、键盘配置、SDP offer 和通道编号 | 会话 ID、SDP answer，之后在数据通道确认 `session.created` |
| WebRTC 媒体 | 持续发送 H.264 主屏视频，开启多屏后发送活动屏和其他屏幕缩略图，检查时可单发更高清的活动屏。开启语音时发送 Opus 麦克风音频 | 无需为每次动作重新建连 |
| WebRTC 控制 | 文字任务、命令 ID、状态、成功时间或跳过原因 | 输入确认、动作、安全检查状态或错误 |

本机代理可将数据转发给上游，使用前请确认截图去向。仅在可信环境允许模型操作电脑。屏幕文字即使没有单独提取，也可能从画面中读出。停止语音任务后如连接仍在，请断开会话。

Mac 实时模式默认隐藏自身界面，保留系统指针及独立模型箭头。普通视频、高清帧和副屏缩略图共享窗口过滤策略。隐藏的窗口后面是什么，服务端就可能看到什么。这个过滤器不会遮盖其他应用、系统通知或另一个进程的窗口，也不会删除单独提交的任务文字。

Mac 实现见[信令与媒体](../clients/macos/Transport/SkydiveRealtime.swift)、[会话调度与回执](../clients/macos/Session/)、[原生输入](../clients/macos/Input/RealtimeCommands.swift)和[主屏采集](../clients/macos/Capture/RealtimeScreenCapture.swift)。两端的入口和职责见[客户端分层](../DEVELOPMENT.zh-CN.md#客户端分层)。

## Mac 会话状态

- `input.accepted` 按 `client_event_id` 关联文本，要求 `delivery=inference_transport`，验证可选 `submission_id`，仅最新输入的回执可更新工作状态。`computer.commands` 按 `batch_seq` 去重，跳号时停止。`begin/delta` 生成文字或笔迹预览，`ready` 执行，`cancelled` 撤回。接管会释放按键和拖动、拒绝旧帧，并在后续视频帧前发 `computer.input.nack`，不包含键入文字。
- `timestamp` 和 `wait.timestamp` 使用单调时钟的相对秒数，`sleep.ms` 用毫秒。外部 H.264 编码器在 Annex B 中写入 `STIME v3` SEI，携带采集 NTP、提交与显示的相对微秒。`computer.inspect` 需要在三秒内精确匹配检查帧的 `input_video_capture_ntp_ms`。RTP 计时或相邻帧不能替代该确认。
- `memory.update` 的完整或分块更新可刷新任务摘要，多任务按 `task_id` 更新。普通连接不附带旧历史或文件，附件请求只回复不可用。接收的附件按清单、长度和散列校验。用户明确选择且同账号同端点有有效检查点时才附加 `session.history` 和 `session.state_checkpoint`。远端续接和分页仅有离线验证。
- 绘图支持本地标注、笔迹、独立画布和画布列表。正常完成的画布可从浮条重开，旧画布不接受下一会话的远端指令。`computer.confirm` 等待本次用户批准，撤回、超时或上下文失效都会停止后续操作。安全检查期间暂停后续出队，未获允许则终止。未声明工具的调用会收到失败回执，不会执行外部工具。

## 自建 `/realtime/sd`

[本机实验网关](../gateway/README.md)已接通 Magpie 图片请求和动作回执。它只监听回环地址，没有远程鉴权和断线恢复。

1. 用支持 H.264、Opus 和 negotiated DataChannel 的 WebRTC 栈终止传输。按上述 JSON 接收 offer，返回 SDP answer 和服务端分配的会话 ID。两个 peer 建好通道 0 后，用同一个 ID 发 `session.created`。
2. 让 RTP 收包、音视频解码和命令事件分别运行。持续接收媒体，把最新可解码的屏幕帧及采集时间交给推理。追踪动作对应的帧时序，通过 `computer.command.results` 确认执行，并用动作后的画面驱动下一步。文章的 `DisplayFrameFence`、帧门控和预热 H.264 是这一段的具体线索。[用户提供的客户端架构分析](https://rainpot.github.io/blog/2026-12-15-skydive-video-stream-gui-agent-architecture/)
3. 在服务端适配模型。可以从视频选帧请求视觉模型，也可以用持续消费音视频的推理服务；两者都必须将输出转成相同的 SD 控制事件，并处理命令回执、用户接管和断线恢复。
