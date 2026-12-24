# 本机 SD 网关

服务在 `127.0.0.1:8790/realtime/sd` 接收 OpenSkydive 的 WebRTC 会话，默认用 Magpie 的 `genai/gpt-6.1-terra` 看截图。仅限可信本机环境，未实现远程鉴权和官方安全审核。不要暴露端口或用敏感任务测试。

## 启动

在仓库根目录运行。使用 `uv` 和 Python 3.12，锁文件使用官方 PyPI。默认语音模式还需要 Node.js，首次使用请按下文安装识别模型。仅用文字时可以跳过 npm 安装并在启动命令前加 `SD_ASR=off`。

```bash
npm ci --prefix gateway --ignore-scripts
uv run --directory gateway --frozen python server.py
```

如果网络无法访问 `files.pythonhosted.org`，可指定可信镜像，按锁文件中的版本和哈希安装。将 `UV_DEFAULT_INDEX` 设置为镜像的 `/simple` 地址，随后在仓库根目录执行以下命令。`--frozen` 本身仍使用锁文件中的原始下载地址。

```bash
(
  set -eo pipefail
  cd gateway
  : "${UV_DEFAULT_INDEX:?请设置可访问的 PyPI 镜像地址}"
  test -d .venv || uv venv --python 3.12
  uv export --frozen --no-emit-project --format requirements.txt | uv pip sync --require-hashes -
  uv run --frozen --offline python server.py
)
```

另开终端，在仓库根目录运行合成图探针。它只模拟输入，不操作真实桌面。

```bash
export SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd
app=dist/OpenSkydive.app/Contents/MacOS/OpenSkydive
"$app" --anonymous --realtime-probe --test-pattern --resize-pattern --latency-metrics
```

在相同终端运行 `"$app"` 可启动连接本机网关的 Mac 客户端，双击 Esc 停止任务。网关以 Ctrl+C 停止。`SD_CHAT_URL` 默认是 `http://127.0.0.1:3425/v1/chat/completions`，`SD_MODEL` 可以改成其他视觉模型。截图、任务、转写文字及最近动作会由 Magpie 转发到模型服务，上游可能收费。

## SGLang Streaming Session 后端

将 `SD_BACKEND=sglang` 与 `SD_SGLANG_URL`（默认 `http://127.0.0.1:30000`）一起设置，可切换为常驻增量 KV-Cache 模式（`sglang_session.py`）：

```bash
SD_BACKEND=sglang SD_SGLANG_URL=http://127.0.0.1:30000 uv run --directory gateway --frozen python server.py
```

SGLang 1.0.0 需要打两个补丁，在它的源码目录运行：

```bash
patch -p1 < /path/to/gateway/patches/sglang-qwen3-omni-audio-batch.patch
patch -p1 < /path/to/gateway/patches/sglang-interrupted-reply.patch
```

- 第一个用于 Qwen3-Omni。它把同一批里各会话的声音直接拼接，长度不同就会报错并退出整个服务。
- 第二个用于打断。流式会话的回答被中止时，它会重复释放缓存，之后其他请求的答案也会变差。补丁让已写出内容的回答按正常结束处理。

保留默认的 `SGLANG_ENABLE_STRICT_MEM_CHECK_DURING_IDLE`，关掉它只会掩盖缓存错误。

- 每个 WebRTC 会话通过 `/open_session`（`streaming=True`）建立独立的 SGLang 流式会话，后续每轮仅向 `/generate` 发送增量块（显式时钟块、动作回执或 `NACK`、用户文字/语音以及最新 1 帧画面），不再重复发送 System Prompt 与历史上下文；断开时调用 `/close_session` 释放显存。
- 支持 `SVIEW v1` 多屏元数据解析、`<SILENT>` 静默等待、`computer.inspect` 高清帧请求与 `computer.inspect.started` 精确时间戳回显，以及按 `SD_CONTEXT_LIMIT`（默认 `131072`）与 `SD_CONTEXT_RESET_PERCENT`（默认 `0.8`）触发的**异步 Catch-up 无感上下文压缩**（默认开启 `SD_ASYNC_COMPACT=1`：旧会话不断流继续服务，后台另开新会话，写入由记录拼出的摘要（用户打过的字、客户端确认执行成功的动作，最多 40 行，不经模型改写），倍速 Prefill 追平后原子切流；语音指令没有文字记录，摘要里只有它引出的动作；触达硬上限或设 `SD_ASYNC_COMPACT=0` 时回退同步滚动重置）。压缩时新旧会话同时占用缓存，`SD_CONTEXT_LIMIT` 不要超过服务端 KV 缓存的一半，否则请求会一直排队。
- 通过 `SD_MODEL_PROFILE=auto` 可在建连时自动调用 SGLang `/get_model_info` 匹配模型模板与多模态占位符（内置 `qwen_vl`、`minicpm_o`、`gemma4`、`phi4mm`、`raw`）；设 `SD_COORD_MODE=norm1000` 可自动将 0–1000 归一化坐标换算为视频帧绝对像素。

