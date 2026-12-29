# 本机 SD 网关

服务在 `127.0.0.1:8790/realtime/sd` 接收 OpenSkydive 的 WebRTC 会话，默认把画面和文字发给 Magpie 的 `genai/gpt-6.1-terra`。两个后端都只用官方提示词和官方命令写法，没有第二种动作格式。仅限可信本机环境，未实现远程鉴权和官方安全审核。不要暴露端口或用敏感任务测试。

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

在相同终端运行 `"$app"` 可启动连接本机网关的 Mac 客户端，双击 Esc 停止任务。网关以 Ctrl+C 停止。`SD_CHAT_URL` 默认是 `http://127.0.0.1:3425/v1/chat/completions`，`SD_MODEL` 可以改成其他视觉模型。`SD_MODEL` 要写 `/v1/models` 里列出的名字。整段对话（包括截图、任务和转写文字）会由 Magpie 转发到模型服务，上游可能收费。这个后端（`magpie.py`）自己保存对话，回答逐字接收，打断时立刻停止，上下文写满时同步换窗口，不接收原始音频。

## SGLang Streaming Session 后端

将 `SD_BACKEND=sglang` 与 `SD_SGLANG_URL`（默认 `http://127.0.0.1:30000`）一起设置，可切换为常驻增量 KV-Cache 模式（`sglang_session.py`）：

```bash
SD_BACKEND=sglang SD_SGLANG_URL=http://127.0.0.1:30000 uv run --directory gateway --frozen python server.py
```

SGLang 1.0.0 需要打两个补丁，在它的源码目录运行：

```bash
patch -p1 < /path/to/gateway/patches/sglang-qwen3-omni-sound.patch
patch -p1 < /path/to/gateway/patches/sglang-qwen3-omni-sound-positions.patch
patch -p1 < /path/to/gateway/patches/sglang-interrupted-reply.patch
```

- 前两个用于 Qwen3-Omni，必须一起打：各会话长度不同的声音能拼成一批，每段声音编码后去掉开头 2 秒前文的 26 个词元，词元数和位置只按新声音算。没打补丁的服务会把前文当成新声音。
- 第三个用于打断。流式会话的回答被中止时，它会重复释放缓存，之后其他请求的答案也会变差。补丁让已写出内容的回答按正常结束处理。

保留默认的 `SGLANG_ENABLE_STRICT_MEM_CHECK_DURING_IDLE`，关掉它只会掩盖缓存错误。

- 每个 WebRTC 会话通过 `/open_session`（`streaming=True`）建立独立的 SGLang 流式会话，后续每轮仅向 `/generate` 发送增量块（显式时钟块、动作回执或 `NACK`、用户文字/语音以及最新 1 帧画面），不再重复发送 System Prompt 与历史上下文；断开时调用 `/close_session` 释放显存。
- 支持 `SVIEW v1` 多屏元数据解析、`computer.inspect` 高清帧请求与 `computer.inspect.started` 精确时间戳回显，以及按 `SD_CONTEXT_LIMIT`（默认 `131072`）与 `SD_CONTEXT_RESET_PERCENT`（默认 `0.8`）触发的**异步 Catch-up 无感上下文压缩**（默认开启 `SD_ASYNC_COMPACT=1`：旧会话不断流继续服务，后台另开新会话，写入由记录拼出的开头（见下文“换窗口”，不经模型改写），倍速 Prefill 追平后原子切流；语音指令没有文字记录，开头里只有它引出的动作；触达硬上限或设 `SD_ASYNC_COMPACT=0` 时回退同步滚动重置）。压缩时新旧会话同时占用缓存，`SD_CONTEXT_LIMIT` 不要超过服务端 KV 缓存的一半，否则请求会一直排队。
- 通过 `SD_MODEL_PROFILE=auto` 可在建连时自动调用 SGLang `/get_model_info` 匹配模型模板与多模态占位符（内置 `qwen_vl`、`minicpm_o`、`gemma4`、`phi4mm`、`raw`）。

## Harness：官方命令、任务、内存文件和历史

两个后端都使用官方 Skydive 的提示词和命令写法，另有一组只在网关执行的命令，让一次连接跨多个上下文窗口继续做事。程序里的动作名就是官方的命令 ID，没有另一套名字。原来的 `json`、`compact`、`extended` 写法和聊天后端的 JSON 动作都已删除，只学过这些写法的模型不能再接入。

