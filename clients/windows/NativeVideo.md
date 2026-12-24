# Windows 原生视频源

在 VS 2022 x64 Native Tools 命令行进入 `clients/windows`，运行 `call .\BuildGpuVideo.cmd out`。需要 Windows SDK、C++/WinRT 和 Rust。脚本先用 cargo 构建 `../../core`，再把 `SkydiveCore.dll` 放进输出目录，`NativeVideo.exe` 运行时从自身目录加载它。将 `out\NativeVideo.exe` 与应用放在同一目录。编码器取自 TailRemote（AGPL-3.0），来源与本地改动见 [third_party/tailremote](third_party/tailremote/README.md)。

`NativeVideo.RunAsync(size, pattern, blue, frame, token)` 每个回调交付一个 Annex B 访问单元和 Windows QPC 计数。使用 `Stopwatch.GetElapsedTime(stamp)` 计算帧龄。显示器时间取 WGC 的 `SystemRelativeTime` 原值换算为 QPC，即 DWM 这一帧预定上屏的 vblank，通常比取帧时刻（`TryGetNextFrame` 后读的 QPC）晚不到一个刷新周期，与 Mac 的 SCK PTS/`displayTime` 同义（证据见 macOS baseline）。原始时间重复或倒退、换算后不递增的帧不提交。动作后的新鲜度判断和 STIME 都以同一个值为准，迟到的旧帧不会被改成取帧时间。父进程和检查帧只拒绝超前当前 QPC 两秒以上的时间，与助手的 `clockLead` 边界相同，所以帧龄可以是负数。合成时间取自绘制完成时。回调应尽快返回，以免管道反压。`NativeVideo.RequestKeyFrame()` 在下一次提交前请求硬件发出 IDR。取消由调用方捕获 `OperationCanceledException`。

WGC 时间超前不是时钟错误。AMD 610M 120 Hz 实测 74 帧中 70 帧超前，最大 9.93 ms；165 Hz 时三次各约 220 帧，超前中位 2.0–2.15 ms，时间与 DWM 的 vblank 完全对齐；Intel Iris Xe 60 Hz 自绘窗口交替运动、静止和重建采集池，4,595 帧中 7 帧自然超前超过 20 ms，最大 30.8943 ms。旧助手遇到第一帧超过 20 ms 就退出（`80070057`）。现在 20 ms 只用于记录一次诊断上下文，不重试或切换编码器。超前超过整个视频超时窗口（2 秒）仍作为时钟异常报 `clockLead`，不让异常值阻塞后续帧。这个边界是助手的保护策略，不是 Windows 承诺的上限。

`pattern=true` 时 640×480 绘制绿蓝卡，1600×1000 绘制动态文字。实时入口使用 `NativeVideo.RunAsync(inspection, false, ...)`，传入用户所选屏幕的设备名、物理边界和尺寸。父进程只启动一个 `NativeVideo.exe`，不换进程重试。助手在驱动所选屏幕的显卡上采集（按 `IDXGIOutput::GetDesc` 的 `HMONITOR` 匹配），测试卡或找不到时用第一块硬件显卡，没有硬件显卡时用 WARP，标准错误记一行 `adapter=`。编码器由 TailRemote 的 `tv::selectEncoder` 实测后选定：先试采集显卡上的硬件编码器，每个试编 16 帧，均摊耗时不足一个帧周期且积压不超过一帧才算达标；没有达标的再试其他显卡，都打不开时才用微软软件编码器。标准错误记一行 `encoder=`，打不开的候选各记一行原因。首帧前失败时父进程报“无法启动屏幕视频”，附助手的退出码和标准错误；首帧后退出时原样报告退出码和标准错误。Windows N 版需安装媒体功能包。

编码输出先按透传输入标识或原时间匹配。MFT 未交付样本时不消费提交；已完成的零字节样本表示跳帧，照常回收对应的提交。只有按序的 Baseline 输出且没有跳过提交的证据时，才对缺失或改写时间使用提交顺序。无法确认归属时报错，不向下游传错配的时间与画面。首个 IDR 之前不交付。请求的 IDR 被跳过或编成了 P 帧时，助手像刷新命令 `R` 一样取一帧比此刻更新的画面重新作为 IDR 提交。不重交被跳过的帧，因为编码器里可能已有更晚的帧，重交会让采集时间倒退。2026-12-17 骁龙 X Elite（Adreno X1-85）实屏测得，硬件编码器在操作后的强制关键帧附近会这样跳帧；旧助手当时以代码 3 退出并改用软件编码，服务端约 0.6 秒内返回 `internal_error` 并关闭会话。单帧模式（`single`）在约 2 秒内反复提交同一画面，直到得到 IDR。