## Harness 模式：任务、内存文件和历史

`SD_PROMPT_MODE=harness`（需 `SD_BACKEND=sglang`）在 `extended` 的全部桌面命令之外，再给模型一组只在网关执行的命令，让一次连接跨多个上下文窗口继续做事。`compact` 和 `extended` 的提示词、解析和行为不变，已部署的模型不用改配置。

- 任务：用下文“任务排队”的同一个任务簿（`tasks.py`），排队、`[TASKS]` 和最后一个任务结束时的 `computer.task.finish` 都照旧，只是写法不同。`request vN SUMMARY` 把用户口头提出的事记为新的 active 任务、永久编号 `taskM`，`vN` 在整个窗口内有效、换窗口失效；另有 `title TASK TITLE`、`activate TASK`、`queue TASK`、`stop TASK [success]`，`TASK` 写 `taskM`、`#M`、`M` 或本窗口的 `vN`。这些变更和桌面命令一样按顺序经 `dispatch_task` 执行，结果写进 `[HARNESS]`；`tasks …` 和 `task TASK [NOTE_LIMIT]` 只读任务簿。语音转写在这个模式下不自动建任务，由模型用 `request` 记录。
- 文件：`list`、`read`（负的 `offset` 从末尾数）、`write`、`append`、`search`（选项名开头的文字前加 `--`）和 `patch *** Begin Patch … *** End Patch`（`Add`、`Update`、`Delete`、`Move to` 与 `@@` 段）。路径限制在 `/` 内，单文件 64 KiB，合计 1 MiB，最多 512 个文件；`patch` 有一处失败就全部不改。
- 历史：每条输入、回执、回答和命令结果都记为 `session<S>/window<W>/item<NNNNNN>`，用 `history windows`、`history items` 和 `history item REF text` 查。
- 这些命令不会发给客户端。结果写进下一轮的 `[HARNESS]` 块；回答里只有服务端命令时，网关立刻再问一轮（不带画面），最多 `SD_HARNESS_LOCAL_TURNS`（默认 `6`）轮。
- 上下文压缩在这个模式下就是换窗口：窗口号加一，`vN` 失效，新会话以 `[WINDOW_RESET]` 开头，列出未完成任务的永久编号和口头摘要、全部文件路径和最近 12 条已完成的事，追平时不再重放旧画面和声音。网关因出错或重新规划重开会话时也换窗口。
- 所有数据只在网关进程内存里，连接断开即丢失，不写磁盘。

在启动网关的命令前加 `SD_BACKEND=sglang SD_PROMPT_MODE=harness` 启用，其余变量照旧。

## 命令回执簿

`receipts.py` 的 `ReceiptLedger` 按 `command_id` 记录网关下发的每条命令，每个会话一份，最多 512 条（只淘汰已有终态的，在途命令不淘汰），逐条保留发出时间、状态、失败码和输出（超过 2048 字符只留字数）。