- 提示词：私有文件 `official_prompt.md` 存在时原样使用，只把 `Session capabilities (data)` 的 JSON 换成当前客户端的能力（`capabilities`、`inspect`、`command_extensions`、`keyboard.keys`、`keyboard.symbolic_hotkeys`、`drawing`、`timing`、`task_state_enabled`、`desktop_command_allowlist`），Windows 客户端再改写描述桌面的那一句。`keyboard.keys` 是常用键名加客户端声明的特殊键。设 `SD_SYSTEM_PROMPT_FILE` 时改用该文件；两者都没有时用 `official_prompt.py` 里自写的简版提示词，命令写法相同。
- 画面放在每轮的最前面，再写时间、任务和用户的话，声音在最后。
- 坐标：默认照官方写画面像素。`SD_COORDINATES=thousand` 时提示词改为横竖都写 0 到 1000 的整数，网关按当前画面换算成像素再检查和下发，客户端收到的不变；回显给模型的仍是它自己写的数。千问底座天生这样写。只用于按这种写法训练的模型。
- 桌面命令（`official_dsl.py`）：`moveX,Y [SPEED]`（不带符号是画面像素，带 `+`/`-` 是相对的桌面点，两轴可混用，绝对值不超过 32768）、`click[ BUTTON]`、`drag[ BUTTON]`、`scrollDY[,DX]`、单独一行的键名或系统快捷名、`press CHAR`、`text TEXT`、`hold KEY|CHAR`、`release`、`sleep[MS]`、`wait TIMESTAMP`、`inspect`、`hangup`、`confirm MS X,Y : ACTION`、`confirm cancel`，以及 `text1`、`bg`、`pen`–`pen7`、`eraser`/`erase`、`selection`、`angle`、`clear`、`canvas`、`canvas-list` 画图命令。每行直接对应一条客户端命令（`computer.move` 的 `absolute`/`relative`、`computer.press` 的 `key`/`character`、`computer.ink` 的 `tool`/`gesture`、`computer.confirm.cancel` 等），能力和 `desktop_command_allowlist` 按官方命令 ID 检查。`wait` 的时间按回执对齐的客户端时钟换算成 `computer.wait`，尚未对齐时改发等长的 `computer.sleep`。
- 空回答等于看下一帧，不算读不懂。旧写法的 `wait`、`finish`、`<SILENT>` 和 JSON 都读不懂。
- 观察：每轮依次给出 `Monotonic time`、`Frame time`、`Held modifiers`、`Confirmed commands`（附上客户端报告的单调秒）、`Display N cursor M (x,y)` 和客户端原样发来的 `NACK user-input scope=K since=S latest=L`。 随后是用户的话 `User (task1): …`（语音转写为 `User said: …`，都用原话；几句话一起到时按先后各占一行，打字的各带自己的任务编号）、服务端命令的输出、没有执行的命令和原因，最后是声音和画面。除了提示词和客户端程序里有依据的这些行，其余只写普通句子，不加自造的方括号标签；官方怎样排列用户原话和服务端命令的输出没有证据。
- 任务：用下文“任务排队”的同一个任务簿（`tasks.py`）。`request vN SUMMARY` 把用户口头提出的事记为新的 active 任务、永久编号 `taskM`，可以和桌面命令写在同一个回答里；`vN` 在整个窗口内有效、换窗口失效。另有 `title TASK TITLE`、`activate TASK`、`queue TASK`、`stop TASK [success]`，`TASK` 写 `taskM`、`#M`、`M` 或本窗口的 `vN`。这些变更和桌面命令一样按顺序经 `dispatch_task` 执行，结果写进下一轮的观察。结束最后一个可运行的任务时发 `computer.stop`（见“任务结束”），同一回答里其后的命令不再执行，下一轮写明是哪些。`tasks …` 和 `task TASK [NOTE_LIMIT]` 只读任务簿，`tasks` 除官方的三种状态外还认 `paused`。`after`、`before` 收任务编号或日期（`2026-12-28`、`2026-12-28T10:00:00Z`，`20261228` 也认，不写时区按 UTC，不超过 7 位的数字当任务编号），`after` 含当时，`before` 不含。语音转写不自动建任务，由模型用 `request` 记录。
- 文件：`list`、`read`（负的 `offset` 从末尾数）、`write`、`append`、`search`（选项名开头的文字前加 `--`）和 `patch *** Begin Patch … *** End Patch`（`Add`、`Update`、`Delete`、`Move to` 与 `@@` 段）。路径可以不带 `/`，如 `task7/progress.md`、`preferences.md`，都限制在 `/` 内。单文件 64 KiB，合计 1 MiB，最多 512 个文件；`patch` 有一处失败就全部不改。
- 历史：每条输入、回执、回答和命令结果都记为 `session<S>/window<W>/item<NNNNNN>`，窗口从 `window0` 开始，用 `history windows`、`history items` 和 `history item REF text` 查，`lines 0` 只列编号、角色、类型和任务。最多保留 4096 条，超出时先删最旧的；画面和声音的记录只保留当前和上一个窗口。文件里写了完整地址的条目不删也不过期，已删的条目查询时报过期。
- 这些命令不会发给客户端。结果按 `> 命令` 加输出写进下一轮；回答里只有服务端命令时，网关立刻再问一轮（不带画面），最多 `SD_HARNESS_LOCAL_TURNS`（默认 `6`）轮；只有任务命令、还有任务没做完时也立刻再问，最多连续 6 轮。
- 上下文压缩就是换窗口：窗口号加一，`vN` 失效，新会话以 `This is session1/window1.` 开头，列出未完成任务的永久编号和口头摘要、全部文件路径和最近 12 条已完成的事，追平时不再重放旧画面和声音。网关因出错或重新规划重开会话时也换窗口。
- 所有数据只在网关进程内存里，不写磁盘。文件随连接断开丢失，任务和历史留给后面的连接，见下文“跨连接记忆”。

