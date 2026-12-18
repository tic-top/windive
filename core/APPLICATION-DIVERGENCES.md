# SD Application：行为取舍与互通验收

原版证据优先；没有原版记录时以重构前的 Swift 为准。下表 `A`、`S`、`W`、`C`、`N` 的行号固定在 SD-only 基线，分别指 `Sources/OpenSkydive/OpenSkydiveApp.swift`、`Sources/OpenSkydive/SkydiveRealtime.swift`、`Windows/Realtime.cs`、`Windows/RealtimeControls.cs`、`Windows/NativeCommands.cs`。macOS baseline 是原版字段证据；`:288–291` 是历史客户端观察，不能据此推断原版重发、超时或掉线恢复策略。

## 两端行为对照

控制权更新以 原版输入及媒体路径 为准，以下表格中的 Windows 独立 Pause 是迁移前行为，现已移除。原版已证实三类默认静默为零、NACK 关闭边界和编辑器聚焦时音视频受限。普通键持续按住的阻止策略、审核时只移动指针不中断、托盘与小浮窗的不同作用仍以 Swift 为准。指针归还的 350 ms 和单轴 1 点容差不是原版常量。AppKit 普通事件合并设备号，Windows 使用原始设备号。音频由原生 WebRTC 发送开关执行，未验证逐采样 PTS 与原版一致。

| 场景 | 重构前的差异与证据 | Application v1 的取舍 |
|---|---|---|
| 选择服务 | Mac 默认官方地址，Windows 未指定网关时不能发起会话（S:6–21，W:159–167）。 | 两端默认 `https://chatgpt.com/realtime/sd`，`SKYDIVE_SIGNAL` 覆盖完整地址。仅空配置或与官方地址字面完全相同的值标为官方；自定义地址限 HTTPS 或回环 HTTP，不携带官方登录信息。非法配置不回退。这是产品约束，不是原版推断。 |
| 准备与绑定 | Mac 在连接时核对 answer 和通道 ID，等首帧后订阅缓存事件；Windows 先绑定历史，再发布 ready，等首帧才发任务（S:245–254，A:350–370，W:483–496,523–545；`realtime-sd.md:29,61`）。 | `session.created` 只允许一次，按 `bind → observe → history → ready` 顺序执行。核心在 `handshake` 或 `server` 核对 HTTP answer 的会话 ID；不能把连接建立当作已验证。首帧到达顺序由平台决定，失效帧不能用于执行输入。 |
| 无效与未知消息 | Swift 的会话分派看似容忍缺少 `type`，实际在数据通道入口已经拒绝；Windows 也要求该字段（S:424–435，A:419–425,510，W:520–523）。 | 缺少字符串 `type` 是协议错误。已就绪时，未知字符串类型仅走观察和历史处理，不产生专用动作。`SESSION-DIVERGENCES.md` 所列忽略规则针对独立的 `SessionInfo`，不是整个传输入口。 |
| 文字与确认 | 两端跟踪最近输入，Swift 更新 `working`，Windows 另维护 `voiceWorking`（A:204–215,473–474，W:475–480,566–572；macOS baseline）。 | `submit` 是提交中，不是服务端已确认。复用 `commands::Receipts` 校验 `delivery`、`client_event_id`、可选 `submission_id`。只由最新、首次匹配且未暂停的确认产生 `receipt`；执行命令也可进入工作中。 |
| 暂停、接管、结束 | Swift 语音 Stop 暂停；普通物理接管中断在途输入但保持视频；Windows 显式 Pause 仍是独立 UI 操作（A:124–145,278–300,514–538，C:268–290，N:400–418）。 | core `input` dispatch 在物理接管时使操作失效并返回 `takeover`，两端执行同一清理动作。连接中 Stop 或非语音 Stop 断开；监听中 Stop 清确认、停执行并发 `pause`。恢复或追加文字可发 `resume`。正常任务结束保留语音；挂断或审核中断则断开。 |
| 批次、预览、审核 | 原版区分 `begin/delta/ready/cancelled`；重构前两端已有队列和检查处理（macOS baseline，A:429–472,484–498,684–725，N:246–305）。 | `commands`、`safety` 分派到已有命令域；不另建去重表或预览队列。`execute` 只开启一个操作；确认进入 `pending`，完成转 `resolved`，中断清除。`resolved` 仅表示操作结束，不是批准新目标的许可。 |
| 等待新帧与取消 | Swift 的 `release` 直接回执，Windows 曾等待新帧；已执行、等待帧时被接管，Swift 保留完成时间，Windows 可能报跳过（A:581–587,611–638,646–677，N:318–352,400–418）。 | `protocol::command` 统一动作类别、指针归还、目标释放和需要等帧的输入类别。`release` 不额外等帧。动作已完成时沿用完成时刻；不能把中断等帧说成撤销已投递的输入。平台提供真实的帧、持键及路由结果。 |
| 回执 | 两端分别拼 JSON；Mac 官方合成实测接受 `timestamp` 而非 `timestamp_ms`（A:766–777，N:428–438，`realtime-sd.md:31`）。 | `result` 每次生成一条 `computer.command.results`，含 `held_modifiers`；成功带相对秒时间和可选输出，其余状态带非空 `code`。事件 ID、时钟和发送仍由平台提供。 |
| 历史与关闭 | 两端先保存可恢复数据，随后观察、更新历史、清理；Windows 仅对 `memory.update` 主动刷新任务列表（A:188–202,419–425,477–481,785–831，W:166–171,529–533,573–580）。 | 终止事件先 `preserve`，再 `observe → history`，最后 `closed` 或 `failure`。分块附件也可刷新任务。恢复仍须判断账户和完整端点、选择与撤销状态；不自动重连。详见 `HISTORY-DIVERGENCES.md`。 |
| 迟到的异步结果 | Mac 校验 peer 身份和取消状态，Windows 靠窗口及取消令牌（A:350–382,405–413,646–647，W:411–448,583–585）。 | 新会话递增 `generation`，同一会话按 `operation` 区分执行。旧代次事件和旧操作完成不产生动作，旧代次域调用返回 `staleSession`。平台仍须在执行异步副作用前核对当前资源。 |

