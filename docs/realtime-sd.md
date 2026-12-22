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

## 真机与云端互通

2026-12-15，OpenSkydive 使用本机 Codex 登录助手提供的有效 ChatGPT 会话，直连 `https://chatgpt.com/realtime/sd`。未鉴权的 POST 返回 `401 missing_authorization`。鉴权之后，OpenSkydive 发出真实 SDP offer、接收 SDP answer，在同一 WebRTC 连接上打开 DataChannel 0，收到 `session.created`，并验证其中的 `session.id` 与 HTTP answer 一致。握手验证未采集真实屏幕或麦克风。

同日在真实会话中发送 H.264 合成桌面和 `input.text.append`。官方先返回 `input.accepted`，再发 `computer.move` 和 `computer.click` 定位绿色矩形。客户端切换到只有蓝色矩形的新画面，并发 `computer.command.results`，其中成功回执包含 `command_id`、`status: "succeeded"` 和 `timestamp`。官方随后发出带更新帧 `input_video_capture_ntp_ms` 的移动和点击命令，定位到了蓝色矩形。`timestamp_ms` 曾触发 `Expected a valid computer-profile event.`。测试未执行系统鼠标动作或采集麦克风。[探针](../clients/macos/Probes/RealtimeProbe.swift)

以下为 [Mac 客户端](../clients/macos/Transport/SkydiveRealtime.swift) 的默认请求结构，其中 `<SDP offer>` 由 WebRTC peer 生成。`session.frame_telemetry` 随 `inspect` 一起声明，Windows 的 `--realtime --pattern` 和 Linux 只读端发最小请求，两项都不带。原版在某个配置开关为真时把 `timing.sleep_mode` 设为 `"elapsed_credit"`，平时为 `"relative"`。服务端是否返回逐帧用量取决于实际会话。

```json
{
  "session": {
    "type": "skydive",
    "computer": {
      "platform": "macos",
      "reasoning_effort": "medium",
      "command_extensions": ["confirm", "hangup"],
      "drawing": {"supported": ["canvas", "canvas.list", "ink", "annotations.clear"]},
      "previews": ["label_text"],
      "inspect": true,
      "timing": {
        "sleep_mode": "relative",
        "client_monotonic": true,
        "client_action_freshness": true
      },
      "keyboard": {
        "keys": ["f1","f2","f3","f4","f5","f6","f7","f8","f9","f10","f11","f12","f13","f14","f15","f16","f17","f18","f19","f20","help"],
        "symbolic_hotkeys": ["space_left","space_right"]
      }
    },
    "frame_telemetry": true
  },
  "transport": {"type": "webrtc", "dcid": 0, "sdp": "<SDP offer>"}
}
```

- **HTTP 信令**使用 `POST`、`Content-Type: application/json`、ChatGPT Bearer 鉴权和账户 ID。原版的 User-Agent 值是 `Skydive/1.0 (macOS) SkydiveEvents/1`。JSON answer 包含 `session.id` 与 `transport.{type,sdp}`。缺少 `session.type` 或 `session.computer` 的请求能收到 SDP answer，但连接上 DataChannel 之后会收到 `missing_required_parameter`。因此仅检查 HTTP 状态无法验证会话就绪。
- **媒体**通过 WebRTC SDP 协商，其中视频是 H.264，音频是 Opus。H.264 Annex B 是原版客户端的编码器字节格式，网络媒体使用 RTP。正式传屏还需要 ScreenCaptureKit、视频发送轨、屏幕时间戳和帧节拍。
- **多屏**仅在选择共享全部显示器且存在多块可用屏幕时启用。活动画面位于左上，普通缩略栏为 112 像素。编码时在 `STIME` 之后加入 `SVIEW` v1，标记活动屏、光标所在屏和全局桌面点坐标。原版启用该扩展的全部前置条件尚未确定。
- **控制**走预协商的空标签 DataChannel 0。原版 设置 negotiated、固定 ID `0` 和空标签。控制消息使用 JSON 封装。已观察的 `computer.commands` 含有 `updates` 数组，`op: "ready"` 的记录包含 `command_id`、`input_video_capture_ntp_ms` 和结构化 `command`，例如 `{"type":"computer.move","x":{"absolute":480},"y":{"absolute":337}}`。原版客户端也包含按行表达的动作 DSL，其余命令和增量事件仍需逐项验证。

## Mac 会话状态