在启动网关的命令前加 `SD_BACKEND=sglang` 启用，其余变量照旧。

## 命令回执簿

`receipts.py` 的 `ReceiptLedger` 按 `command_id` 记录网关下发的每条命令，每个会话一份，最多 512 条（只淘汰已有终态的，在途命令不淘汰），逐条保留发出时间、状态、失败码和输出（超过 2048 字符只留字数）。

- 只有 `succeeded` 才算确认。`skipped`、`failed`、`interrupted` 和在途命令都不算，观察里的 `Confirmed commands`、换窗口后的 `Done:` 行都来自这里，不再取模型自己写过的动作名。
- 未知 ID、已有终态的重复回执、`command_id` 或 `status` 不是字符串的回执一律丢弃并计数（`rejected`），不进回执摘要，也不改变 `pending` 和 `acked`。已知 ID 带了四种之外的状态，按失败收下（`code` 缺省写 `status:<原状态>`），照旧释放 `pending` 并打断。事件缺 `command_id` 或 `status` 仍按旧规则结束会话。
- 两端客户端批准 `computer.confirm` 时只回 `succeeded`，不带输出。官方提示词要求看到 `elapsed` 或 `continued` 才能动手，所以网关把不带输出的批准写成 `continued`（用户主动放行）；没批准的不写。
- 只动鼠标、而模型正在打字或按键时，客户端会继续打，网关也不打断，只把通知写进下一轮。同一类输入连续来的通知合并成一行，`since` 取最早、`latest` 取最晚。
- 接管 NACK 把在途命令标为 `nacked`。它们之后迟到的回执仍按第一次回执收下，因为命令可能已经执行。
- 回执的 `timestamp` 是客户端单调时钟的秒数，原点在客户端，与网关不同。Mac `CommandRunner` 和 Windows `NativeCommands` 的普通结果取的是动作执行**完成**时刻，所以记为 `completed`；Mac 的 `computer.inspect` 取的是**开始**时刻，记为 `started`；Windows 的 `computer.inspect` 在 `InspectAsync` 返回后同样取完成时刻，记为 `completed`。网关按会话的 `platform` 区分。缺失、非数字、负数或非有限的值记为未知，不会补一个。
- 网关用每条命令的“发出时间”和“收到回执时间”夹出客户端时钟与网关时钟的偏移区间（留 16 条取交集，超出时去掉区间最宽的，因为一次回答里排在后面的命令要等很久，区间很宽；区间矛盾时从最旧的去起），把 `timestamp` 换算到会话秒数，并带不确定度。
- 帧时间取 STIME v3 采集时间。`CaptureClock` 用最近 60 秒内到达时间减采集时间的最小值作传输偏移，所以采集时刻不会晚于到达，误差不超过这段最小传输。没有采集时间的帧才退回到达时间。
- 成功的命令只出现在 `Confirmed commands`，附客户端报告的时间：Mac 的 `computer.inspect` 是开始时刻，其余是完成时刻，官方提示词说的是开始时刻，相差一次动作的用时。最近 6 条里失败、跳过、在途或带输出的命令另写一行 `Command results`，含状态、错误码、发出时间和较短的输出。

## 语音

任务做完后分两种情况：打字开始的会话由客户端断开，下一句话是新的连接；开着语音时连接保留，模型返回空回答继续听，见“任务结束”。用户明确要求结束会话时，模型输出 `hangup`，网关向声明支持 `hangup` 的客户端发送 `computer.hangup` 并停止处理声音。用户说“等一下”“停一下”、任务做完或道谢时，模型都不用 `hangup`，官方没有 `pause` 命令，等待就是空回答。客户端声明了能力但不支持该扩展时，`hangup` 按禁用的命令处理。如果回答期间收到新的文字请求，网关会舍弃还没发出的 `hangup`，并在下一轮说明。画面变化不影响挂断；模型写到一半用户动了鼠标键盘，这一轮照常中止，再问一次。