`R`/`K` 等待请求之后采集并实际交付的 IDR。50 ms 没有新画面时一并重建 WGC 会话和帧池；创建失败间隔 100 ms 重试，创建成功却只有缓存画面时逐次延长等待，最多尝试 5 次。重复请求不能延长两秒的无进展期限。持续收到旧时间帧达 250 ms 也会触发恢复，只有空轮询的静止屏不受影响。同一台骁龙上，在旧 frame pool 上新建会话稳定返回 `E_UNEXPECTED`（`WinRT=8000ffff`），之后的光标开关返回 `RO_E_CLOSED`。光标开关失败时留到下次刷新再生效。

软件编码只是兜底，`tv::selectEncoder` 只在所有显卡的硬件编码器都打不开或测不出输出时才用它。2026-12-17 在旧 RTC 栈下（换成 TailRemote 编码和 windive-rtc 之前），同一台骁龙上强制软件编码（当时的 `SKYDIVE_VIDEO_ENCODER=software`，现已删除）的真实会话每次都在 `input.accepted` 之后约 0.1 秒收到 `internal_error` 并关闭；紧接着用同一份构建、同一屏幕的硬件编码对照，会话正常执行 20 多条指令。只用合成画面、minimal offer 的 `--realtime --pattern`（640×480）配软件编码可以正常运行。已逐项排除的原因：软件流在 macOS VideoToolbox 上整段解码无错，画面亮度与硬件流一致；每帧单 slice（编码类型设置前先设 `CODECAPI_AVEncSliceControlMode=2`、`AVEncNumWorkerThreads=1`）、去掉微软编码器写在首个 IDR 前的两个 SEI、改用 GPU 设备而不用 WARP 采集，三者都仍被拒；`K`/`R` 请求都能立即出 IDR；采集时间单调，编码耗时中位 9 ms。剩余位流差别只有 SPS 的 `log2_max_frame_num`（8，硬件为 4）、P 帧的 `nal_ref_idc`（3，硬件为 2）、`num_ref_idx_active_override`，以及 PPS 的初始 QP，都符合 H.264 规范。随后又做了三组实验，仍被拒：在助手里把软件流逐位改写成硬件的写法（去 SEI、`log2_max_frame_num` 改为 4、P 帧 `nal_ref_idc` 改为 2、去掉与 PPS 默认值相同的 override），改写后 SPS 与硬件流逐字节相同，VideoToolbox 解码仍无错；从 offer 去掉 `inspect`、`previews`、`drawing`、`command_extensions`、`frame_telemetry`；真实会话里改发 1024×682 合成画面。最后一组的硬件对照正常执行指令，所以拒收只跟编码器有关，与画面内容、offer 字段和位流头部都无关，剩下的差别在宏块层，客户端改不了，当时的结论是只能换一个软件编码器（例如 OpenH264）。换栈后在无显卡的 Hyper-V 虚拟机上复测，这一拒收没有再出现（见下段），不需要换编码器；硬件编码器的故障仍在硬件路径里恢复（见上两段）。

同一台骁龙上（旧 RTC 栈）强制软件编码、改编码尺寸重测：640×480、640×426 正常执行指令，720×480、800×534、800×600、960×640、1024×682、1024×688 都在 `input.accepted` 之后约 0.1 秒被关闭。随后一度让没有硬件 H.264 编码器的机器改用 `edge:512`。2026-12-24 在无显卡的 Hyper-V 虚拟机（RDP，WARP 加 `H264 Encoder MFT`）上用新栈复测：先按 512×340 跑了四次真实会话，随后临时跳过这一限制、按原尺寸 1024×682 软件编码跑了两次，六次都没有在 `input.accepted` 之后约 0.1 秒被关闭。原尺寸的两次里，一次执行完点击和输入并由 `computer.stop` 正常结束；另一次在首个点击后约 0.4 秒因指针被报告移到屏幕正中而交还控制，约 55 秒没有指令后由服务端关闭，与编码无关。所以这一限制已去掉，与 Mac 原版一致，任何编码器都按所选尺寸编码。两次读极小文字的任务里服务端都没有发出 `computer.inspect`，软件编码下的细节图仍未验证。`WindowsInspection --gpu` 打印 `softwareEncoderOnly=`（`MFTEnumEx` 找不到任何硬件 H.264 编码器时为真），只用于诊断。

