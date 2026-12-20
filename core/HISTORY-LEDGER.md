# 离线历史账本 v4

账本沿用 `history::Scope` 的账号和端点字节匹配，以及 `RealtimeHistory` 生成的 continuation。快照保存虚拟文件、已验 SHA-256 的附件以及原有任务和历史 continuation。`ledgerScope`、`ledgerQuery`、`ledgerCommit` 经现有 history ABI 调用。调用者提供可信账号、端点和当前任务 ID，Storage 负责 I/O。Core 的 `committed` 结果包含待落盘快照，仅供 Storage 使用。客户端收到的成功回执在 SQLite `COMMIT` 返回后发出。

## 虚拟文件

允许账号与端点内的 `notes.md`、`memory.md` 和 `preferences.md`，以及当前任务的 `task<正十进制 ID>/notes.md`。路径要求准确拼写和 `/` 分隔符。任务 ID 上限为 `i64::MAX`，禁止前导零。路径从不传入 OS 文件接口。

`list` 输出可见文件并按路径排序，`read` 读取 UTF-8 文本，`write` 覆盖或创建，`append` 原样追加或创建。`search` 区分大小写，按路径及行号返回字面子串匹配，最多 256 行。`patch` 要求递增、从 1 起算的行号，每项提供原行及替换行，统一按 LF 切分。缺行或原文失配使整笔提交失败。文件限 1 MiB，附件限 1 至 8 MiB 中的任意字节数，序列化快照限 48 MiB。

## 事务、回执与恢复

每端点初始 revision 为 0。Storage 用 `BEGIN IMMEDIATE` 在同一个事务内读、校验并替换快照。成功把 revision 加一，连同附件、文件、continuation 和最近 64 个成功 update ID 一起写入。同 ID 同输入重试返回原 revision 的 `duplicate`，同 ID 不同输入返回 `reusedUpdateId`。陈旧 revision 返回 `conflict` 及当前 revision。校验错误返回 `rejected`，SQLite 或密文错误返回 `failed`。中断后可用原 update ID 重试。`clear` 提交空快照并推进 revision，保留近期回执以防止旧提交重放。WAL 使用 `synchronous=FULL`。

## 本地格式和密钥

每个账号使用单独的、由宿主指定的数据库。`application_id=0x534B4C34`、`user_version=4` 和一条认证过的账号标记识别账本。`state` 表以账号密钥派生的 HMAC-SHA-256 槽位索引端点。AES-256-GCM 密文以 12 字节随机 nonce、密文和 16 字节 tag 排列，关联数据绑定格式域和槽位。账号标记使用固定槽位 `00`。HMAC 索引与加密密钥从 32 字节随机账号密钥按独立域派生。数据库和 WAL 可见版本、记录大小、槽位标识和写入规律。逻辑清除后的旧密文可能留在 WAL 或备份中。回放同一槽位曾通过认证的密文、删除槽位或还原整个数据库，需要外部可信状态才能检测。

`ledgerFormat` 通过现有 history ABI 返回 core 内置的 v4 格式参数和 SQLite 语句。`ledgerRowAAD` 根据端点槽位返回关联数据。宿主使用系统 SQLite 和加密库。Swift、C# 均使用相同的已知答案夹具打开按 v4 建表的临时库，并验证写回的密文。

macOS 使用 Keychain generic password 项，Windows 使用当前用户的 DPAPI 及带账号绑定的密钥文件。`accountTag` 是账号原始 UTF-8 字节的非加盐 SHA-256 十六进制值，用作 Keychain 项的账号字段和 Windows 密钥文件名。看到该元数据的人可以离线猜测账号并比对哈希。打开数据库只读取已有密钥，创建密钥是单独的宿主操作。密钥丢失或认证失败时停止读取，恢复依赖原密钥与可信数据库备份。缺少这两者时需用新位置建库。当前实现仅初始化空库及读取自有 v4 格式。测试使用临时库和注入的合成密钥。

## 待核实的线上行为

离线证据确认了六个命令名、示例路径、patch edits 和附件字节上限。此处定义本地请求及持久化格式。原版行编辑及冲突契约、文件变更字段、文件和历史项的引用关系、原版 DDL 与密文互通仍待核实。现有 history 继续拦截带文件变更的远端检查点。此批次没有会话启动时的持久化接线、原版迁移、票据或保留连接持久化。线上接线需依据认证通过且已持久化的结果确认检查点。