默认用 SenseVoice 本地识别。原始音频留在本机，转写文字随截图发给 Magpie。更换模式前先停掉当前网关。

- `SD_ASR=native` 不经任何外部 ASR，直接用 PyAV 将 WebRTC Opus 实时重采样为 16 kHz 单声道 PCM 存入环形缓冲，连接期间不检测人声，也不判断是否说完：模型一空下来就取走上次之后的全部整格声音，静音也送，由模型决定动作或返回空回答。一格固定 240 ms（3 个音频词元），不满一格的留到下次，模型忙久了就一次送几格，最多保留 30 秒。每格都带着它前面的 2 秒一起送，模型服务编码后只留新的 240 ms，所以格式不随网速和模型快慢变，编码时又看得到前文。需要 `SD_BACKEND=sglang`。收到 `audio_clear` 立即清空缓冲。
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

在已设置 `SKYDIVE_SIGNAL` 的终端运行 `"$app" --anonymous --realtime-probe --test-pattern --voice-pattern`。此探针只发送合成语音和画面。中间识别结果可提前触发视觉请求，修订时取消旧请求，最终转写确认后才下发动作。说到一半时打字、接管或清空，已识别的半句会撤回，已经发给模型的会写明不要照做，原来的任务接着做；用户把话说完后，整句照常送给模型。识别为空的杂音不影响前一句。连续语音最多每 30 秒切段，约 800 ms 静音也会结束一段。分段可能早于语义结束。

## 会话内任务

每个输入（打字、模型用 `request` 记下的口述）在会话里有一个稳定的任务编号，状态为活动、排队或完成，只存在网关进程内存里，不写盘。`tasks.py` 是这套状态，`server.py` 只负责接线。断开后怎样留给下一次连接见“跨连接记忆”。

- 幂等：`input.text.append` 的 `event_id` 或 `submission_id` 重复且文字相同，只再回一次 `input.accepted`（带上原 `submission_id`），不再触发模型。同一 `event_id` 配不同文字算新输入，不会被吞。语音转写不建任务，由模型用 `request` 记录。
- 排队：新输入成为活动任务，被打断的任务排在最前面，插话结束后先回到它，`queue` 放到最后，被打断的任务一律排队，不论模型上一轮是不是空回答：空回答只是观察（可能在等页面加载或听语音），完成要靠 `stop`。排队最多 8 个，再多时较早的一个记为 `paused`，下一轮告诉模型是哪个，任务总数最多 64 个。
- 模型可见：用户打字时，那句话前写明任务编号。只有一个未完成任务时不列任务，出现第二个起，`Open tasks:` 列出编号、状态和标题。换窗口后也列出全部未完成任务。
- 动作：写法见上文。`stop` 不是 `hangup`：它只结束任务，不挂断，活动任务结束后下一个排队任务接着做。未知的任务名什么也不改，并在输出里说明。排在第一个屏幕动作之前的任务动作不依赖画面，画面变了也会生效；排在被丢弃的屏幕动作之后的任务动作跟着丢弃，下一轮模型重新决定。
- 客户端：只在最后一个能做的任务结束时发一次 `computer.stop`，见“任务结束”。不发 `memory.update`，所以客户端看不到任务名单和标题。任务命令是网关内部操作，不是客户端能力，按 offer 声明限制动作的检查不拦它。
- `hangup` 挂断，没做完的任务记为 `paused`（官方提示词写明挂断会暂停未完成的任务），下一次连接不会自动接着做。

## 任务结束

最后一个能做的任务结束时，网关发一次 `computer.stop`，不带任务编号和画面时间。前一个做完、还有排队任务时不发。客户端收到后自己收尾：取消 Working、松开按住的键；没开语音就断开，开着语音就继续听。

