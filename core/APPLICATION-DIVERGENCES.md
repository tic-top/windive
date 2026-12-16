# SD Application：行为取舍与互通验收

以重构前的 Swift 客户端为准。下表说明重构前两端的差异和 Application v1 的取舍；文件名指 `Sources/OpenSkydive/OpenSkydiveApp.swift`、`Sources/OpenSkydive/SkydiveRealtime.swift`、`Windows/Realtime.cs`、`Windows/RealtimeControls.cs`、`Windows/NativeCommands.cs`。

## 两端行为对照

| 场景 | 重构前的差异 | Application v1 的取舍 |
|---|---|---|
| 选择服务 | Mac 默认官方地址，Windows 未指定网关时不能发起会话。 | 两端默认 `https://chatgpt.com/realtime/sd`，`SKYDIVE_SIGNAL` 覆盖完整地址。仅空配置或与官方地址字面完全相同的值标为官方；自定义地址限 HTTPS 或回环 HTTP，不携带官方登录信息。非法配置不回退。这是产品约束。 |
| 准备与绑定 | Mac 在连接时核对 answer 和通道 ID，等首帧后订阅缓存事件；Windows 先绑定历史，再发布 ready，等首帧才发任务。 | `session.created` 只允许一次，按 `bind → observe → history → ready` 顺序执行。核心在 `handshake` 或 `server` 核对 HTTP answer 的会话 ID；不能把连接建立当作已验证。首帧到达顺序由平台决定，失效帧不能用于执行输入。 |
| 无效与未知消息 | Swift 的会话分派看似容忍缺少 `type`，实际在数据通道入口已经拒绝；Windows 也要求该字段。 | 缺少字符串 `type` 是协议错误。已就绪时，未知字符串类型仅走观察和历史处理，不产生专用动作。`SESSION-DIVERGENCES.md` 所列忽略规则针对独立的 `SessionInfo`，不是整个传输入口。 |
| 文字与确认 | 两端跟踪最近输入，Swift 更新 `working`，Windows 另维护 `voiceWorking`。 | `submit` 是提交中，不是服务端已确认。复用 `commands::Receipts` 校验 `delivery`、`client_event_id`、可选 `submission_id`。只由最新、首次匹配且未暂停的确认产生 `receipt`；执行命令也可进入工作中。 |
| 暂停、接管、结束 | Swift 语音 Stop 暂停，普通物理接管使在途输入失效；Windows 另有共享暂停。 | 连接中 Stop 或非语音 Stop 断开；监听中 Stop 清确认、停执行并发 `pause`。恢复或追加文字可发 `resume`。正常任务结束保留语音；挂断或审核中断则断开。系统共享暂停与语音暂停不是同一件事，见 `SESSION-DIVERGENCES.md` 的 NACK 对照。 |
| 批次、预览、审核 | 服务端区分 `begin/delta/ready/cancelled`；重构前两端已有队列和检查处理。 | `commands`、`safety` 分派到已有命令域；不另建去重表或预览队列。`execute` 只开启一个操作；确认进入 `pending`，完成转 `resolved`，中断清除。`resolved` 仅表示操作结束，不是批准新目标的许可。 |
| 等待新帧与取消 | Swift 的 `release` 直接回执，Windows 曾等待新帧；已执行、等待帧时被接管，Swift 保留完成时间，Windows 可能报跳过。 | `protocol::command` 统一动作类别、指针归还、目标释放和需要等帧的输入类别。`release` 不额外等帧。动作已完成时沿用完成时刻；不能把中断等帧说成撤销已投递的输入。平台提供真实的帧、持键及路由结果。 |
| 回执 | 两端分别拼 JSON；Mac 用 `timestamp`，不用 `timestamp_ms`。 | `result` 每次生成一条 `computer.command.results`，含 `held_modifiers`；成功带相对秒时间和可选输出，其余状态带非空 `code`。事件 ID、时钟和发送仍由平台提供。 |
| 历史与关闭 | 两端先保存可恢复数据，随后观察、更新历史、清理；Windows 仅对 `memory.update` 主动刷新任务列表。 | 终止事件先 `preserve`，再 `observe → history`，最后 `closed` 或 `failure`。分块附件也可刷新任务。恢复仍须判断账户和完整端点、选择与撤销状态；不自动重连。详见 `HISTORY-DIVERGENCES.md`。 |
| 迟到的异步结果 | Mac 校验 peer 身份和取消状态，Windows 靠窗口及取消令牌。 | 新会话递增 `generation`，同一会话按 `operation` 区分执行。旧代次事件和旧操作完成不产生动作，旧代次域调用返回 `staleSession`。平台仍须在执行异步副作用前核对当前资源。 |

