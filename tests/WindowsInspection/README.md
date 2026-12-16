# Windows Inspect 离线测试

在仓库根目录用 .NET 8 运行 `dotnet run --project tests/WindowsInspection`。项目只引用仓库源码和 .NET 8 自带的库。视频尺寸、多屏布局、SVIEW 和光标矩形来自共享 core，`../SessionCore.targets` 构建时用 cargo 编出 SkydiveCore 并复制到输出目录，因此默认测试也需要 Rust 和 C 编译器。默认测试使用可控时钟和子进程生成的合成 Annex B 数据，检查管道、选屏参数、帧归属、暂停、超时、多屏合成尺寸、缩略图路由和逐帧 SVIEW，不启动原生采集或联网。开头先用 System.Text.Json 经 C ABI 重放共享夹具 `core/tests/fixtures/inspection`（`skydive_inspection_call`）和 `core/tests/fixtures/display`（`skydive_display_call`），回复须与 core 的记录逐字段相同；再经 `SessionCore.PrefixOffset`（`skydive_frame_prefix_offset`）逐行重放 `core/tests/fixtures/frame/offsets.json`，即 STIME/SVIEW 前缀在接入单元里的位置（有前导 AUD 时放在其后）；`SKYDIVE_CORE_FIXTURES` 可改夹具根目录。

`--core` 额外调用本地 SkydiveCore，逐帧解析共享 Rust core 写入的 STIME 和 SVIEW。在 macOS 上可以用空的本地还原源和独立构建目录运行。

```sh
scratch=$(mktemp -d)
mkdir "$scratch/empty"
dotnet build tests/WindowsInspection --artifacts-path "$scratch/build" --source "$scratch/empty"
out="$scratch/build/bin/WindowsInspection/debug"
(cd core && cargo build --release --lib) && cp core/target/release/libSkydiveCore.dylib "$out/"
dotnet "$out/WindowsInspection.dll" --core
```

`--gpu` 仅适用于 Windows。在 VS 2022 x64 Native Tools 命令行运行以下命令。测试只传 `--pattern`，合成 1280×960 测试卡。普通进程保持运行，另一个进程输出一张高清 IDR。测试端模拟精确确认，检查普通帧恢复。默认优先硬件编码；运行前可用 `set SKYDIVE_VIDEO_ENCODER=software` 强制两路都使用软件编码，测试后用 `set SKYDIVE_VIDEO_ENCODER=` 取消。该模式检查 Annex B 参数集、IDR 与时间顺序，未解码像素。

```bat
set "out=%TEMP%\WindowsInspection-%RANDOM%"
dotnet build tests\WindowsInspection -o "%out%"
call clients\windows\BuildGpuVideo.cmd "%out%"
dotnet "%out%\WindowsInspection.dll" --gpu
```

## 接线约定

- 每次启动或更换显示器新建 `RealtimeInspection(RealtimeInspection.VideoSize(bounds.Size), bounds, deviceName)`，停止旧实例并取消旧视频任务。共享全部显示器时改用 `VideoSize(bounds.Size, scale, DisplayCore.Strip)` 求活动区，再传入 `DisplayLayout` 和光标选项，helper 合成缩略栏。高清帧的栏宽和活动区在 inspect 开始时由 core 的 `target` 给出，`DetailLayout` 随之更新。
- `NativeVideo.RunAsync` 的推帧回调用 `RealtimeInspection.CaptureTime(captureTicks)` 的 `FixedPoint` 写入 STIME，用 `Milliseconds` 登记帧。仅在传输接受后返回 `true`。坐标解析使用 `TryGetFrameSize`，高清帧上的命令先经 `Remap` 映射回普通帧（栏内点经 `skydive_display_remap` 落到普通帧的同一缩略图）。
- `SetPaused(true)` 停止向传输层提交，取消在途检查并清空帧归属。普通进程继续读管道。`SetPaused(false)` 只请求一次刷新，恢复时首张可发送帧必须是恢复后采集的 IDR。
- 静止时 `(长度 0, QPC 0)` 仅更新存活状态。检查提交后三秒内，只有完整匹配已提交高清帧 NTP 毫秒的事件才确认。未确认或超时的高清帧不参与坐标解析。
