# SD 客户端控制流 · v1

新入站事件先改 `src/application/mod.rs` 和 `tests/fixtures/application`。复用已有动作时，两个平台不需要再识别一次消息名。只有新增原生能力才需要扩展 `ApplicationCore` 的动作集合及两端执行器。

| 边界 | 所有者 | 输出 |
|---|---|---|
| 推理、模型格式、动作生成 | 外部 SD 服务 | SDP answer、媒体、SD 消息 |
| 协议 | `session_info`、`application/protocol` 和 `commands` | offer、端点策略、命令分类、结果消息 |
| 应用 | `application::Application` | 会话、任务、语音、执行和确认状态；有序效果 |
| 领域 | `commands`、`history`、`inspection`、`annotations`、`display`、`nack`、`ui` | 队列、检查点、定位、标注、接管与界面描述 |
| 原生会话 | 两端 `SessionController`、`EffectExecutor`、`CommandRunner` | 提供时间、权限和媒体，按顺序执行效果并上报命令结果 |
| 界面 | 两端 `ViewState` 和原生窗口 | 展示会话状态，将用户操作交给控制器 |

## 边界与所有权

`skydive_application_new` 创建独占句柄；`skydive_application_call` 每次接收一条 UTF-8 JSON 请求，返回的字符串用 `skydive_string_free` 释放。结束时调用 `skydive_application_free`。不要跨线程同时调用同一句柄。Swift 在主线程分派，C# 在 `ApplicationCore` 内串行访问，等待采集、输入和 UI 时不持有锁。Rust 不访问系统时钟、网络或平台回调。

- `{"version":1,"op":"start","voice":false}` 开启一代。`state` 只读。其余有状态事件必须带 `generation`。`server` 的 `event` 是原始 SD 对象；回调须带发起时的代次，命令回调另带 `operation`。不匹配时返回 `ignored:true`、空 `effects`，不能执行副作用。错误返回 `{"error":"…"}`，版本不匹配为 `badVersion`。
- 正常返回 `{"ok":Snapshot}`。快照含 `version`、代次、操作号、五个状态域、`effects` 和派生字段。先更新只读视图，再依次执行效果，失败即停止余下效果并清理。`effects` 操作返回动作全集，Swift 枚举穷尽匹配，C# 对未知动作抛错。
- `domain` 将 `request` 原样送到同一代的 `commands` 或 `history`，沿用领域响应 `{ok,state}` 或 `{error,…}`，过期返回 `staleSession`。历史须另传 `now`（Unix 秒）。断开后可提取检查点；只有空闲时显式 `open` 的历史可带入新一代。恢复仍按账户和完整 endpoint 校验。
- `startup`、`answer`、`endpoint`、`handshake`、`text`、`closeMessage`、`result` 和 `effects` 可用空句柄调用。`endpoint` 区分官方与自定义，不能用规范化后的 URL 推断登录范围。`text` 最多接受 8192 个 UTF-8 字节，可带 `submissionId`，写成与 `text`、`source` 平级的 `submission_id`。消息构造不发送网络请求，事件 ID 由宿主生成。能力协商走现有 `session_api::offer`，不可覆盖客户端平台和历史。
- `handshake` 接收 `expectedSessionId` 和 `event`，只需消息头，返回 `created / mismatch / closed / failure / other`，`failure` 与快照的 `serverFailure` 同形。`startup` 返回建连接的时限和响应上限；`answer` 接收 `status`（时限内没收到完整响应时为 null）、`official` 和 `body`（超过上限或不是文本时为 null），返回 `sessionId` 和 `sdp`，或 `failure`、`event`、`channelAuth`。Swift 在缓存启动消息和等待关闭时使用；两端都将 answer 的 ID 交给 `server`。两条路径共用 `protocol::classify`。绑定 `session.created` 时，缺失、空值或不匹配都拒绝，独立回放也要提供预期 ID。
- 检查帧有独立的视频流代次，Windows 编码和 UI 并行，不能持有应用锁等待帧。检查、标注、NACK 等继续使用各自的 Rust 领域接口；逐帧计算、指针运动和坐标映射仍走纯 C。独立探针可单独创建领域句柄。

## 控制权和时钟

