# Windows 原生视频源

在 VS 2022 x64 Native Tools 命令行进入 `clients/windows`，运行 `call .\BuildGpuVideo.cmd out`。需要 Windows SDK、C++/WinRT 和 Rust。脚本先用 cargo 构建 `../../core`，再把 `SkydiveCore.dll` 放进输出目录，两个程序运行时从自身目录加载它。将 `out\NativeVideoNVIDIA.exe` 和 `out\NativeVideoAMD.exe` 与应用放在同一目录。`BuildGpuProbe.cmd` 仍单独构建性能探针。

`NativeVideo.RunAsync(size, pattern, blue, frame, token)` 每个回调交付一个 Annex B 访问单元和 Windows QPC 计数。使用 `Stopwatch.GetElapsedTime(stamp)` 计算帧龄。显示器时间取自 WGC 的 `SystemRelativeTime`，换算为 QPC。它若晚于取帧时刻（`TryGetNextFrame` 后读的 QPC），超前不超过 20 ms 时截到取帧时刻，超过则报错，因此不会发出未来时间。2026-12-16 测试机 实测（AMD 610M，DISPLAY1，一次覆盖测试卡的实时运行）74 帧中有 70 帧（94.6%）被截，超前中位 8.29 ms、P95 9.33 ms、最大 9.93 ms。超前几乎每帧稳定在约 8 ms，是系统性偏移而不是抖动，所以截断后的 STIME 和帧龄比 WGC 原值晚约 8 ms。动作后的新鲜度判断和 STIME 都以截断后的值为准。原因未证实：8.3 ms 正好是 120 Hz 的一个刷新周期，`SystemRelativeTime` 可能是 DWM 这一帧预定上屏（vblank）的时刻，而不是合成完成的时刻。这一次只测了一台机器，不能当作其他机器的上限。合成时间取自绘制完成时。回调应尽快返回，以免管道反压。`NativeVideo.RequestKeyFrame()` 在下一次提交前请求硬件发出 IDR。取消由调用方捕获 `OperationCanceledException`。

`pattern=true` 时 640×480 绘制绿蓝卡，1600×1000 绘制动态文字。实时入口使用 `NativeVideo.RunAsync(inspection, false, ...)`，传入用户所选屏幕的设备名、物理边界和尺寸。首帧前依次尝试 NVIDIA 专用助手、通用助手，再使用 WARP 和 Windows 自带的 H.264 软件编码器。软件编码可能增加 CPU 负载，Windows N 版需安装媒体功能包。

交付首帧后，若编码器输出空样本（`empty_sample`）或时间戳无法对应提交帧（`unmatched_pts`），助手丢弃该输出，记录帧计数和时间戳，以代码 3 退出。父进程只对这一类故障尝试一次全新的软件编码进程，保留原会话与选屏，重新要求带 SPS/PPS 的 IDR 首帧。不猜测时间戳，不重放输入，取消、普通进程退出或消费帧的回调报错时不重试。

`NativeVideoAMD.exe` 是应用自带的通用视频助手，不是 AMD 驱动。旧版只尝试 AMD 和 Intel，可能在高通 Adreno 上报告 `0x887A0002`（`DXGI_ERROR_NOT_FOUND`）。新版跳过软件适配器和由专用助手处理的 NVIDIA，按每块设备的 LUID 查询 Media Foundation 的 NV12 → H.264 硬件编码器，跳过没有匹配编码器的设备。x64 进程能否使用骁龙驱动提供的编码器仍需实机验证。在新版应用输出目录用 PowerShell 强制测试软件路径，不采集桌面：

```powershell
$previous = $env:SKYDIVE_VIDEO_ENCODER
try {
    $env:SKYDIVE_VIDEO_ENCODER = 'software'
    .\OpenSkydive.exe --rtc-loopback
} finally {
    $env:SKYDIVE_VIDEO_ENCODER = $previous
}
```

启用延迟监测时，父进程只给当前视频子进程设置 `SKYDIVE_PIPE_TIMING=1`。新助手给非空包的 32 位长度置最高位，在原有 12 或 22 字节头之后、H.264 之前附上小端 double（毫秒，编码提交到输出），该值不计入长度、不发往 WebRTC。旧助手没有此位时仍按原格式读取，编码耗时留空。未开启监测和心跳包的格式不变。

静止时管道的零长度、零时间戳包仅表示采集进程存活，不上传、不推进帧时钟，不能解除动作后的等待。高清检查会单独启动编码器，也支持软件编码。`BuildNative.cmd` 同时带上共享的 `SkydiveCore.dll`，在实际提交 WebRTC 前插入 STIME v3，共享全部显示器时附带 helper 给出的 SVIEW v1。