- 官方实测也是这样，见 task-end-evidence，每种情况只测过一次。官方没有发 `computer.task.activate`、`task.finish`、`task.dismiss` 和 `computer.label.updated`，网关也不发。
- 用户正点着输入框或菜单时，客户端照样接受 `computer.stop`；它总是在前面的命令都执行完后才发（按住键时同一批里前面有 `computer.release`），不会被一起清掉，所以不需要补发。已写在屏幕上的回答由客户端保留，断开后还在（读代码并用 core 验证，没有在真机上看过）。
- 提问后等用户回答、用户接管都没有 `stop`，不会断开。模型做完却没写 `stop` 时，客户端仍显示 Working。
- 最后一个任务的 `stop` 前面有还没回执的命令时，网关先压住它，都成功了才记为 done 并发 `computer.stop`。有一条失败、被跳过、被撤回或用户接管，这个 `stop` 就不算，任务一直是原来的编号和 active，把结果告诉模型再问一轮。被取消的 `confirm` 不算失败；确认框还开着时写 `stop`，网关先替它发 `confirm cancel`。同一回答里 `stop` 后面写了 `hangup` 时，`hangup` 也一起等，成功后只发 `hangup`，有失败就两样都不执行。官方实测相同：回执推迟 2 秒，done 和 `computer.stop` 也跟着推迟；点击失败时任务保持 active，重新点击成功后才结束。推迟只用打字任务测过一次，失败用打字和语音各测过一次。开着语音没有测过推迟，网关用同样做法。

和官方有意不同：

- 还有键或鼠标按住没松开时，先发 `computer.release` 再发 `computer.stop`。Windows 客户端收到 `computer.stop` 会松开真实按键，但记录没清，下一个任务的点击会被拒。官方在这种情况下怎样做没有测过。
- 任务做完后官方看起来仍每 0.2 到 0.3 秒推理一次，直到客户端关闭。网关停下来等声音或文字，省算力。
- 官方用 `memory.update` 同步任务名单和标题，网关没有做。

## 跨连接记忆

没开语音时，任务做完客户端就断开，下一句话是新的连接。`memory.py` 的 `Memory` 每个网关进程一份，让新连接知道前几次做过什么，能回答“你刚才干了啥”，也能照“再打开一次”“刚才那个关掉”去做。

- 为什么放在网关：官方由客户端存账本，下次在 offer 里带 `session.history`。两端客户端只在有 ChatGPT 账号时才打开任务库、导出续接值，自定义端点没有账号，所以既不存 `memory.update`，也不会带历史。
- 只放内存，不写文件：历史里有用户原话和模型打过的字，可能含密码，写盘就要另管加密和过期。代价是网关重启后忘掉一切。
- 留什么：最近 5 次有内容的连接。连接结束时每次只留最后 200 条历史，合计不超过 256 Ki 字符，还有最近 12 条做过的事。任务最多带 64 个。画面和声音本来就不进历史，它们的尺寸和时长记录在结束时也删掉。内存文件不留。
- 模型看到什么：新连接的第一轮开头写 `This is session2/window0.`，再列上一个会话的地址、最近 8 个任务、最近 12 条做过的事，每行最多 200 字，并说明用户没要求就不要接着做或重做。换窗口后也带着。官方怎样写这段没有证据，这里沿用换窗口的普通句子。
- 编号：每次连接会话号加一。任务编号跨连接连续，不重复，所以 `task1` 一直指同一件事，用户要求重做时可以 `activate task1`。`history windows/items/item` 能查前几次会话，不写会话号的 `item000001` 指当前会话。
- 没做完的任务：连接失败、用户停止、挂断或卡住时，没 `stop` 的任务在下一次连接里是 `paused`，不排队，也不自动接着做。命令只有收到成功回执才写成 `Done:`。
- 两个连接同时存在：会话号和任务编号由同一处分配，不会撞。后开的能看到先开的到目前为止的记录，先开的看不到后开的。先开的正在做的任务在后开的那边也写 `paused`。网络断了、旧连接还没被发现时，新连接同样能看到旧记录。
- 清除：先停止所有会话，再运行 `curl -X DELETE http://127.0.0.1:8790/realtime/sd/memory`，成功返回 204，还有连接时返回 409。重启网关也会清空。客户端的“Reset Skydive's memory”只清客户端自己的账本，不会通知网关。

## 时序和边界