- `input.accepted` 按 `client_event_id` 关联文本，要求 `delivery=inference_transport`，验证可选 `submission_id`，仅最新输入的回执可更新工作状态。`computer.commands` 按 `batch_seq` 去重，跳号时停止。`begin/delta` 生成文字或笔迹预览，`ready` 执行，`cancelled` 撤回。接管会释放按键和拖动、拒绝旧帧，并在后续视频帧前发 `computer.input.nack`，不包含键入文字。
- `timestamp` 和 `wait.timestamp` 使用单调时钟的相对秒数，`sleep.ms` 用毫秒。外部 H.264 编码器在 Annex B 中写入 `STIME v3` SEI，携带采集 NTP、提交与显示的相对微秒。`computer.inspect` 需要在三秒内精确匹配检查帧的 `input_video_capture_ntp_ms`。RTP 计时或相邻帧不能替代该确认。
- `memory.update` 的完整或分块更新可刷新任务摘要，多任务按 `task_id` 更新。普通连接不附带旧历史或文件，附件请求只回复不可用。接收的附件按清单、长度和散列校验。用户明确选择且同账号同端点有有效检查点时才附加 `session.history` 和 `session.state_checkpoint`。远端续接和分页仅有离线验证。
- 绘图支持本地标注、笔迹、独立画布和画布列表。正常完成的画布可从浮条重开，旧画布不接受下一会话的远端指令。`computer.confirm` 等待本次用户批准，撤回、超时或上下文失效都会停止后续操作。安全检查期间暂停后续出队，未获允许则终止。原版只读 `tool.call` 的 `call_id`，对每次调用都回复 `{"type":"tool.result.submit","call_id":…,"status":"failed","output":"Tool not declared by Skydive."}`，offer 里也没有工具声明。本实现回复相同内容，不去重、不设上限，也不调用外部工具。

## 接口来历与全双工

- OpenAI 在 2024-10-01 发布公开 Realtime API 测试版，同年 12 月加入 WebRTC，2025-08-28 正式发布 `gpt-realtime`。公开 Realtime / Live 文档使用 `api.openai.com` 的 `/v1/realtime/calls` 或 `/v1/live/sessions`，示例 DataChannel 标签是 `oai-events`。这些是相关的 WebRTC API，未找到 OpenAI 对 `/realtime/sd` 的公开接口文档或二者共用后端的证据。[首次发布](https://openai.com/index/introducing-the-realtime-api/) · [加入 WebRTC](https://openai.com/index/o1-and-new-tools-for-developers/) · [正式发布](https://openai.com/index/introducing-gpt-realtime/) · [公开 WebRTC 文档](https://developers.openai.com/api/docs/guides/realtime-webrtc)
- Skydive 于 2026-12-14 随 ChatGPT macOS 产品发布。客户端模块名为 `SkydiveTransceiver`，安装包还有 `Hyperdrive.app → Skydive.app` 的兼容软链接。`https+skydive-v1` 是客户端用来选择协议的 URI scheme，实际信令请求用 HTTPS。官方系统卡明确写明底模 GPT‑6.1 Terra。公开的 `gpt-6.1-terra` 模型 API 提供文本和图片输入，公开规格没有实时音视频接口。[发布说明](https://openai.com/index/meet-skydive/) · [系统卡](https://deploymentsafety.openai.com/gpt-6-1-terra/skydive) · [公开模型规格](https://developers.openai.com/api/docs/models/gpt-6.1-terra)
- **产品行为具有全双工交互能力。** 官方披露屏幕视频在执行动作时持续输入，语音以音频 token 流直接进入模型，模型可以在用户还在说话时点击、键入和滚动。连接上的输入媒体、输出指令和动作回执可以并行流动。这些现象并未公开 Terra 的内部解码结构、视频注入策略或音频输出路径。Moshi、MiniCPM-o 是有公开架构可参考的全双工研究。[Skydive 产品文档](https://learn.chatgpt.com/codex/features/skydive) · [Moshi](https://arxiv.org/abs/2410.00037) · [MiniCPM-o 4.5](https://arxiv.org/abs/2604.27393)

## 自建 `/realtime/sd`

[本机实验网关](../gateway/README.md)已接通 Magpie 图片请求和动作回执。它只监听回环地址，没有远程鉴权和断线恢复。

1. 用支持 H.264、Opus 和 negotiated DataChannel 的 WebRTC 栈终止传输。按上述 JSON 接收 offer，返回 SDP answer 和服务端分配的会话 ID。两个 peer 建好通道 0 后，用同一个 ID 发 `session.created`。
2. 让 RTP 收包、音视频解码和命令事件分别运行。持续接收媒体，把最新可解码的屏幕帧及采集时间交给推理。追踪动作对应的帧时序，通过 `computer.command.results` 确认执行，并用动作后的画面驱动下一步。文章的 `DisplayFrameFence`、帧门控和预热 H.264 是这一段的具体线索。[用户提供的客户端架构分析](https://rainpot.github.io/blog/2026-12-15-skydive-video-stream-gui-agent-architecture/)
3. 在服务端适配模型。可以从视频选帧请求视觉模型，也可以用持续消费音视频的推理服务；两者都必须将输出转成相同的 SD 控制事件，并处理命令回执、用户接管和断线恢复。