`skydive_application_control` 与 JSON 分派共用独占 Application 句柄。输入包含当前会话代次、单调纳秒、事件数组及元素数；空数组刷新许可。过期、关闭、未知事件整批拒绝并清零输出。`control` JSON 操作用相同的转换回放三端夹具，不在逐帧或逐步路径使用。

| kind | 事实 |
|---|---|
| 1、6 | 移动、滚轮 |
| 2、3、4、5 | 键按下、键松开、按钮按下、按钮松开。`device` 和 `code` 在设备内配对，重复按下不累加 |
| 7 | 设备移除，清掉该设备的按住状态 |
| 8、9 | 编辑器聚焦、失焦 |
| 10、11 | 切屏开始、结束 |
| 12、13 | 无成对按放信息的键盘、点击类活动 |
| 14、15 | 系统确认键盘或按钮已全部松开。只清该类遗留状态；本来未按住则不改变修订号，不发 NACK |
| 16、17 | 自己的菜单打开、关闭。打开期间和聚焦一样不收命令、不提交画面，但麦克风不受影响，`focused` 不变 |

静默从事件单调时间开始。`now_ntp` 为物理接管时的 NTP 毫秒，沿用 `Freshness`，不得用静默时钟替代。上一轮按住时收到的画面不能跨过最后一次松开。会话开始预留 512 个同时按住的位置，超限后拒绝普通输入直到对应类别确认全松或断开。`quiet_until_ns` 给出最早可重验的时刻，不延迟重放已拒绝命令。

`allowed` 是普通命令的必要条件，非目标或画面的授权；入队和执行都在 Rust 内重验。`revision` 随接管、聚焦和语音暂停变化，异步动作拿开始时的修订号向最新快照调用 `skydive_control_permits`。`submit` 独立控制画面，`skydive_control_frame` 比较同一媒体时基上的采集和恢复时间。`microphone` 在语音启动或监听且编辑器未聚焦时打开。`takeover` 要求原生端让出：0 不用，1 指针、2 键盘、3 点击只让出与该活动冲突的命令（命令接口的 `yield`，见 `src/commands/scope.rs`），4 全部清理。正在执行的命令与活动冲突、聚焦编辑器、打开菜单或审核中时为 4。1 至 3 不取消正在执行的命令，也不改变它持有的修订号。`allowed` 和 `quiet_until_ns` 按正在执行的命令的作用域计算，空闲时按最严的范围，入队时按每条命令各自的作用域判断。在没有新工作时连续活动只更新修订、静默和帧截止。`record` 是最后一个需要登记的 NACK 类别（0 无、1 指针、2 键盘、3 点击）。需要按类发送 NACK 时每次传一个事件，不合并不同类别或时刻。无待处理边界时通过 `skydive_nack_active` 跳过逐帧 JSON。

`skydive_control_panel` 决定点托盘、点小浮窗、点浮条外面、按打开快捷键、点 × 和在输入框按一次 Esc 的结果。`focused` 表示键盘焦点在浮条里，`hasDraft` 表示输入框有文字。`keepSession` 是设置 `skydive.keepSessionWhenComposerHidden`（默认关）：打开后会话运行时点 × 或托盘只隐藏，不停止。返回 `hintClose` 时两端让 × 出现并弹动，曲线和显示时间由 `skydive_composer_close_hint` 给出；`clearDraft` 清空输入框并可撤销；`leaveInput` 把键盘焦点还给之前的应用，浮条和会话都不变。一秒内两次 Esc 停止会话由 `skydive_ui_call` 的 `escape` 判断，主机传入 `active`（会话是否在运行）、`composing`（输入法是否在组字）、`at` 和上次返回的 `previous`，没有会话时不计数，组字中的 Esc 不计数并清掉上一次。“点在外面”由原生端判定：Mac 用全局左键按下，Windows 用离开应用，或在自己的窗口之外按下物理左键、轻点触控板，松开后生效。规则表在 `tests/fixtures/panel/panel.json`，三处回放都遍历全部状态组合，并要求每个组合恰好命中一条规则。模型的指针操作投递前，两端把目标是否落在自己的浮条、小浮窗或状态气泡上（`over`）交给 `skydive_control_clearance`。`contact` 为 0 移动、1 点击或滚动、2 拖动或按住移动。返回 `passThrough` 时这些窗口改为鼠标穿透再投递，位置、草稿和会话都不变；返回 `refuse` 时拒绝。没有按键按住且 `skydive_control_clearance_ended` 为真时恢复。规则表在 `tests/fixtures/clearance/clearance.json`。