1. `server.py` 协商 H.264、Opus 和预协商 DataChannel 0。aiortc 可能把 RTP 填充交给解码器，进程启动时过滤空 H.264 包，避免 PyAV 将其解释为流结束。
2. 仅保留带递增 STIME v3 采集时间的最新画面。每轮给模型一段观察和一张画面，回答里的每一行对应一条客户端命令，共用这张画面的时间。
3. 收到动作回执的时刻是水位，之后只取拍摄时间更晚的画面（没有拍摄时间时按收到时间），取到就送，由模型判断是否要再等。客户端可能先发动作后的画面再发回执，所以 250 ms 内没有更新画面时，改用动作所依据的画面之后的最新一帧，但它的拍摄时间不能早于回执里命令完成的时刻，否则模型看不到效果会再点一次。等满 2 秒仍没有新画面，说明屏幕没变，才用手上最新的一帧。同一帧在一个上下文里只送一次。模型响应时画面大幅改变（缩略图超过 8% 的像素变了）会重新规划，免得照着旧画面点到刚弹出的东西。只丢一次：重新看过后画面还在大幅变化（放视频、滚动），就照常执行，直到有一次回答（空回答也算）期间画面稳定下来，才重新开始检查。时间戳不能保证页面已加载，局部变化也可能漏检。
4. 显式服务端状态机（`IDLE / PERCEIVING / THINKING / ACTING / WATCHING / INSPECTING / INTERRUPTED`）：静止屏幕下发文字或语音可直接复用最新画面槽；使用 RGB 缩略图差分避免纯色变化漏检；模型返回空回答时进入 `WATCHING`，观察的推进（等哪一帧、何时唤醒）与动作下发（等回执、等新画面）分开，由 `scheduler.py` 负责：画面有明显变化、声音或文字到达时立即唤醒；画面静止但有新采集帧到达时，也在上一次回答结束后至少 `SD_QUIET_WAKE_S`（默认 `0.3` s）才唤醒一次。静止唤醒送新的采集时间，但画面没变就不再送图，省下视觉 token；没有新帧时每 `SD_WATCH_HEARTBEAT_S`（默认 `2.0` s）只请求一次关键帧，不用旧帧唤醒，旧帧不会引出新动作（官方实测没有新帧就没有动作）。声音或文字唤醒用最新收到的一帧，期间有新帧就是新帧，没有新帧就沿用最新那一帧（静止屏幕上直接说话或打字不必等新帧）。没有未完成的任务时，两个后端都不再观察画面，直接回到 `IDLE`，等声音或文字；没用 `request` 记下的口头要求做完一轮也算没有任务。静止唤醒默认只在 `SD_BACKEND=sglang` 下启用：Magpie 每次都要重发整段对话并计费，只在画面变化或文字到达时唤醒，设了 `SD_QUIET_WAKE_S` 才按这个间隔唤醒；有未完成的任务时一直等，没有时限。静止不动按墙钟限制：连续 `SD_QUIET_IDLE_S`（默认 `60` s，设为 `0` 不限）没有声音、文字、画面变化或动作，不论有没有新帧，会话都回到 `IDLE`，等下一次输入。提示词只说明有动作在途，官方如何排期没有证据，所以回执等待、同一会话串行调用模型都不变；支持 `drag / hold / release / confirm / inspect` 动作（`release` 会松开全部按键）。一次回答可以有多行，按顺序执行。`confirm` 只让用户对这一个动作点「允许一次」，成功也不能代替任务本身的授权；超时或按 Tab 都不放行，客户端也不支持确认后按键，要继续就对准同一目标另起一次回答再点。回答写到 `confirm` 为止，其后的命令一律丢弃、不会稍后补发，下一轮告诉模型。网关等到 `confirm` 的回执，再等一张回执之后收到的新画面才让模型重新决定；250 ms 内没有这样的画面就请求关键帧，不用预览期间的旧画面，`SD_INTERRUPT=0` 也一样。`skipped`、`failed`、`interrupted` 都不算同意，被拒的 `confirm` 不记为已完成。`inspect` 必须单独成一次回答：它前面有别的命令就不执行 `inspect`，它后面的命令同样丢弃。同一回复里有两处必须等看到新画面再继续：点击（任意按钮，中间只隔 `sleep`、`move` 也算）之后直接是 `text`；`text` 之后直接是提交键 `enter`。先用 `hold` 按住修饰键再按 `enter` 不在此列，网关不拦。边界处的命令和它之后的都不预览、不发 `ready`、不执行，边界之前已发的照常等回执，随后和普通动作一样等新画面再让模型重新决定，并告诉它已发出几条、哪条被留下、没有执行。`text`、`enter`、`text` 这种回车后面还有 `text` 的多段写法仍在同一轮执行完，回复结束时尾部的回车算提交。被丢弃的回复尾部仍会生成完。`text` 边生成边以 `begin`、`delta` 发给客户端预览，一行写完发 `ready` 执行；画图命令写完一行才发。`text` 后只吃一个分隔空格，其后到行尾（`\r\n` 的 `\r` 除外）原样照用，缩进和末尾空格都保留，所以所有 `delta` 连起来和 `ready` 的文字一致；只有空格的 `text` 行会打出这些空格。接管或画面大变时发 `cancelled` 撤回。`SD_MAX_TOKENS` 默认 `2048`，写到上限被截断的最后一行不执行，下一轮告诉模型；这一行是 `text` 时改为就地收尾：已写出的部分照常执行、等回执和新画面，并告诉模型文字断在哪里、从那里接着写。连续写出同一段被截断的文字算“卡住”。未实现多屏切换、历史恢复和官方审核。
5. 回答途中收到打字或接管时，默认立刻停止往客户端发命令，已写出一半的文字发 `cancelled`。再用 SGLang 的 `/abort_request` 中止这一轮，已写出的部分留在会话里，之前的记忆都保留，并告诉它已发出几条命令、文字写到哪。客户端会留着最后一个字等后续，打断时不会打出，所以不计入。接管后等到新画面就继续，不依赖麦克风。用户点开输入框或菜单时客户端会停止送画面，网关一直等，每 2 秒请求一次关键帧，10 分钟还没有才按视频中断结束会话。只动鼠标不停打字、按键和画图，和客户端一致，同一回答里还没发的鼠标命令和 `confirm` 留到看过新画面再决定。`SD_INTERRUPT=0` 时回答照常写完，但用户动手或打字之前写的 `confirm` 同样留住。`sleep`、`wait` 期间用户说完一句新的话，还没执行完的命令全部撤回（`cancelled`，`release` 和 `computer.stop` 除外），在回执里标 `withdrawn`，马上问模型；后面排着 `confirm` 时不撤回，等审核一打开就问。`confirm` 期间来了新的话也马上问，但审核结束前只发 `confirm cancel`、`release`、`hangup`，其他命令留到看过新画面再决定；`confirm cancel` 不管画面变没变都会发出。设 `SD_INTERRUPT=0` 时不打断，新消息在这一轮结束后的下一次拉取送给模型，接管后的命令由客户端跳过。声音在两种方式下都不打断回答。