## 适配器边界补充

| 场景 | 取舍 |
|---|---|
| 消息构造 | `SkydiveRealtime.swift`、`Windows/Realtime.cs`。以 Swift 文字上限为准，发送成功才通过 `submit` 登记 ID。`Windows/RealtimeHistory.cs` 原有的独立绑定和回包白名单移入历史域。 |
| 命令批次 | `OpenSkydiveApp.swift`、`Windows/NativeCommands.cs`。保留严格帧归属，把是否需要帧、能否保留预览、是否撤回审核或检查交给已有命令域。审核目标许可详见 `COMMANDS-DIVERGENCES.md`。 |
| 跨屏 | `RealtimeEvents.swift`、`Windows/Realtime.cs`。按 Swift 规则，未知指针不能推算相对位置，显式 null 不是左键。切换期间只等新源有效帧，不用旧源健康度判定失败。 |
| 暂停 | `RealtimeScreenCapture.swift`、`Windows/Realtime.cs`。语音停止或浮条聚焦时暂停画面提交；恢复后拒绝旧帧。语音恢复不代替用户恢复物理共享。 |
| 检查 | `RealtimeInspection.swift`、`Windows/RealtimeInspection.cs`。Windows 在命令等待检查完成时提前观察 ready；要求完整命令、已编码的精确时间戳和同一画面几何，不接受仅带 op 与时间戳的残缺更新。 |

## 本地验证的范围

- `tests/fixtures/application/protocol.json` 对照端点与四类回执，`session.json` 对照文字确认、重复事件、关闭和跨代次回调，`voice.json` 对照暂停、恢复、审核、等帧中断及迟到完成。夹具比较声明的快照字段和有序动作，不代表实际平台已经执行动作。
- `dispatch.json` 覆盖安全检查阻塞、已路由动作、持键与结束条件。Rust、Swift 和 C# 用同一组文件独立回放。架构检查能拦截旧入口中的原始事件分派，不能证明原生层不存在其他业务判断。
- `Tests/NativeSession` 在 macOS 上用 .NET、两个本机 WebRTC 对端、合成 H.264 和模拟指针验证了绿蓝目标、STIME、四条有序回执（`Windows/NativeTest.cs`）。它不启动 Windows UI、硬编或 HTTP 信令，不使用真实桌面、系统输入或麦克风。
- `failure.json` 用无效 `tool.call` 检查会话关闭、拒绝继续提交、迟到操作和重启。工具数上限由 Rust 单测逐条触发，不是 `session.created` 的字段限制。暂停后再次停止仍保持连接，不重复取消已停止的输入。

## Windows 与官方服务互通：未验证

Windows 与 Mac 一样，经 Codex 登录助手（`codex app-server` 的 `getAuthStatus`）取得 ChatGPT 会话，只发给官方端点；不读取任何凭据文件。用户决定（2026-12-16）：官方端点收到 Mac 的 `platform` 和 User-Agent（`core/SESSION-DIVERGENCES.md`）。自定义服务仍收到 Windows 平台标识，不会收到 ChatGPT 凭据。Windows 与官方服务的互通要在 Windows 实机上验收。

| 阶段 | 本地合成测试 | Windows 与官方服务 |
|---|---|---|
| 授权 | 回环不需要登录 | 未测：须在已登录 Codex 的 Windows 上取得会话 |
| 信令 | 进程内交换 SDP，未向官方发送 HTTP 请求 | 未测：须拿到官方对 Windows 原生 SDP 的 answer |
| 数据通道 | 本地对端发送 `session.created` | 未测：须在通道 0 核对官方 answer 的会话 ID |
| 视频 | 本机解码合成 H.264 并提取 STIME | 未测：须确认官方接收 Windows 合成画面 |
| 控制 | 模拟执行两轮移动和点击 | 未测：须由官方下发命令，仍只用模拟执行器 |
| 回执 | 本地对端校验四条成功回执 | 未测：须确认官方接受回执并推进下一轮 |
| 语音 | `Tests/NativePeer` 在本机回环验证双向合成 Opus、48 kHz、音量、暂停和恢复 | 未测：须验证官方合成音频链路 |

Windows 实机合成验证结果单列在对应 PR 的评论。Windows 回环成绩、Mac 上的 .NET 测试和状态夹具均不能替代与官方服务的互通验收。
