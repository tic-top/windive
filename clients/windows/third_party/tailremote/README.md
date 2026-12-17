# TailRemote 编码器（AGPL-3.0）

来源：[LewisOrton/tailremote](https://github.com/LewisOrton/tailremote) 提交 `1337acd67440b6a2463724e3be6c0294875066b2`，`windows/host/media/` 的 `Encoder.*`、`EncoderSelection.*`、`Desktop.h` 与 `windows/host/SmallContainers.h`。许可证见同目录 `LICENSE`（GNU AGPL v3）。含这部分代码的视频助手按 AGPL 分发，对外发布前须同时公开对应源码。

用途：`NativeVideo.exe` 由 `tv::selectEncoder` 选编码器。它在采集所用显卡上试开每个 Media Foundation 编码器并实测 16 帧，均摊耗时不足一个帧周期且积压不超过一帧才算可用。采集显卡上没有可用编码器时再试其他显卡，最后用微软软件编码器。适配层见 `../../Capture/TailEncoder.h`。

本地改动（均标有 `OpenSkydive patch`）：

- `Encoder::poll`：异步 MFT 在两次提交之间完成的输出由调用方轮询取走，静止画面不会把最后一帧留在编码器里。
- `pendingNeedInput_` 由布尔改为计数，连续两次 `METransformNeedInput` 不再丢一次。
- `measure`：带 IDR NAL 的输出也算关键帧（不只看 `MFSampleExtension_CleanPoint`）；时间戳被改写的输出按提交顺序对应最早未出的帧；有一帧计时即可排名，探测帧被跳过不算失败；连发 16 帧后再轮询最多 300 ms 收取异步输出（Adreno 先收下整批输入，稍后才经事件交出输出，原版因此一帧也收不到）；每个候选打印 packets/empty/rewritten/timed 计数。2026-12-17 骁龙 X1-85 上原版判定 Adreno 编码器“No usable low-delay stream”而退到软件编码。
- 去掉 NVIDIA 的 `AVEncVideoMinQP=20`：测试机 的 RTX 4070 上 1024×682 合成画面的 P 帧 QP 固定在 20，旧助手约 15，简单画面更糊。
- 定义 `TAILREMOTE_UNTAGGED_COLOR` 时不在媒体类型上标 BT.709。我们的 NV12 由 D3D11 视频处理器按默认（BT.601）转换，与旧助手的码流保持一致。

`Desktop.h` 只为 `Encoder.h` 的声明保留，未编译 `Desktop.cpp`，`tv::formatHr` 由适配层提供。