- 只有 `succeeded` 才算确认。`skipped`、`failed`、`interrupted` 和在途命令都不算，模型时钟里的 `Confirmed commands`、压缩摘要的 `Done:` 行都来自这里，不再取模型自己写过的动作名（`history` 仍用于重复动作判断和 chat 后端）。
- 未知 ID、已有终态的重复回执、`command_id` 或 `status` 不是字符串的回执一律丢弃并计数（`rejected`），不进回执摘要，也不改变 `pending` 和 `acked`。已知 ID 带了四种之外的状态，按失败收下（`code` 缺省写 `status:<原状态>`），照旧释放 `pending` 并打断。事件缺 `command_id` 或 `status` 仍按旧规则结束会话。
- 接管 NACK 把在途命令标为 `nacked`。它们之后迟到的回执仍按第一次回执收下，因为命令可能已经执行。
- 回执的 `timestamp` 是客户端单调时钟的秒数，原点在客户端，与网关不同。Mac `CommandRunner` 和 Windows `NativeCommands` 的普通结果取的是动作执行**完成**时刻，所以记为 `completed`；Mac 的 `computer.inspect` 取的是**开始**时刻，记为 `started`；Windows 的 `computer.inspect` 在 `InspectAsync` 返回后同样取完成时刻，记为 `completed`。网关按会话的 `platform` 区分。缺失、非数字、负数或非有限的值记为未知，不会补一个。
- 网关用每条命令的“发出时间”和“收到回执时间”夹出客户端时钟与网关时钟的偏移区间（最近 16 条取交集，区间矛盾时从最新一条重来），把 `timestamp` 换算到会话秒数，并带不确定度。
- 帧时间取 STIME v3 采集时间。`CaptureClock` 用最近 60 秒内到达时间减采集时间的最小值作传输偏移，所以采集时刻不会晚于到达，误差不超过这段最小传输。没有采集时间的帧才退回到达时间，时钟里标 `(arrival time)`。
- `Round-trip time` 是最快一条命令从发出到收到回执的时间，上界：含客户端的执行。还没有回执就写 `unknown`，不再用生成耗时。有数值时标 `(upper bound)`。
- 时钟块在 `Confirmed commands` 后多一行 `Command receipts`，列最近 6 条命令的状态、完成或开始时间（`completed at` / `started at`）、发出时间和较短的输出。

## 语音

在 `extended` 和 `harness` 模式下，任务完成后模型用 `wait` 继续听。用户明确要求结束会话时，模型输出 `finish`，网关向声明支持 `hangup` 的客户端发送 `computer.hangup` 并停止处理声音。客户端不支持该扩展时，以及在 `compact` 和 JSON 模式下，`finish` 仍只发 `computer.stop`。如果回答期间收到新的文字请求或接管通知，网关会舍弃过时的结束指令。

默认用 SenseVoice 本地识别。原始音频留在本机，转写文字随截图发给 Magpie。更换模式前先停掉当前网关。

- `SD_ASR=native` 不经任何外部 ASR，直接用 PyAV 将 WebRTC Opus 实时重采样为 16 kHz 单声道 PCM 存入环形缓冲，连接期间不检测人声，也不判断是否说完：模型一空下来就取走上次之后的全部音频，静音也送，由模型决定动作或 `<SILENT>`。每次至少 80 ms（一个音频 token），最多保留 30 秒。需要 `SD_BACKEND=sglang`。收到 `audio_clear` 立即清空缓冲。
- `SD_ASR=sensevoice` 使用网关自身锁定的 `sherpa-onnx-node` 在本机转写，约每 1.5 秒更新一次中间结果。首次安装时执行下方下载命令。

```bash
(
  set -e
  mkdir -p ~/.cache/openskydive/sensevoice
  cd ~/.cache/openskydive/sensevoice
  base=https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main
  curl -fLO "$base/model.int8.onnx"
  curl -fLO "$base/tokens.txt"
  shasum -a 256 -c <<'SUM'
c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51  model.int8.onnx
f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc  tokens.txt
SUM
)
uv run --directory gateway --frozen python server.py
```

在已设置 `SKYDIVE_SIGNAL` 的终端运行 `"$app" --anonymous --realtime-probe --test-pattern --voice-pattern`。此探针只发送合成语音和画面。中间识别结果可提前触发视觉请求，修订时取消旧请求，最终转写确认后才下发动作。连续语音最多每 30 秒切段，约 800 ms 静音也会结束一段。分段可能早于语义结束。

## 会话内任务