## 适配器边界补充

服务错误：已知 `error.code/message/type` 字段，没有证据证明可自动重试或重放。保持 `preserve → observe → history → failure`，当前会话仍然关闭。`serverFailure` 是仅随这次事件返回的诊断信息，`notice` 用于本地提示，日志仅使用白名单内的 `logCode/logType`。`reconnectVoice` 是本项目的界面快捷入口，不是协议动作：只在已就绪、正在监听且服务暂不可用时提示。用户点击后走现有麦克风启动流程，既不重发文字或动作，也不替用户选择历史恢复。见 `tests/fixtures/application/server-failure.json`。

临时错误分类是本地策略，不是原版错误码表。缺少具体错误码时仅匹配实测界面原文 `The service is temporarily unavailable. Please try again shortly.`，不能据此推断 HTTP 状态码。Windows 重新创建窗口时保留所选屏幕，选屏失效则不启动；Mac 不重建窗口，沿用现有采集选择。

以下行号固定在统一控制层基线。

| 场景 | 依据与取舍 |
|---|---|
| 消息构造 | `SkydiveRealtime.swift:268,277,389–391`、`Windows/Realtime.cs:431,479–517`。以 Swift 文字上限为准，发送成功才通过 `submit` 登记 ID。`Windows/RealtimeHistory.cs:211–257` 的独立绑定和回包白名单移入历史域。 |
| 命令批次 | `OpenSkydiveApp.swift:442–481`、`Windows/NativeCommands.cs:107–116,206–239`。保留严格帧归属，把是否需要帧、能否保留预览、是否撤回审核或检查交给已有命令域。审核目标许可详见 `COMMANDS-DIVERGENCES.md`。 |
| 跨屏 | `RealtimeEvents.swift:32–61`、`Windows/Realtime.cs:728–810,918–952`。按 Swift 规则，未知指针不能推算相对位置，显式 null 不是左键。切换期间只等新源有效帧，不用旧源健康度判定失败。 |
| 暂停 | `RealtimeScreenCapture.swift:148–161`、`Windows/Realtime.cs:599–613,903–923`。语音停止或浮条聚焦时暂停画面提交；恢复后拒绝旧帧。语音恢复不代替用户恢复物理共享。 |
| 检查 | `RealtimeInspection.swift:503–516`、`Windows/RealtimeInspection.cs:391–416`。Windows 在命令等待检查完成时提前观察 ready；要求完整命令、已编码的精确时间戳和同一画面几何，不接受仅带 op 与时间戳的残缺更新。 |