旧版按显卡分两个助手：`NativeVideoNVIDIA.exe` 带 `NvOptimusEnablement` 导出，只用 NVIDIA；`NativeVideoAMD.exe` 用其他显卡，失败时父进程再以软件编码重启。原因是 测试机 上 NVIDIA 编码器只在带导出的进程里能激活，带导出的进程却激活不了 AMD 编码器（见 [Windows README](README.md#d3d11-与-media-foundation-实时探针)）。现在只有一个不带导出的 `NativeVideo.exe`，某块显卡的编码器打不开时 `tv::selectEncoder` 记下原因，接着试下一个候选。2026-12-17 在骁龙 X Elite（Adreno X1-85，x64 应用在 ARM64 上模拟运行）实测，旧通用助手能用上骁龙驱动提供的硬件编码器。

启用延迟监测时，父进程只给当前视频子进程设置 `SKYDIVE_PIPE_TIMING=1`。新助手给非空包的 32 位长度置最高位，在原有 12 或 22 字节头之后、H.264 之前附上小端 double（毫秒，编码提交到输出），该值不计入长度、不发往 WebRTC。旧助手没有此位时仍按原格式读取，编码耗时留空。未开启监测和心跳包的格式不变。

静止时管道的零长度、零时间戳包仅表示采集进程存活，不上传、不推进帧时钟，不能解除动作后的等待。高清检查单独启动一个助手进程。`BuildNative.cmd` 同时带上共享的 `SkydiveCore.dll`，在实际提交 WebRTC 前插入 STIME v3，共享全部显示器时附带 helper 给出的 SVIEW v1。

实屏 helper 的参数为 `--monitor 左 上 宽 高 设备名 stream|single B|G system|composite`，后接可选的 `栏宽 活动下标` 与每块显示器的 `左 上 宽 高`（按缩略图顺序，最多 16 块，活动屏须等于前面的边界）。`system` 采集系统光标，`composite` 关闭采集光标并合成箭头。带显示器列表时每包头部为 22 字节：长度 4、QPC 8、SVIEW 载荷 10（首字节为 0 表示无快照，心跳全零），否则保持 12 字节。缩略图首帧最多等 1 秒，之后约每秒刷新。`--compose-probe <目录>` 见 [Windows README](README.md#光标和多屏)。

## 本地合成测试

在 `clients/windows` 目录运行以下 PowerShell，使用独立临时目录。测试不调用主屏采集。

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

将 helper 放入应用目录，仅在测试进程设置 `SKYDIVE_FFMPEG` 指向本机 FFmpeg 绝对路径。使用经哈希校验的自包含构建。测试机 的 NuGet 源当时未提供 SIPSorcery 10.0.22，独立还原应用报 NU1102。三组运行均退出 0。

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

在有 `cl.exe` 的 x64 开发者 PowerShell 中运行 `.\NativeVideoTimeoutTest.ps1 -OutputDirectory (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))`。脚本仅在新的临时目录编译测试副本，使用第一块硬件显卡和 640×480 合成输入，禁止主屏入口。首个匹配输出后，逐次模拟无输入额度、纹理槽全忙、空轮询、陈旧时间戳。前两项设置模拟状态，后两项注入对应计数并暂停提交，用于检查两秒检测和错误输出，未调用 WGC。各项应退出 1，记录相应非零计数和 `failed=800705b4`。计数是轮询或事件次数，不能直接解释为丢帧数。该测试不能反推旧版主屏停帧的具体原因。

测试机 在 `测试机` 独立编译。未注入故障时两种尺寸各交付 420 帧，均为 60.00 FPS。640×480 首帧 2782.10 ms，P50/P95 2.00/2.16 ms。1600×1000 首帧 1573.85 ms，P50/P95 3.23/3.63 ms。

故障脚本耗时 34.575 s，退出 0。四个子进程都报告 `Video timeout 2s` 和 `failed=800705b4`，均为 `submitted=1 matched=1`。以下是超时时各项计数。

| 模拟条件 | emptyPolls | staleFrames | noCredit | noSlot | credits |
|---|---:|---:|---:|---:|---:|
| 空轮询 | 129 | 0 | 1 | 0 | 1 |
| 陈旧帧 | 0 | 129 | 1 | 0 | 1 |
| 无输入额度 | 0 | 0 | 1952 | 0 | 0 |
| 纹理槽全忙 | 0 | 0 | 1 | 1944 | 1 |