每个输入（打字、语音识别结果、模型用 `request` 记下的口述）在会话里有一个稳定的任务编号，状态为活动、排队或完成，只存在于这个会话的内存里，断开即清，不写盘、不发往别处。`tasks.py` 是这套状态，`server.py` 只负责接线。跨连接续接和长期记忆不在这里。

- 幂等：`input.text.append` 的 `event_id` 或 `submission_id` 重复且文字相同，只再回一次 `input.accepted`（带上原 `submission_id`），不再触发模型。同一 `event_id` 配不同文字算新输入，不会被吞。语音的中间结果改写同一个任务，打字、`audio_clear`、接管会丢掉未说完的那条并恢复被它挤下的任务。
- 开关：`SD_TASKS=1` 且 `SD_PROMPT_MODE=extended` 时，提示词教下面的任务动作，排队和 `[TASKS]` 从会话开始就生效。默认不设时 extended 提示词与以前逐字相同，旧模型没发过任务动作就保持旧行为：新输入直接取代旧任务，不排队、不加 `[TASKS]`、不积压；模型一旦显式发出任务动作，该会话从那一刻起按排队语义走。`compact` 和聊天后端不认这些动作，不解析、不拦截、不改状态。`harness` 模式用同一个任务簿，只是换成 harness 的写法（见上文），不另起一套；只有幂等去重和 `input.accepted` 的 `submission_id` 回显在所有模式下生效。
- 排队：开启后新输入成为活动任务，被打断的任务一律排队，不论模型上一轮是不是 `wait`：`wait` 只是观察（可能在等页面加载或听语音），完成要靠 `stop`。排队最多 8 个，任务总数最多 64 个。
- 模型可见：开启后只有一个未完成任务时，提示词不变。出现第二个起，`[TASKS]` 列出编号、状态和标题，窗口压缩后的 `[TASK]` 也带上未完成任务，所以换窗口不会丢。
- 动作：`stop`（当前任务）、`stop N`、`activate N`、`queue N`、`queue 内容`、`request 内容`，另可写 `task.finish`、`task.stop`、`task.activate`、`task.queue`、`task.request`，JSON 写 `{"type":"task","op":"finish","task_id":N}`。同一条回复里 `request` 和 `queue 内容` 建的任务依次叫 `v1`、`v2`，后面的行可以写 `stop v1`、`activate v1`、`queue v1`；别名只在这条回复内有效，下一轮和窗口重置后只用 `[TASKS]` 里的正式编号。未知别名什么也不做，不会变成对当前任务的 `stop`。`stop` 不是 `finish`：它只结束任务，不挂断、不发 `computer.hangup` 或 `computer.stop`，活动任务结束后下一个排队任务接着做。不带编号的 `stop` 属于模型作答那一刻的活动任务，所以过期的 `stop` 不会结束新任务。排在第一个屏幕动作之前的任务动作不依赖画面，画面变了也会生效；排在被丢弃的屏幕动作之后的任务动作跟着丢弃，下一轮模型重新决定。`compact` 和聊天后端没学过这些动作，收到时只记日志、不改状态。
- 客户端：只有结束的是最后一个未完成任务时才发一条 `computer.task.finish`（带 `task_id`），中间的 `stop` 只改网关内部状态，所以客户端没有任务名册时也不会因它收尾而清掉还有排队任务的会话。不发 `activate`、`dismiss` 和 `memory.update`，客户端名册和网关编号的同步另计。任务动作是网关内部操作，不是客户端能力，按 offer 声明限制动作的检查不应拦它。
- `finish` 不变：`extended` 且客户端声明支持 `hangup` 时挂断并结束所有任务，否则仍是 `computer.stop`，任务留着。

## 时序和边界

