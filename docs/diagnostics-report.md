# 诊断报告 / Diagnostics reports

会话异常结束时，浮条下方出现一条可关闭的通知「会话异常结束：<原因>」和 **发送诊断** 按钮。点了才发送，不点或关闭通知就什么都不发。发送成功显示「已发送，编号 <id>」，把编号附在问题反馈里即可；失败会显示原因，按钮保留，可以重试。

## 什么算异常结束

由 core（`core/src/diagnostics.rs`）按停止记录判断，两端相同：服务器错误、服务器事件处理失败、对端连接断开、视频源关闭或卡住、编码器没有首帧、会话或控制出错，以及服务器因协议错误或未知原因关闭会话。用户主动停止、任务完成、切换屏幕、确认被取消或超时、未登录或使用 API 密钥、官方地址的账号用量上限（`rate_limit_exceeded`，提示「Usage limit reached. Try again later.」）等可预期的结束不会出现按钮。账号没有 Skydive 权限（`forbidden`）仍出现按钮：它也可能是服务端开始拒绝本客户端，报告是唯一的信号。

## 发送什么

报告是一个 JSON（`schema: 1`），只经 HTTPS `POST /v1/reports` 发到项目自建的端点，正文不超过 256 KiB：

- 最近一次会话的关键记录：开始、输入门控、动作类型（如 `input`、`review`）与耗时、用户指针打断次数、停止原因、错误类型、服务器错误码与类型、Windows 视频故障对象（`data.video`）；Windows 打开延迟监视器时另有最近 10 次采样和跳帧计数。
- 报错文字，已去掉路径中的用户名、邮箱、令牌、ID 和查询参数，并替换掉本机用户名、计算机名、账号 ID、本次任务和最近提示的原文。服务器错误只发错误码和类型，不发服务器返回的说明文字；错误码和类型只保留形如 `rate_limit_exceeded`、`http_403` 的原值，其他记为 `other`。安全检查拒绝时只发固定的那一句，不发服务器给出的原因。
- 设备配置：系统版本与构建号、CPU 架构/型号/核数、内存、GPU 型号与驱动版本、各显示器分辨率/刷新率/缩放、应用版本和安装方式。

## 不发什么

任务文字、语音、输入的内容、屏幕画面、窗口标题、标签、文件路径中的用户名、设备名、序列号和设备 ID、账号、登录令牌和请求头都不会进入报告。core 只按白名单保留上面列出的字段，未知字段一律丢弃。

## 记录方式

每个会话在内存里保留一个环形缓冲：开始和停止各一条，其余最多 200 条，采样最多 10 条，连续的指针打断合并计数。缓冲不写盘，也不需要打开延迟监视器；延迟监视器的开关和 `%LOCALAPPDATA%\OpenSkydive\Latency` 日志保持原样。点「发送诊断」后通知换成发送进度和结果，原来的「Copy error」按钮随原通知一起消失。超过体积上限时先丢最早的记录，始终保留开始和停止，报告里的 `omitted` 和 `truncated` 说明丢了多少。

端点地址只在 `core/src/diagnostics.rs` 的 `ENDPOINT` 一处定义（`https://openskydive-diagnostics.openskydive.workers.dev/v1/reports`），两端经 `endpoint` 请求读取。服务器回复的提示也由 core 决定：限流（429）和当天额度用完（503）提示稍后再试并保留按钮；网络失败和其他错误码同样可以重试；报告过大（413）、类型不对（415）或 `schema` 不受支持（422）时提示更新应用，不再显示按钮。测试只用本地假服务器，不向线上地址发送。

## Summary (English)

After a session ends abnormally, a dismissible notice offers **发送诊断** (Send diagnostics). Nothing is sent unless it is clicked. The report carries the redacted key records of the last session (timings, stop reason, error type and codes, the Windows `data.video` failure object, counters), the scrubbed error text and the device configuration. It never contains task text, typed input, audio, screen content, window titles, user names in paths, device names or IDs, account identifiers or tokens.