## 客户端能力

`capabilities.py` 从 offer 的 `computer` 里取出客户端真正声明的能力，建成只增不减的白名单：`command_extensions`（`confirm`、`hangup`）、`keyboard.keys`（功能键和 `help`）、`keyboard.symbolic_hotkeys`、`drawing.supported`（`ink` 管 `text1`、`bg`、`pen`、`eraser`、`selection`，`annotations.clear` 管 `clear`，`canvas` 管 `canvas`）、`inspect` 和 `timing.sleep_mode`。字段缺失或类型不对一律当作没有，只剩点击、移动、拖动、滚动、普通按键、文字和 `release`。列表最多取 64 项，名称不分大小写。完整的 Mac 和 Windows offer 见 `core/tests/fixtures/session/offer.json`，最小模式（Windows 合成画面、Linux）和关掉 Ink 的 offer 也在其中。

- 现有客户端的 offer 不带 `computer.capabilities` 和 `computer.desktop_command_allowlist`，不带就不加限制。显式带了就收紧，只收不放：`capabilities` 是能力组列表，只认 `pointer`、`keyboard`、`drawing`、`timing`（也可以是 `{名称: true}`），名称不分大小写，其他名字忽略。`pointer` 管 `click`、`move`、`drag`、`scroll`，`keyboard` 管按键、`hold`、`text`、系统快捷名及打字预览，`drawing` 管所有画图命令，`timing` 管 `sleep` 和 `wait`，`confirm` 要 `pointer`，并且 offer 的 `command_extensions` 里有 `confirm`（审核会移动鼠标，只有 `keyboard` 不行）。显式给出的空列表、空对象或类型不对，就是关掉全部桌面输入：不能点击、移动、键盘输入、`text` 的 `begin`/`delta`，也不能 `confirm`；只给 `pointer` 就不能用键盘，只给 `keyboard` 就不能用鼠标。组只收窄，不会打开上面各字段没声明的能力，`inspect` 和 `hangup` 不属于任何组。任务命令不受影响。官方写法的 `release` 在 `pointer` 和 `keyboard` 都关掉时也不放行，网关自己补的 `release` 和不带这个字段保持现状。
- `desktop_command_allowlist` 是允许的桌面命令名（`computer.move` 或 `move`），显式给出时空列表也生效，类型不对按空处理，`null` 等于没给。官方写法按官方命令 ID 逐条检查。打字及其流式预览要 `computer.text`。`computer.release` 永远放行，`computer.hangup` 要在表里才会挂断，否则 `hangup` 按禁用处理。`task` 等纯服务端动作不发给客户端，不受这两项限制。
- 模型的回答按这份白名单检查。第一个不在白名单里的动作及其后面的行都不执行，下一轮写明哪个动作为什么没做，它不算「已完成」。回答里只有被禁动作时不等画面变化，带着回执立刻在同一帧上再问一次。如果这一条回答前面已经 `hold` 了按键，网关补一条 `release`，不会留下按住的键。
- 禁用的动作也不会开始流式预览。打字预览跟随 `keyboard` 组和白名单里的 `computer.text`。
- 能力和坐标只在 `ReplyReader` 读到一行时检查一次。被拒的动作不产生命令，也不登记待回执，所以不会被当作成功。
- 能力写进系统提示的 `Session capabilities (data)`。没有收到 offer 的会话（测试和探针）不限制。
- `spotlight` 在客户端声明了任何系统快捷名时一并提供：录下的官方 `session.created` 就是这样，客户端也能执行。官方还给了 `fn`，但 Mac 客户端执行不了，所以按“这个客户端不提供”拒绝，不算读不懂。
- 颜色除客户端调色板的 11 种外，还收官方的 `primary`、`secondary` 和提示词里的 `accent`。客户端不认这三个，发出前换掉：`accent` 换 `blue`，`secondary` 换 `gray`，`primary` 在 `text1` 和 `bg on` 上不带颜色（用客户端当前颜色），在画笔上换 `black`。网关不知道系统是浅色还是深色，这是近似。
- `session.context` 原样接在系统提示最后，隔一个空行，换窗口后也在。里面是客户端写好的屏幕尺寸或各屏编号、`text1` 默认字号、默认保存目录和用户的自定义指令。官方放在哪里没有证据，这是最直接的写法。`SD_COORDINATES=thousand` 时去掉其中“Coordinates are pixels in the image.”这一句，免得和 0 到 1000 的写法矛盾。不是字符串时 offer 返回 400。
- 连续 5 次（`SD_STUCK_LIMIT`）只发被禁用的动作，网关结束会话，`gateway_error` 的 `type` 为 `model_stuck`，`message` 写明客户端不提供这些命令。