实屏 helper 的参数为 `--monitor 左 上 宽 高 设备名 stream|single B|G system|composite`，后接可选的 `栏宽 活动下标` 与每块显示器的 `左 上 宽 高`（按缩略图顺序，最多 16 块，活动屏须等于前面的边界）。`system` 采集系统光标，`composite` 关闭采集光标并合成箭头。带显示器列表时每包头部为 22 字节：长度 4、QPC 8、SVIEW 载荷 10（首字节为 0 表示无快照，心跳全零），否则保持 12 字节。缩略图首帧最多等 1 秒，之后约每秒刷新。`--compose-probe <目录>` 见 [Windows README](README.md#光标和多屏)。

## 本地合成测试

在 `clients/windows` 目录运行以下 PowerShell，使用独立临时目录。可只复制一个 helper 隔离 GPU。测试不调用主屏采集。

```powershell
$check = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
dotnet new console -n Check -o $check --framework net8.0 --no-restore
Copy-Item Capture\NativeVideo.cs,Core\DisplayCore.cs $check
Copy-Item Probes\NativeVideoTest.cs "$check\Program.cs"
dotnet build "$check\Check.csproj" -c Release -p:DefineConstants=NATIVE_VIDEO_TEST -o "$check\out"
Copy-Item out\NativeVideo*.exe,out\SkydiveCore.dll "$check\out"
dotnet "$check\out\Check.dll"
```

每种尺寸取 420 帧，前 120 帧预热。FPS 以其余 300 帧的采集时间跨度计算，P50/P95 包含 GPU 转换、编码、管道和 C# 校验。第 60 帧后更新颜色，第 151 帧后请求关键帧。检查参数集顺序、时间戳、关键帧和取消。像素颜色与 WebRTC 收发需另跑完整应用的合成回环。

## 测试机 合成结果

2026-12-16，Windows x64，SDK 8.0.428。每张卡先跑绿蓝卡，再启动新进程跑动态文字。首帧包括进程启动。每组仅一次启动，最大观测值 2918.96 ms 不能当作超时上限。

| GPU | 尺寸 | 首帧 ms | FPS | P50 ms | P95 ms |
|---|---|---:|---:|---:|---:|
| NVIDIA | 640×480 | 2918.96 | 59.98 | 1.96 | 2.12 |
| NVIDIA | 1600×1000 | 1586.37 | 60.00 | 3.28 | 3.62 |
| AMD | 640×480 | 2645.89 | 60.00 | 4.47 | 4.84 |
| AMD | 1600×1000 | 1376.62 | 60.00 | 10.50 | 11.10 |

四组各回调 420 帧，零基索引 151 均收到含 SPS/PPS 的 IDR。两进程退出码 0，标准错误为空。该轮使用初版 C# 取消逻辑，随后增加了阻塞读取超时终止子进程的保护。以上未测真实主屏、网络或解码。

## rtc11 本机回环

将两份 helper 放入应用目录，仅在测试进程设置 `SKYDIVE_FFMPEG` 指向本机 FFmpeg 绝对路径。使用经哈希校验的自包含构建。测试机 的 NuGet 源当时未提供 SIPSorcery 10.0.22，独立还原应用报 NU1102。三组运行均退出 0。

| 参数 | 进程耗时 | 结果 |
|---|---:|---|
| `--rtc-loopback` | 5.009 s | 解码绿蓝两个目标，四条有序回执通过 |
| `--rtc-loopback --stats` | 14.924 s | 8.0002 s 收 481 帧，60.123 FPS，4042.42 kbps |
| `--rtc-loopback --stats --steady` | 33.876 s | 20.0008 s 收 1200 帧，59.997 FPS，4000.14 kbps |

两组 stats 只统计合成流接收帧与载荷。短窗口按收到的帧数除以经过时间计算，边界多计一帧可略高于 60。未测跨机传输、真实主屏帧龄或显示端延迟。

## 独立主屏验证

在 `clients/windows` 目录用 PowerShell 创建独立工程，`$helpers` 指向已编译的 rtc11 目录。主工程不定义 `NATIVE_VIDEO_MONITOR`。

```powershell
$check = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $check
Copy-Item Capture\NativeVideo.cs,Probes\NativeVideoMonitor.cs,Core\DisplayCore.cs $check
Copy-Item NativeVideoMonitor.csproj.in "$check\Monitor.csproj"
dotnet build "$check\Monitor.csproj" -c Release -o "$check\out"
Copy-Item "$helpers\NativeVideo*.exe","$helpers\SkydiveCore.dll" "$check\out"
dotnet "$check\out\Monitor.dll" --pattern
dotnet "$check\out\Monitor.dll" --local
```

`--pattern` 用独立动态纹理验证编码管道，不读取主屏。`--local` 显示自绘卡，用户点选主屏后才调用 `NativeVideo.RunAsync` 的 `pattern=false` 路径。90 秒没有选择时输出 `selection_timeout capture=off`，退出码 3。程序不置顶，不切换桌面。关闭窗口或点击 Stop 取消。测试不加载信令、WebRTC、模型或解码器，码流仅在本机进程和匿名管道中流动，回调只保留计数、长度和时延。

`affinity` 是自绘窗口显示亲和性，`visible` 统计三个采样点都命中自绘窗口的次数，`checks` 是抽样总次数。抽样不能证明 WGC 编码内容可见。首帧后绘制约 10 秒，再停止绘制约 5 秒。`still` 指自绘窗口停止更新，其他窗口仍可能更新。`--pattern` 的 GPU 纹理始终运动，不能据此判断 WGC 静止超时。源连续两秒无新帧或无编码提交额度会报错，两种原因共用一条错误。FPS 按同组采集 QPC 首尾跨度计算，停帧时结合样本数、跨度和错误判断。

rtc11 的 `--rtc-loopback` 两端均绑定 `IPAddress.Loopback`，通过进程内 `AnswerAsync` 交换 SDP。跨设备需要独立的合成发送端与接收端、经双方确认的信令交换和互通的网络候选地址。现有入口不能直接跨机使用。验证程序没有开放端口或更改防火墙。

### 测试机 实测

2026-12-16，单显示器 2560×1600，165 Hz。控制台和进程会话相同，但 `GetUserObjectInformation(UOI_NAME)` 确认线程桌面与当前输入桌面不同。两份 helper 与 rtc11 哈希一致。

- `--pattern` 退出 0，首帧 2889.71 ms，共 903 帧。前段 603 帧，60.00 FPS，P50/P95 3.28/3.51 ms，最大间隔 18.11 ms。自绘窗口停画后 GPU 合成纹理继续运动，300 帧，60.00 FPS，P50/P95 5.34/6.46 ms。
- `--local` 运行 90.322 s，退出 3。`affinity=0`，`selection_timeout capture=off checks=3525 visible=0 draws=3527`。没有一次抽样的三个点都命中自绘窗口。桌面不一致和遮挡都可能影响可见性，无法据此定位到某个窗口。
- 首轮未收到用户选屏，WGC 保持关闭。90 秒是等待选择的时间。
- 第二轮经用户单次明确授权，在核验独立程序路径、命令、PID、窗口标题及按钮归属后，使用 UI Automation 调用一次主屏选择按钮。进程总耗时 64.775 s（含选择等待），退出 1。选中后 3408.02 ms 交付首帧，125363 字节，取帧到 C# 回调 14.92 ms。之后报 `No fresh capture or encoder credit for 2s`、`failed=800705b4`。只有一个样本，无法计算稳态 FPS 或有代表性的延迟分位数。
- 第二轮选择前 `checks=2355 visible=0 draws=2357`，采集期间 `checks=220 visible=0 draws=220 count=1`。超时发生在窗口仍在绘制时，未进入停画阶段。无法确认绘制结果抵达主屏，错误也不能区分 WGC 没有新帧和编码器没有输入额度。需在输入桌面与进程桌面一致、自绘窗口可见时重测，才能验证持续帧率和静止行为。

## rtc12 合成回归

对 rtc11 副本仅替换应用 DLL 和 PDB，485 项 SHA256 全部匹配。两次 `--rtc-loopback` 都成功解码两个目标并收到四条有序回执，耗时分别为 25.675 s 和 4.700 s。首次较慢的原因未确定。`--rtc-loopback --stats --steady` 进程耗时 33.940 s，20.0173 s 内收到 1201 帧，59.998 FPS、3999.17 kbps。三次退出码均为 0。

## 合成超时诊断

在有 `cl.exe` 的 x64 开发者 PowerShell 中运行 `.\NativeVideoTimeoutTest.ps1 -OutputDirectory (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))`。脚本仅在新的临时目录编译测试副本，使用 NVIDIA 和 640×480 合成输入，禁止主屏入口。首个匹配输出后，逐次模拟无输入额度、纹理槽全忙、空轮询、陈旧时间戳。前两项设置模拟状态，后两项注入对应计数并暂停提交，用于检查两秒检测和错误输出，未调用 WGC。各项应退出 1，记录相应非零计数和 `failed=800705b4`。计数是轮询或事件次数，不能直接解释为丢帧数。该测试不能反推旧版主屏停帧的具体原因。

测试机 在 `测试机` 独立编译。未注入故障时两种尺寸各交付 420 帧，均为 60.00 FPS。640×480 首帧 2782.10 ms，P50/P95 2.00/2.16 ms。1600×1000 首帧 1573.85 ms，P50/P95 3.23/3.63 ms。

故障脚本耗时 34.575 s，退出 0。四个子进程都报告 `Video timeout 2s` 和 `failed=800705b4`，均为 `submitted=1 matched=1`。以下是超时时各项计数。

| 模拟条件 | emptyPolls | staleFrames | noCredit | noSlot | credits |
|---|---:|---:|---:|---:|---:|
| 空轮询 | 129 | 0 | 1 | 0 | 1 |
| 陈旧帧 | 0 | 129 | 1 | 0 | 1 |
| 无输入额度 | 0 | 0 | 1952 | 0 | 0 |
| 纹理槽全忙 | 0 | 0 | 1 | 1944 | 1 |
