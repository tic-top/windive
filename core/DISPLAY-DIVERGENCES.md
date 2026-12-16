# 视频尺寸、多屏布局、SVIEW 和光标：两端原先的差别

core（`src/display/`、`src/ffi_display.rs`，帧尺寸在 `src/inspection`，共享夹具 `tests/fixtures/display` 由 cargo、Swift `--mac-probe` 和 `Tests/WindowsInspection` 重放）按 `README.md` 的行为基准实现：原版 Mac Skydive 有记录的以原版为准（macOS baseline、macOS baseline），其余以 Swift 客户端为准。下表“原先”指 the previous implementation 的两端代码，每行给出 macOS、Windows 和 core 的做法。

## 尺寸与布局

| 项目 | macOS | Windows（原先） | core |
|---|---|---|---|
| 普通帧和高清帧尺寸 | `RealtimeInspection.swift` 的 `blocks/fit/videoSize/detailSize`，两轴预留缩略栏 | `RealtimeInspection.cs:81-108` 的 C# 副本，不支持缩略栏 | `inspection::geometry` 的 Swift 公式（见 `INSPECTION-DIVERGENCES.md`）。Windows 多屏时同样预留 112 栏，高清帧的栏宽和活动区由 `Inspection::target` 给出 |
| 点尺寸 | 屏幕点，原生像素另传 | 无点概念 | Windows 以物理像素除以显示器缩放（DPI/96）作点（`RealtimeInspection.DisplayScale`），布局边界仍用物理像素 |
| 多屏 | 可选 “Share all displays”，右栏或底栏缩略图（`MultiDisplay.swift`） | 只共享一块屏（`Windows/README.md` “用户一次只共享一块屏幕”） | `skydive_display_layout`，两端同一布局、命中和映射 |
| 显示器顺序 | 左、上、显示器标识 | 无 | 由宿主排序后传入。Windows 用左、上、设备名序数比较，设备名代替 `CGDirectDisplayID` |
| 坐标系 | `CGDisplayBounds` 全局点 | 无 | Windows 传物理虚拟桌面像素，SVIEW 的 x、y 同样是物理像素 |

## SVIEW

| 项目 | macOS | Windows（原先） | core |
|---|---|---|---|
| 单屏 | 不发 SVIEW（外层快照为空） | 屏幕数 ≥ 2 时只填 `view = 下标 + 1`，其余为零（`RealtimeControls.cs` `SnapshotView`） | 原版。Windows 单屏不再发 SVIEW |
| 多屏载荷 | 合成时读 `CGEvent` 位置，`view/cursor/x/y` | 无 | `skydive_display_view` 与 `skydive_display_view_payload`。Windows helper 在合成同一帧时读 `GetCursorPos`，随帧经管道交给 C# |

## 缩略图与切屏

| 项目 | macOS | Windows | 说明 |
|---|---|---|---|
| 缩略图来源 | 每秒一次 `SCScreenshotManager.captureImage`，按 tile 尺寸出图 | 每块屏一个 WGC 会话，每秒取最新帧，用 D3D11 VideoProcessor 缩放 | 平台 API 不同，矩形和刷新间隔相同，缩放滤波不逐像素一致 |
| 首帧缩略图 | 未就绪时只有边框 | 首帧最多等 1 秒再出带缩略图的帧 | 避免模型看到一帧空栏，超时后照常出帧 |
| 预看与选择 | `DisplayPointer` | `DisplayPointer`（C#） | 都调 `skydive_display_route`，规则相同 |
| 选择后等待 | 重启 SCK 流，`waitForFrame` 最多 2 秒 | 重启 helper（WGC 和硬编），最多 10 秒 | helper 冷启动包含编码器初始化，2 秒不够。两端都等新屏首帧送出才回执，排队的命令记 `skipped/stale_context` |

## 光标

| 项目 | macOS | Windows（原先） | core |
|---|---|---|---|
| 默认 | `includeUI=false`、`compositeCursor=false`：SCK `showsCursor=true`，模型指针窗留在画面 | WGC 不采集光标，模型指针窗排除（`GpuProbe.cpp` `IsCursorCaptureEnabled(false)`，`RealtimePointer.Windows.cs`） | 原版。Windows 默认采集系统光标并保留模型指针窗 |
| `includeUI` | 可选 | 无 | Windows 不提供，控制窗、用户指针、预览和标注层总是排除 |
| 合成箭头 | 排除指针窗，`showsCursor=false`，按 `CGEvent` 位置合成 `NSCursor.arrow` | 无 | 放置都用 `skydive_cursor_rect`。Windows 箭头为 `OCR_NORMAL`，按显示器 DPI 取尺寸，在黑白底各绘一次还原预乘 BGRA，热点取 `GetIconInfo`，图像与 `NSCursor.arrow` 不同 |