## 模型卡住时

读不懂的行和它后面的桌面命令不会执行，下一轮会写明是哪一行、为什么读不懂；整条回答都没执行时，网关在同一帧上立刻再问一次。连续 5 次读不懂，网关就结束会话，发 `gateway_error`，`type` 为 `model_stuck`，`message` 写明原因。客户端连续 5 次回执 `failed` 也一样，`message` 和 `report.json` 会写明被拒的命令和错误码；一次回答里有几条命令被拒只算一次，用户接管和画面过期不算。画图命令例外，单独计数：用户可能在设置里关了这个工具，所以每次被拒都告诉模型，连续 5 次后不断开，只停下来等用户的下一句话，并记日志。网关不会替模型清记忆或重试，这样问题能被看见。中途只要等待、执行了别的动作或画面变了，就重新计数；命令被拒的计数在等待、整条回答执行成功或用户发来新消息后清零。

网关不拦重复的动作，照常下发，和官方一致：实测官方在画面不变时仍按要求每 1 秒或 4 秒点一次同一个按钮。网关只记数：整条回答的命令和上一次相同、画面也没变时写一行日志，累计在 `Session.repeated_replies`，流式评测汇总成 `repeated_replies`。任务的步数没有上限。画面和输入都没有变化时，最多观察 `SD_QUIET_IDLE_S`（默认 `60`）秒，之后等下一次输入。

模型服务在给出任何响应之前断开连接时（例如它关闭了空闲的长连接），网关把同一个请求再发一次并记一条警告。这时还没有回答，也就没有下发过动作。第二次仍失败、超时、或回答开始后才断，都照旧结束会话，错误里写明类型。超时不重试，因为模型可能已经在生成。

每次都在 `~/.cache/openskydive/stuck/` 存一个目录：`report.json` 有原因、任务文字、最近 60 轮模型回答和网关的提交号，`screen.png` 是当时的屏幕。两者都可能含隐私，只留在本机，不自动清理，不存录音。`SD_STUCK_DIR` 换位置，`SD_STUCK_LIMIT` 改次数，设为 `0` 关闭检测。

流式评测把卡住的用例记为失败，原因是 `stuck`，总数在汇总的 `stuck` 里。修复方式是把样本做成用例，先复现再修。

本目录用于调用真实模型。只想验证客户端协议时，按[合成图示例](../DEVELOPMENT.zh-CN.md#先试两张合成图)构建客户端并安装回放依赖，再从仓库根目录运行 `node tools/sd-probe.mjs`。探针使用 `tests/replay/` 下的离线回放服务。网关自身的离线回归测试用 `uv run --directory gateway --frozen python -m unittest -v`。

公开源码使用 `tests/replay/sd-probe-scenario.mjs` 合成事件，不附带真实服务的会话录制。若有 `tests/replay/fixtures/official-pattern-1/`，两套测试还会读取合成视频，逐帧对照 `events.jsonl` 的采集时间。Python 测试另用 `core/tests/fixtures/` 中的两端信令、会话创建和动作回执样例验证网关。