1. `server.py` 协商 H.264、Opus 和预协商 DataChannel 0。aiortc 可能把 RTP 填充交给解码器，进程启动时过滤空 H.264 包，避免 PyAV 将其解释为流结束。
2. 仅保留带递增 STIME v3 采集时间的最新画面。`terra.py` 给模型发送一张 JPEG、用户任务和最近成功动作。模型返回单步 JSON。点击自动拆成绝对移动和点击，两条命令共用原帧时间。
3. 收到动作回执的时刻是水位，之后只取更新的画面，取到就送，由模型判断是否要再等。客户端可能先发动作后的画面再发回执，所以 250 ms 内没有更新画面时，改用动作所依据的画面之后的最新一帧。同一帧在一个上下文里只送一次。模型响应时画面大幅改变会重新规划。时间戳不能保证页面已加载，局部变化也可能漏检。
4. 显式服务端状态机（`IDLE / PERCEIVING / THINKING / ACTING / WATCHING / INSPECTING / INTERRUPTED`）：静止屏幕下发文字或语音可直接复用最新画面槽；使用 RGB 缩略图差分避免纯色变化漏检；模型输出 `<SILENT>` / `wait` 时进入 `WATCHING`，观察的推进（等哪一帧、何时唤醒）与动作下发（等回执、等新画面）分开，由 `scheduler.py` 负责：画面有明显变化、声音或文字到达时立即唤醒；画面静止但有新采集帧到达时，也在上一次回答结束后至少 `SD_QUIET_WAKE_S`（默认 `0.3` s）才唤醒一次。静止唤醒送新的采集时间，但画面没变就不再送图，省下视觉 token；没有新帧时每 `SD_WATCH_HEARTBEAT_S`（默认 `2.0` s）只请求一次关键帧，不用旧帧唤醒，旧帧不会引出新动作（官方实测没有新帧就没有动作）。声音或文字唤醒用最新收到的一帧，期间有新帧就是新帧，没有新帧就沿用最新那一帧（静止屏幕上直接说话或打字不必等新帧）。静止唤醒只在 `SD_BACKEND=sglang` 下启用：默认的 chat 后端每次都要送整张图，不能省算力，仍只在画面变化、声音或文字到达时唤醒。静止唤醒不占 `SD_MAX_STEPS`，改由 `SD_QUIET_IDLE_S`（默认 `60` s，`SD_MAX_STEPS` 为 `0` 时不限）按墙钟限制：连续这么久没有声音、文字、画面变化或动作，不论有没有新帧，会话都回到 `IDLE`。重复同一动作被拦下后只等画面变化、声音或文字，不靠静止帧唤醒。提示词只说明有动作在途，官方如何排期没有证据，所以回执等待、同一会话串行调用模型都不变；支持 `drag / hold / release / confirm / inspect` 动作（`release KEY` 会松开全部按键）。`SD_PROMPT_MODE=compact` 使用单行动作格式，`extended` 再加上双击、画图和 `say`，并允许一次回复多行、按顺序执行（`harness` 同 `extended`，另加服务端命令，见上文），未用新动作训练过的模型用 `compact`，它只执行第一行。`extended` 下 `confirm` 只让用户对这一个动作点「允许一次」，成功也不能代替任务本身的授权；超时或按 Tab 都不放行，客户端也不支持确认后按键，要继续就对准同一目标单独发一次 `click X Y`（`click` 自带定位）。回答写到 `confirm` 为止，其后的命令一律丢弃、不会稍后补发，下一轮用 `[NOT_RUN]` 告诉模型。网关等到 `confirm` 的回执，再等一张回执之后收到的新画面才让模型重新决定；250 ms 内没有这样的画面就请求关键帧，不用预览期间的旧画面，`SD_INTERRUPT=0` 也一样。`skipped`、`failed`、`interrupted` 都不算同意，被拒的 `confirm` 不记为已完成。`inspect` 必须单独成一次回答：它前面有别的命令就不执行 `inspect`，它后面的命令同样丢弃。半句话、旁人说话、道谢和任务完成后继续 `wait`，只有用户明确要求结束才 `finish`，这几条写在提示里，网关不强制。同一回复里有两处必须等看到新画面再继续：点击（`click`、`dclick`，任意按钮，中间只隔 `sleep`、`move` 也算）之后直接是 `text`；`text` 之后直接是提交键（`press ENTER`/`RETURN`，大小写不敏感，含 CTRL、CMD 修饰）。边界处的命令和它之后的都不预览、不发 `ready`、不执行，边界之前已发的照常等回执，随后和普通动作一样等新画面再让模型重新决定，并用 `[HELD]` 告诉它已发出几条、哪条被留下、没有执行。带 SHIFT 的回车是编辑器换行不算提交；`text`、`press ENTER`、`text` 这种回车后面还有 `text` 的多段写法仍在同一轮执行完，回复结束时尾部的回车算提交。被丢弃的回复尾部仍会生成完。文字类动作和 `stroke` 边生成边以 `begin`、`delta` 发给客户端预览（`stroke` 每次只发已写完整的点），一行写完发 `ready` 执行。`text`、`say`、`label X Y` 后只吃一个分隔空格，其后到行尾（`\r\n` 的 `\r` 除外）原样照用，缩进和末尾空格都保留，所以所有 `delta` 连起来和 `ready` 的文字一致；只有空格的 `text` 行会打出这些空格，`say`、`label` 的文字全是空白则作废。`stroke` 用 `computer.ink` 的 `pen`，草稿和 `ready` 的颜色、粗细相同，客户端收到 `ready` 后接着草稿画，不重画。接管或画面大变时发 `cancelled` 撤回。`SD_MAX_TOKENS` 在 `extended` 和 `harness` 下默认 `2048`，其他模式为 `128`。另支持 `audio_clear` 清空在途语音缓冲，以及 `SD_MAX_STEPS`（默认 `24`，设为 `0` 不限步数）。未实现多屏切换、历史恢复和官方审核。
5. 回答途中收到打字或接管时，默认立刻停止往客户端发命令，已写出一半的文字发 `cancelled`。再用 SGLang 的 `/abort_request` 中止这一轮，已写出的部分留在会话里，之前的记忆都保留，并用 `[INTERRUPTED]` 告诉它已发出几条命令、文字写到哪。客户端会留着最后一个字等后续，打断时不会打出，所以不计入。接管后等到新画面就继续，不依赖麦克风。设 `SD_INTERRUPT=0` 时不打断，新消息在这一轮结束后的下一次拉取送给模型，接管后的命令由客户端跳过。声音在两种方式下都不打断回答。

