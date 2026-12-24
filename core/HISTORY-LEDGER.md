# 任务存储

会话打开的任务存储在 `core/src/tasks/`。core 在内存里保存各表的状态，每个会改动状态的请求返回一份 `persist`，两端的 `TaskLedger` 用一个 `BEGIN IMMEDIATE` 事务写完，再用 `settle` 告诉 core 是否提交。写之前先核对 `state` 行与 `expect` 一致，不一致说明另一个进程写过或内容已被清空，这次写入作废。

写盘在每个库自己的串行队列里进行，只有 `memory.update` 的提交路径例外：宿主等这次写完才报告 `settle`，`memory.updated` 才发出，所以那一次在界面线程上等一次提交。core 先进入新状态，队列按顺序提交。任何一次提交失败后，排在后面的写入全部跳过，下一次请求用 `settle {committed: false}` 关闭 core 里的存储，本次会话不再接收更新，磁盘停在最后一次成功的提交。打开库、读取附件和正常结束会话时会等队列写完。

| 请求 | 作用 |
|---|---|
| `load`、`begin`、`claim` | 读出全部行，登记本次写入者并清理过期内容，沿用或新建历史会话 |
| `offer`、`reject` | 生成 `history` 与 `state_snapshot`（或 `state_checkpoint`），被拒后给出下一种格式 |
| `refused` | 会话继续时撤回被拒的那条，并给出下一条。结束会话的错误不撤回 |
| `receive`、`attachment` | 核对 `session.created`，提交 `memory.update`，回答分页和附件请求 |
| `touch`、`end` | 每 30 秒记一次活动时间，正常结束时放开写入者 |
| `submit`、`accept`、`withdraw`、`pending`、`intend` | 待发文字与恢复、放弃任务的意图，两张表与任务更新在同一事务里结算 |
| `forget` | 有句柄时清空内存里的状态，存储不再使用。没有句柄时给出清空语句、附带文件的后缀、标记文件名和目录锁文件名 |
| `kept {fields}` | 发出会话请求前过一遍恢复字段：没清除时原样返回，清除后只留 `input`。Mac 每次发请求时调用，Windows 清除时处理已保存的重试字段 |
| `storage` | 不需要句柄，给出文件格式和文件名 |

`submit {id, text}` 先落盘再发送，`accept {id}` 对应 `input.accepted`，任务更新带同一个 `submission_id` 且已接受或任务已完成时删除这一行，`pending {limit}` 按提交顺序列出还没结算的内容，`withdraw {id}` 撤回还没接受的一条。待发队列启用时，`end` 撤回所有文字和 `resume` 意图，`keepPending` 为真时不撤回，上次没有正常放开的库在 `begin` 时也先撤回。

什么时候发、发哪一条由 `core/src/tasks/delivery.rs` 决定，默认打开。`begin {outbox}` 只供探针和测试关掉它。启用时 `offer` 多返回一个 `input`，就是要随首个请求发出的那一条。`submit`、`intend` 和 `receive` 的 `replies` 里带着现在该发的事件，宿主原样发送。`unsent` 取出本次会话提交过但从没发出的文字，给出可直接发送的事件，清除之后仍可用。取出的和用 `withdraw` 撤回的提交号本次会话不再发送，下次 `claim` 时从库里删掉。`state` 的 `outbox` 列出由 core 负责发送的提交号，宿主不再另发，关闭时为 null。

超过一页上限（8 MiB）的历史项不存。引用它的文件一起放弃，因此再没有文件引用的附属项也一起放弃，后面的更新照常提交。

每个账号和端点一个文件，文件名是二者的 SHA-256。`rows` 存 `state`、`task/<id>`、`file/<id>`、`item/<id>`、`pending/<id>`，`blobs` 存附件，格式和密钥见下文。只有开启“Remember tasks on this computer”且有账号时才打开。这个开关与“记住提示词”分开，默认关闭。关掉开关，或在菜单里选“Clear prompts and session history”，会清空目录下所有账号的内容，正在进行的会话也不再使用已清空的内容。清除时逐个处理文件，清不掉的先删 `-wal`、`-shm` 再删主文件，中途失败时主文件还在，下次清除能找到它，全部处理完后只提示一次。随后删除清空的库文件，没有别的进程在用、全部删完时连同本应用建的密钥一起删，永远读不出的密钥由此换新。Windows 删 `.dpapi` 文件。Mac 每次打开库先写一个以 `accountTag` 命名的空 `.key` 文件，删除时只按它记下的账号删对应的 Keychain 项。取密钥到建好库、删库到删密钥都持有同一把 `keys.lock`，最多等一秒，拿不到时只清空内容。重建库时文件会短暂消失，所以删密钥前还要逐个试拿目录里所有的 `.sqlite.lock`，有一个被占用就保留全部密钥。切换账号不清空。

目录里的 `enabled` 是空标记文件，打开库时写入，清除后删除。开关本身存在设置里（`skydive.rememberTasks`），清除内容不改变它。启动时设置为开或标记还在，开关就是开，磁盘上还有任务时不会显示为关闭。

某一行无法解密或文件损坏时，只重建这个账号的库并提示一次，重连时重建也提示。重建前先在库旁写一个 `.reset` 空文件，连上并显示提示后才删，因此会话没连上或应用重启后，同一账号下次连上仍会提示，别的账号看不到。写入失败后“不可用”在同一个库上只提示一次，重连后恢复过才会再提示。密钥只有在系统报告数据本身损坏时才重建（Windows 上 `CryptUnprotectData` 返回 `ERROR_INVALID_DATA` 或 `NTE_BAD_DATA`）。其他失败都当作暂时读不到，密钥和库原样保留，本次会话不保存并提示。文件的 `application_id` 或版本不是我们的，则不动它。真正的应用传入用户目录和系统密钥，测试与探针只用临时目录和合成密钥。

## 文件格式和密钥

`storage` 给出 core 内置的格式参数和 SQLite 语句，宿主使用系统 SQLite 和加密库。`application_id=0x534B5441`、`user_version=4` 和一条认证过的归属标记识别这个库。槽位由账号密钥派生的 HMAC-SHA-256 得出，归属标记使用固定槽位 `00`。AES-256-GCM 密文以 12 字节随机 nonce、密文和 16 字节 tag 排列，关联数据绑定格式域和槽位。HMAC 索引与加密密钥从 32 字节随机账号密钥按独立域派生。数据库和 WAL 可见版本、记录大小、槽位标识和写入规律。回放同一槽位曾通过认证的密文、删除槽位或还原整个数据库，需要外部可信状态才能检测。

macOS 使用 Keychain generic password 项，Windows 使用当前用户的 DPAPI 及带账号绑定的密钥文件。两者的服务名和绑定域仍带 `ledger-v4` 字样，改名会让已存的任务读不出。`accountTag` 是账号原始 UTF-8 字节的非加盐 SHA-256 十六进制值，用作 Keychain 项的账号字段和 Windows 密钥文件名。看到该元数据的人可以离线猜测账号并比对哈希。

`core/tests/fixtures/tasks/storage-format/known-answer.json` 是一份用合成密钥写成的完整库。Rust 核对格式参数，Swift 和 C# 打开它并读出任务和附件，加密、槽位或表结构改到读不出时会失败。Keychain 服务名由 Swift 探针核对，Windows 的 DPAPI 绑定域没有自动检查，不要改。
