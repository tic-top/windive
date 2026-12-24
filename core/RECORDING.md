# 录像

`src/recording` 决定录不录、文件名、分段、混音、日志行和 MP4 字节。它不碰文件和时钟，读写由 `windive-rtc` 完成，设置和文件夹由两端界面提供。

## 开始

客户端调用 `skydive_recording_call`，一次一个 JSON 请求：

```json
{"version":1,"op":"plan","saveVideo":true,"includeMicrophone":true,"folder":"/home-folder/Movies/Skydive",
 "rotate":false,"rotationMinutes":5,"trailingSeconds":0.5,"id":"<UUID>",
 "now":{"year":2026,"month":7,"day":4,"hour":9,"minute":5,"second":7},"details":{"voice":true}}
```

关闭录像时返回 `{"plan":null}`。否则返回 `path`、`trailingSeconds` 和 `command`，客户端把 `command` 原样交给 `windive-rtc`。

- 文件名是 `Skydive-年-月-日_时-分-秒-<UUID 前 8 位>.mp4`，用本地时间。
- 后续分段叫 `<名字>.part-002.mp4`，日志叫 `<名字>.jsonl`。
- 续录时间限制在 0 到 60 秒，不是有效数字时用 0.5。分段时长限制在 1 到 1440 分钟，不是有效数字时用 5。

## 录制

`windive-rtc` 只在收到 `record` 后复制送出的画面、麦克风和解码后的模型语音，交给独立线程写盘。没有录像时不复制。创建文件也在这个线程里做。队列满、写盘失败或可用空间不到 2 GB 时只结束录像，并发一次 `recordingFailed`，`reason` 是 `overflow`、`write` 或 `space`。

- 文件里嵌入本次任务的文字（`moov/udta/dscp`）。这是用户自己写的内容，分享录像前要知道。语音会话没有任务文字，不写。录像默认关闭。
- 每两秒一个分片，结束后仍是分片文件。音轨是 128 kbps Opus，编辑表跳过编码器的前导帧。最后一帧持续到录像结束。
- 视频首帧比已经混好的声音早时，先把静音送进编码器补齐，这是我们自己的做法。官方只在两个声音包之间补静音，第一包跳过。
- 麦克风包比到达时刻早 200 毫秒以上时按原时间戳放置，已混完的部分丢弃。后面的包没有追上来时改按到达时刻放置；同一路声音的同一时刻只写一次。
- 日志除收发事件外还有 `video_start`、`video_part`、`video_end`（`saved`、`no_video` 或 `failed`）和 `rollout_end`。
- 第一个关键帧之前的内容不录。
- 声音按 20 毫秒一块混合，等 0.25 秒让晚到的包就位，溢出的采样截断到 16 位。
- 日志里 `memory.` 开头的事件只写类型、页号、修订号、条数、历史项种类和任务停下的原因，不写标题、文字、编号和密文（`core/src/recording/outline.rs`）。
- 收到 `finish` 后立即断开网络，继续录到续录时间结束。

夹具在 `tests/fixtures/recording`，三处回放。混音和 MP4 只有 cargo 测试。