## 客户端能力

`capabilities.py` 从 offer 的 `computer` 里取出客户端真正声明的能力，建成只增不减的白名单：`command_extensions`（`confirm`、`hangup`）、`keyboard.keys`（功能键和 `help`）、`keyboard.symbolic_hotkeys`、`drawing.supported`（`ink` 管 `stroke`、`say`、`label`，`annotations.clear` 管 `clear`；只要声明了 `drawing`，`box`、`circle`、`line` 就可用，关掉 Ink 的 offer 仍有它们）、`previews`（`label_text`）、`inspect` 和 `timing.sleep_mode`。字段缺失或类型不对一律当作没有，只剩点击、移动、拖动、滚动、普通按键、文字、`release`、`wait` 和 `finish`。列表最多取 64 项，名称不分大小写。`finish` 在没有 `hangup` 时仍发 `computer.stop`。完整的 Mac 和 Windows offer 见 `core/tests/fixtures/session/offer.json`，最小模式（Windows 合成画面、Linux）和关掉 Ink 的 offer 也在其中。

- 现有客户端的 offer 不带 `computer.capabilities` 和 `computer.desktop_command_allowlist`，不带就不加限制。显式带了就收紧，只收不放：`capabilities` 是能力组列表，只认 `pointer`、`keyboard`、`drawing`、`timing`（也可以是 `{名称: true}`），名称不分大小写，其他名字忽略。`pointer` 管 `click`、`dclick`、`move`、`drag`、`scroll`，`keyboard` 管 `press`、`hold`、`text`、`hotkey` 及打字预览，`drawing` 管 `box`、`circle`、`line`、`stroke`、`say`、`label`、`clear`，`timing` 管 `sleep`，`confirm` 要 `pointer`，并且 offer 的 `command_extensions` 里有 `confirm`（审核会移动鼠标，只有 `keyboard` 不行）。显式给出的空列表、空对象或类型不对，就是关掉全部桌面输入：不能点击、移动、键盘输入、`text` 的 `begin`/`delta`，也不能 `confirm`；只给 `pointer` 就不能用键盘，只给 `keyboard` 就不能用鼠标。组只收窄，不会打开上面各字段没声明的能力，`inspect` 和 `hangup` 不属于任何组。`computer.release`、`computer.stop`、`finish`、`wait` 和 `task` 不受影响。不带这个字段保持现状。
- `desktop_command_allowlist` 是允许的桌面命令名（`computer.move` 或 `move`），显式给出时空列表也生效，类型不对按空处理，`null` 等于没给。每个动作展开出的命令必须全部在表里，所以 `click` 要 `computer.move` 和 `computer.click` 都在，`drag` 要 `move` 和 `drag`，打字及其流式预览要 `computer.text`，`say`、`label`、`stroke` 要 `computer.ink`。`computer.release` 和 `computer.stop` 永远放行，`computer.hangup` 要在表里才会挂断，否则 `finish` 退回 `computer.stop`。`Session.dispatch` 对真正生成的每条命令再核对一遍。`task` 等纯服务端动作不发给客户端，不受这两项限制。
- 模型的回答按这份白名单检查。第一个不在白名单里的动作及其后面的行都不执行，改成 `wait`，下一轮的 `[RECEIPT]` 写明哪个动作为什么没做，它不进最近动作，也不算「已完成」。回答里只有被禁动作时不等画面变化，带着回执立刻在同一帧上再问一次。如果这一条回答前面已经 `hold` 了按键，网关补一条 `release`，不会留下按住的键。`release` 和 `finish` 永远不被拒绝。
- 禁用的动作也不会开始流式预览。客户端没有声明 `label_text` 时，`label` 和 `say` 只在一行写完后一次发出，没有 `ink` 时 `stroke` 不预览也不执行。打字预览跟随 `keyboard` 组和白名单里的 `computer.text`。
- `Session.dispatch` 在生成命令前再检查一次。被拒的动作不产生命令，也不登记待回执，所以不会被当作成功。
- 模型提示在系统提示开头多一段 `Client limits`，写明不可用的动作、可用的功能键和符号快捷键。chat 后端把同一段放在请求上下文的 `client_limits`。没有收到 offer 的会话（测试和探针）不限制，也不加这一段。
- 连续 5 次（`SD_STUCK_LIMIT`）只发被禁用的动作，网关结束会话，`gateway_error` 的 `type` 为 `model_stuck`，`message` 写明客户端不提供这些命令。