## 本地验证的范围

- `tests/fixtures/application/protocol.json` 对照端点与四类回执，`session.json` 对照文字确认、重复事件、关闭和跨代次回调，`voice.json` 对照暂停、恢复、审核、等帧中断及迟到完成。夹具比较声明的快照字段和有序动作，不代表实际平台已经执行动作。
- `dispatch.json` 覆盖安全检查阻塞、已路由动作、持键与结束条件。Rust、Swift 和 C# 用同一组文件独立回放。架构检查能拦截旧入口中的原始事件分派，不能证明原生层不存在其他业务判断。
- `Tests/NativeSession/Program.cs:6–81` 在 macOS 上用 .NET、两个本机 WebRTC 对端、合成 H.264 和模拟指针验证了绿蓝目标、STIME、四条有序回执（`Windows/NativeTest.cs:32,70–81,100–118`）。它不启动 Windows UI、硬编或 HTTP 信令，不使用真实桌面、系统输入或麦克风。
- `failure.json` 用无效 `tool.call` 检查会话关闭、拒绝继续提交、迟到操作和重启。有效的 `tool.call` 不论重复与否、数量多少都回复失败且不关闭会话，与原版一致（macOS baseline 的 `tool.result.submit` 行；Rust 单测 `tool_calls_never_close_the_session`）。暂停后再次停止仍保持连接（A:278–290），不重复取消已停止的输入。

## Windows 官方互通：未验证

Windows 与 Mac 一样，经 Codex 登录助手（`codex app-server` 的 `getAuthStatus`）取得 ChatGPT 会话，只发给官方端点；不读取任何凭据文件。用户决定（2026-12-16）：官方端点收到 Mac 的 `platform` 和 User-Agent（`core/SESSION-DIVERGENCES.md`）。自定义服务仍收到 Windows 平台标识，不会收到 ChatGPT 凭据。`realtime-sd.md:29–31` 是历史 **Mac** 官方测试，Windows 的官方结果要在 Windows 实机上验收。

| 阶段 | 本次本地合成证据 | Windows 官方结果 |
|---|---|---|
| 授权 | 回环不需要登录 | 未测：须在已登录 Codex 的 Windows 上取得会话 |
| 信令 | 进程内交换 SDP，未向官方发送 HTTP 请求 | 未测：须拿到官方对 Windows 原生 SDP 的 answer |
| 数据通道 | 本地对端发送 `session.created` | 未测：须在通道 0 核对官方 answer 的会话 ID |
| 视频 | 本机解码合成 H.264 并提取 STIME | 未测：须确认官方接收 Windows 合成画面 |
| 控制 | 模拟执行两轮移动和点击 | 未测：须由官方下发命令，仍只用模拟执行器 |
| 回执 | 本地对端校验四条成功回执 | 未测：须确认官方接受回执并推进下一轮 |
| 语音 | `Tests/NativePeer` 在本机回环验证双向合成 Opus、48 kHz、音量、暂停和恢复 | 未测：须验证官方合成音频链路 |

Windows 实机合成验证结果单列在对应 PR 的评论。Windows 回环成绩、Mac 上的 .NET 测试和状态夹具均不能替代官方互通验收。