指针归还由 `pointer_return_ms` 和 `skydive_control_handback` 决定，不影响用户交回控制权的时间。归还时不看指针是否偏离模型落点：只要指针还在模型的屏幕里，就回到用户原来的位置；读不到指针、用户原来的屏幕不在了或指针已经离开模型的屏幕时留在原地。

## 允许的状态转换

| 输入 | 前置状态 | 变化与有序输出 |
|---|---|---|
| `start` | idle | generation + 1，connecting，语音 starting 或 off。重复启动报错 |
| `server: session.created` | connecting | ready，starting → listening；`bind → observe → history → ready`。拒绝空 ID、重复创建和绑定不匹配 |
| `submit` | ready | `id` 是已发送文本的事件 ID；登记回执后进入 submitting。若语音暂停先恢复并发 `resume`，不解除用户接管 |
| `input` | ready | `activity` 为 `pointer`、`keyboard` 或 `click`；使活动操作失效并发 `takeover`，审核待确认时忽略指针移动。宿主通过共享命令 core 中断当前批次、跳过旧队列、释放输入并清除指针/检查状态；视频继续提交 |
| `server: input.accepted` | ready | 最新、首次且有效的确认才进入 working 并发 `receipt` |
| `server: computer.commands` | ready | 按 batch_seq 去重；新批发 `commands`，跳号报错。平台提供帧归属、焦点状态和归一化的物理输入事件；`commands::api` 决定撤回、预览、拒绝和入队，`input` dispatch 决定接管效果 |
| `server: computer.safety.*` | ready | 更新未完成检查集合，发 `safety`。非 allowed 完成进入 closing，返回失败文案键 `safetyFailure` 和可直接显示的 `safetyNotice`，后者带上 `explanation` 里 `Action:`、`Reason:` 两行的内容 |
| `server: computer.inspect.started / telemetry.frame / computer.label.updated` | ready | 分别发 `inspect / inspect / label` |
| `server: memory.update / memory.attachment.* / memory.history.request` | ready | 已知更新和附件分块、不可用发 `tasks`，历史请求发 `historyRequest` |
| `execute` | ready、执行 idle、无检查 | operation + 1，executing；确认 pending |
| `performed` | executing、操作号匹配 | 据持键、路由、任务完成和队列计算 `finishTask`、`markFrame`；需要等帧且无后续命令才进入 awaitingFrame |
| `complete / interrupt` | executing 或 awaitingFrame | 回到执行 idle，完成确认转 resolved，中断清除确认。同步用户接管可不传操作号。已投递的输入在等帧时中断仍使用原完成时刻 |
| `stop` | connecting 或 ready | 文字和语音都一样：清待确认输入、活动执行与审核，进入 closing，发 `disconnect` |
| `mute` | connecting、waiting 或 ready，语音 listening 或 muted | 在静音和取消静音间切换。只动麦克风，连接、任务和执行不变。ready 时发 `microphone` 和提示音；waiting 和重放的连接只改状态，连上后按它开关麦克风 |
| `finish` | ready | 清输入回执；文字、挂断或审核中断进入 closing 并发 `disconnect`；否则保留语音和静音状态，任务 idle |
| `server: error`，不结束会话的 | ready | 状态不变，只有 `observe`，附带 `serverFailure`。不交给历史模块，它收到 `error` 会关闭 |
| `server: session.closed / error` | connecting 或 ready | closing，`preserve → observe → history → closed / failure`。关闭原因和 `error` 对象留给本连接的 `lost` 分类 |
| `lost` | connecting、ready 或 closing，且不是主动结束 | 按[断线重连](#断线重连)分类。可重连且还有事可续时进入 waiting，次数 + 1，发 `wait`；否则进入 closing，语音关闭，发 `lost` |
| `tick` | waiting | 更新倒计时。到点且宿主没在编辑时代次 + 1，进入 connecting，发 `reconnect`；编辑中则保持 waiting 并标记等待启动器 |
| `stop` | waiting | 取消重连，次数和关闭原因清零，进入 closing，发 `disconnect`。提示音同连接中的 Stop |
| `stop`、断开型 `finish` | closing | 记为主动结束，发 `disconnect`，不播提示音。重复的 `stop` 忽略 |
| `disconnect` | 当前代次 | 清空命令、信息、活动状态和重连状态，回到 idle。历史由宿主保存后关闭 |

普通服务端消息先 `observe → history`，再执行表中专用效果；未知消息不产生额外动作。`observe` 的 `reply` 来自会话域。连接建立前除了创建、关闭和错误都拒绝。当前代次 `server` 处理出错时只返回错误，立即转入 closing 并使活动操作失效；宿主清理后调用 `disconnect`。关闭后不再分派消息或接受任务。

每个快照都带 `voiceCue`，没有提示音时为 null。值为 `sound`（`start` 或 `end`）和 `microphoneDelay`（秒）。连接就绪和取消静音给开始音，静音和由用户或任务结束的语音会话给结束音。`disconnect` 可带 `source`，用来区分用户停止和故障，故障、未知来源和已进入 closing 的会话不给提示音。宿主先处理提示音，再执行其他动作；麦克风在开始音之后等 `microphoneDelay` 才打开。规则在 `src/application/cue.rs`，夹具为 `tests/fixtures/application/voice-cues.json`。

## 断线重连

规则在 `src/application/reconnect.rs`。夹具为 `tests/fixtures/application/reconnect-*.json`。core 不读时钟、不取随机数：宿主传入单调纳秒 `nowNs` 和 [0, 1] 内的 `jitter`。客户端接线之前，两端对 `wait`、`reconnect`、`lost` 不做任何事，旧的断线流程不变。

- `start` 可带 `official`、`reconnectReasons`（允许重连的 `session.closed` 原因，默认空，即不因关闭重连）和 `resendText`（默认 false），以及与 `submit` 相同的 `text`、`submissionId`、`fromVoice`，让首次连接也有进行中的提交。`official` 决定 3 次上限和抖动，不带时 `start` 照常可用，但之后的 `lost` 返回 `unknownEndpoint`。`start` 是不重放的连接，次数归零。
- `submit` 可带 `text`、`submissionId`、`fromVoice`，core 保存为进行中的提交。每次 `submit` 都替换上一条，三项都不带时清空。`finish` 和断开也清除它。
- 一个连接只结束一次。主动结束（`stop`、断开型的 `finish`、安全检查失败，connecting、ready、closing、waiting 中都算），以及 `lost` 得出终止、交回、次数用完或建连接前停止，都让连接进入内部的「已结束」状态，快照里仍显示 `closing`。之后的 `lost`、`stop`、`finish`、`tick` 和服务端事件都返回 `ignored`，不再发第二次 `disconnect` 或 `lost`；`disconnect` 照常回到 idle。服务端关闭或报错后的 closing 还没有分类，第一次 `stop` 发 `disconnect`，不播提示音；不断开的 `finish` 只结束任务，不算主动结束。
- core 从 `server` 事件记下本连接的 `session.closed` 原因和最后一个参与分类的 `error`，宿主不再转述。HTTP 阶段的启动错误也以 `error` 事件经 `server` 交给 core。
- `lost` 的 `cause` 只有两种：`{kind:"transport"}`（传输断开，包括服务端关闭或报错之后的通道关闭）和 `{kind:"local",category}`。`category` 取 `cancelled`、`localDisplay`、`commandSetup`、`inputRelease`、`capturePermission`、`screenshotScale`、`authorization`、`authUnavailable`、`credentials`、`channelAuth`、`microphoneStart`，其他值按默认规则重连。`transport` 先看已保存的错误，再看关闭原因，都没有时可重连；`local` 不看它们。另带 `nowNs`、`jitter`（官方地址必填）和可选的 `editing`、`preparing`。`preparing` 表示失败发生在建连接之前的授权或用量准入：首次连接直接放弃，重放连接只有 `credentials`、`authUnavailable` 再排一次。
- `tick` 带 `nowNs` 和 `editing`。宿主在快照的 `nextTickNs` 调用（倒计时变化或到点的时刻，等启动器时每 100 ms），直到发出 `reconnect` 或被取消。
- `complete` 带 `status:"succeeded"` 时次数归零。只连上不归零。
- waiting 期间 `control` 拒绝，`microphone` 因此为 0。重放的连接在 `session.created` 之前 `microphone` 也为 0。开始音只在本代之前没播过时播放。断线前或断线期间静音，连上后仍为静音。
- 只有语音时 core 建一个占位提交；判断「只有语音」时占位提交不算任务，所以每次断线都按编辑状态决定。

快照的 `reconnect` 字段：

| 字段 | 含义 |
|---|---|
| `outcome` | 只在本次 `lost` 或放弃时出现：`reconnect`、`terminal` 或 `handback`。`handback` 表示因账号或服务问题或打字任务重试次数耗尽而交回控制权 |
| `exhausted` | 本次是否因次数用完而放弃，用来区分同为 `handback` 的两种来源 |
| `attempts`、`limit` | 已排的次数；官方地址上限 3，自定义地址或未声明时为 null |
| `delay`、`countdown`、`launcher`、`note` | waiting 时的延迟秒数、倒计时、是否在等启动器，以及界面文字 `Reconnecting in N s…` 或 `Reconnect waiting for the launcher` |
| `deadlineNs`、`nextTickNs` | waiting 时到点的单调纳秒，以及宿主下一次应调用 `tick` 的时刻 |
| `closeReason`、`failure` | 已记录的失败原因 `disconnected` 或 `connectionFailed` |
| `notice` | 放弃时的文字：`Connection lost` 或 `Couldn’t connect to Skydive`；分类判为终止时为 null，宿主沿用服务端错误的提示 |
| `replaying`、`replay` | 当前连接是否为重放；进行中的提交 `submissionId`、`text`、`fromVoice`、`placeholder`（只有语音时 core 建的占位提交为 true，真实的语音提交为 false），以及 `resendText`（宿主启用且有文字时为 true，表示这次重连需要重发文字） |

因错误或断线结束、不再重连时，快照的 `ending` 给出两项，其他时候为 null：`keepsPending` 为真时待发文字留给下一个会话，宿主给任务库的 `end` 传 `keepPending`，留在库里的文字不再放回输入框；`returnedText` 是用量上限时要放回的原文，输入框为空才放。

## 命令与领域边界

- `commands.captures` 和 `execute` 共用 `needsFrame`、`requireRecordedFrame`。平台报告帧是否仍属于当前流。审核后须重新检查画面、几何和指针；`reviewPermits` 只判断已批准像素允许的命令，不授予新的许可。
- `commands.apply` 的 `gate` 可带 `reviewing`、`reviewed`、`inspectionID`。核心更新预览，再返回撤回命令、取消审核、批准失效、检查撤回和活动中断等结果；平台不得再扫描原始更新作决定。`displayIntent` 将命令和当前指针转为路由参数，实际命中仍走纯 C `skydive_display_route`。
- `inspection.receive` 只接收带时间戳的检查事件。队列等待检查帧时用 `inspection.receiveUpdate` 交入完整 ready 更新 `update` 和 `frame`，沿用 `geometry` 复核尺寸、编码和时间。切屏以新采集源首个通过代次及帧登记的回调为准。
- `history.receiveBound` 使用同一 ID 规则，返回 `replies` 和 `closed`；独立历史句柄未绑定时也不得接收创建事件。`history.encodeReply` 在需要发送已序列化字符串时校验历史回包类型和 64 KiB 限制。普通 `receive` 的数组契约不变。

## 验证

`cargo test --features c-reference`、`--mac-probe`、`tests/WindowsSession` 回放同一组 JSON。`server` 步骤带 `now` 时，回放按宿主的做法，只在 `effects` 含 `history` 时把事件交给历史模块。`tests/NativeCommands` 与 `tests/NativeSession` 检查异步执行及合成 WebRTC。`node tools/architecture-check.mjs` 在构建时检查入口，`bash tools/equivalence-check.sh` 对照输入轨迹。