## 模型卡住时

同一个动作在没变的画面上重复，或者回答读不懂，都不会执行。连续 5 次这样，网关就结束会话，发 `gateway_error`，`type` 为 `model_stuck`，`message` 写明原因。客户端连续 5 次回执 `failed`（例如用户关掉了要用的绘图工具）也一样，`message` 和 `report.json` 会写明被拒的命令和错误码；一次回答里有几条命令被拒只算一次，用户接管和画面过期不算。网关不会替模型清记忆或重试，这样问题能被看见。中途只要等待、执行了别的动作或画面变了，就重新计数；命令被拒的计数在等待、整条回答执行成功或用户发来新消息后清零。会让画面变化的重复动作（如反复开关同一个按钮）不算，目前检测不到。

每次都在 `~/.cache/openskydive/stuck/` 存一个目录：`report.json` 有原因、任务文字、最近 60 轮模型回答和网关的提交号，`screen.png` 是当时的屏幕。两者都可能含隐私，只留在本机，不自动清理，不存录音。`SD_STUCK_DIR` 换位置，`SD_STUCK_LIMIT` 改次数，设为 `0` 关闭检测。

流式评测把卡住的用例记为失败，原因是 `stuck`，总数在汇总的 `stuck` 里。修复方式是把样本做成用例，先复现再修。

本目录用于调用真实模型。只想验证客户端协议时，按[合成图示例](../DEVELOPMENT.zh-CN.md#先试两张合成图)构建客户端并安装回放依赖，再从仓库根目录运行 `node tools/sd-probe.mjs`。探针使用 `tests/replay/` 下的离线回放服务。网关自身的离线回归测试用 `uv run --directory gateway --frozen python -m unittest -v`。

公开源码使用 `tests/replay/sd-probe-scenario.mjs` 合成事件，不附带真实服务的会话录制。若有 `tests/replay/fixtures/official-pattern-1/`，两套测试还会读取合成视频，逐帧对照 `events.jsonl` 的采集时间。Python 测试另用 `core/tests/fixtures/` 中的两端信令、会话创建和动作回执样例验证网关。
