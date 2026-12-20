# Linux 合成屏验收

当前 Linux 客户端是 [统一 RTC 的只读命令行宿主](../tailrtc/README.md)，不能登录官方服务或执行远程输入。以下测试不使用真实对话、麦克风、音箱或系统输入。

## 离线检查

在仓库根目录运行。需要 Node.js 22、FFmpeg 及 libx264；C 测试还需要 Rust 和固定版本的 TailRemote 检出。Mac 也可以运行。

```sh
node --test clients/linux/*.test.mjs
TAILREMOTE_DIR=/path/to/tailremote bash clients/linux/build-capture.sh --test
```

第一条用 FFmpeg 生成和解码合成 Baseline H.264，测试分片分帧、时间、关键帧、颜色、冻结和显示器隔离。第二条执行真实 Rust 节拍和 C 采集逻辑，用模拟时钟与 TailRemote 回调，不是 Linux GPU 实测。

## Linux 实机：独立无头测试环境

只在专用测试用户的独立无头 Hyprland 实例运行，不能从日常桌面运行，不能复制或软链接现有桌面的套接字。探针不会创建显示器、切换屏幕或更改桌面配置。准备条件：

- 在启动测试实例之前，由测试环境以 `mktemp -d /tmp/windive-screen-XXXXXXXX` 创建该用户专有的 `XDG_RUNTIME_DIR`，权限 `0700`。测试实例和运行探针的非图形终端使用同一目录、`WAYLAND_DISPLAY=wayland-N` 和 `HYPRLAND_INSTANCE_SIGNATURE`。不要设置 `WAYLAND_SOCKET`。
- `hyprctl -j instances` 中唯一的实例和 Wayland 套接字相符；`hyprctl -j monitors all` 只有一个 `HEADLESS-N` 输出，缩放 1、无旋转、宽高为 320 至 4096 的偶数，刷新率 24 至 240 Hz。不要启动终端窗口、面板、壁纸、通知或其他客户端。测试期间保持实例独占；定期检查不能代替隔离。
- 准备 VA-API 或 NVENC H.264 Baseline、支持 `wlr-screencopy` 的 Hyprland、带 Wayland 支持的 FFplay、FFmpeg 和 [Linux 构建依赖](../tailrtc/README.md)。

```sh
TAILREMOTE_DIR=/path/to/tailremote bash clients/linux/build-capture.sh
node clients/linux/screen-probe.mjs --isolated-headless
```

默认使用 `.build/tailrtc/target/release/windive-capture`，也可将 `WINDIVE_BIN` 指向存放已构建助手的目录。探针先运行 `--check`，再用 FFplay 绘制无声合成卡，核对窗口进程、随机标题、全屏尺寸和图层后才调用生产 `--display` 采集。全程只在内存中处理码流，不启动信令或联网。输出与窗口状态每半秒复查；失去隔离则终止。

通过条件：第一帧和 `K` 后的新关键帧都有 Baseline SPS/PPS 和 IDR，`K` 至新 IDR 不超过 500 ms；PTS 严格递增且不晚于收帧。预热 1 秒，随后按 PTS 至少采样 4 秒，平均帧率在目标的 80% 至目标加 1 FPS 之间，目标为刷新率和 60 的较小值，收帧帧龄 P95 小于 500 ms。逐帧解码核对帧数、方向、固定颜色和至少四次动态颜色切换。帧龄从 TailRemote 交付的帧时间算起，不包含模型或网络延迟。

`PASS` 为通过，`SKIP`（退出 77）表示平台、依赖或隔离前提不满足，不计入真机覆盖；`FAIL`（退出 1）表示检查或采集失败。成功只证明当前测试输出使用的路径，不能证明 DMA-BUF 已启用，也不代表物理桌面、多屏、语音硬件或公网会话已验证。
