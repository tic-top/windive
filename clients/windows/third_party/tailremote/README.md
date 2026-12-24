# TailRemote 采集与编码（AGPL-3.0）

来源：[LewisOrton/tailremote](https://github.com/LewisOrton/tailremote) 提交 `1337acd67440b6a2463724e3be6c0294875066b2`，`windows/host/media/` 的 `GraphicsCapture.h`、`Encoder.*`、`EncoderSelection.*`、`Desktop.h` 与 `windows/host/SmallContainers.h`。许可证见同目录 `LICENSE`（GNU AGPL v3）。含这部分代码的视频助手按 AGPL 分发，对外发布前须同时公开对应源码。

`GraphicsCapture.h` 是从上游 `GraphicsCapture` 的会话清理和 `read` 最新帧回调改写的 C++/WinRT 适配版，不是原文件。主屏和缩略图共用 `tv::CapturePool`，按各自池深有界取帧，回调内借用原帧，返回或抛错都关闭帧。主屏先读 `SystemRelativeTime`，仅在新帧复制成功后更新待编码时间。重建失败时不再轮询已关闭的池。保留本地显示器校验、QPC 换算、R 刷新与节拍，不引入上游的事件等待、边框设置或 `DesktopCapture` 的缓存重绘路径。

用途：`NativeVideo.exe` 由 `tv::selectEncoder` 选编码器。它在采集所用显卡上试开每个 Media Foundation 编码器并实测 16 帧，均摊耗时不足一个帧周期且积压不超过一帧才算可用。采集显卡上没有可用编码器时再试其他显卡，最后用微软软件编码器。适配层见 `../../Capture/TailEncoder.h`。

WARP 没有 D3D11 视频处理器时不能要求 `D3D11_CREATE_DEVICE_VIDEO_SUPPORT`。这个路径由 Direct2D 缩放和合成，`CapturePolicy.h` 沿用上游 `windows/host/media/CapturePolicy.h` 的 BGRA 分块转换方式，采用本项目原软件路径的 BT.601 有限范围系数，按映射行距读取。复用上游 `selectNv12Encoder` 和 `encodeNv12`，仍先试可用硬编，最后才是系统软件 MFT。没有引入另一套编码器。软件 MFT 的合成验证不能证明官方完整会话接受其位流。

编码器的本地改动：

- `Encoder::poll`：异步 MFT 在两次提交之间完成的输出由调用方轮询取走，静止画面不会把最后一帧留在编码器里。
- `pendingNeedInput_` 记录 `METransformNeedInput` 次数。流式采集每次轮询后读取实际额度，暂无额度时仍处理控制消息、替换待发画面，不推进发送节拍。异步提交后只排空已就绪的事件，不阻塞等待下一个事件。选型与单帧探针若首次提交时没有额度，最多等待两秒。
- 本地 `EncoderOutput.h` 只登记 MFT 接受的输入。选型与正式编码使用同一套输出匹配，区分未交付样本和已完成的零字节样本，优先使用透传的输入标识，其次是样本时间。无从确认归属时不猜测乱序帧的时间。
- `measure`：带 IDR NAL 的输出也算关键帧（不只看 `MFSampleExtension_CleanPoint`）；有一帧计时即可排名，探测帧被跳过不算失败；连发 16 帧后再轮询最多 300 ms 收取异步输出（Adreno 先收下整批输入，稍后才经事件交出输出，上游版本因此一帧也收不到）；每个候选打印 packets/empty/rewritten/timed 计数。2026-12-17 骁龙 X1-85 上上游版本判定 Adreno 编码器“No usable low-delay stream”而退到软件编码。
- 去掉 NVIDIA 的 `AVEncVideoMinQP=20`：测试机 的 RTX 4070 上 1024×682 合成画面的 P 帧 QP 固定在 20，旧助手约 15，简单画面更糊。
- 关键帧间隔 H.264 与 HEVC 相同，取 7200 帧和 240 秒中较短的一个，并设 `AVEncVideoMaxQP=39`（`core/src/capture/encoder.rs`）。编码器不支持该属性时忽略。
- `setBitrate` 改码率时同时把 `AVEncCommonBufferSize` 改成新码率的半秒。
- 定义 `TAILREMOTE_UNTAGGED_COLOR` 时不在媒体类型上标 BT.709。我们的 NV12 由 D3D11 视频处理器按默认（BT.601）转换，与旧助手的码流保持一致。

`Desktop.h` 只为 `Encoder.h` 的声明保留，未编译 `Desktop.cpp`，`tv::formatHr` 由适配层提供。
