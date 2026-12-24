# Windive

[English](README.md) · **简体中文**　|　[项目主页](https://tic-top.github.io/windive/zh-CN.html) · [下载](https://github.com/tic-top/windive/releases) · [参与贡献](CONTRIBUTING.md) · [Apache-2.0 和 AGPL-3.0](#许可证)

用语音或文字给 Windows 电脑或 Mac 下达任务。Windive 把你共享的屏幕实时传给服务端，再在本机执行返回的鼠标和键盘操作。你可以随时接管，核对需要确认的动作，或用快捷键停止会话。

**Windive** 是项目名。安装后，在应用列表、系统权限和托盘里找 **OpenSkydive**。

| Windows | macOS |
| :---: | :---: |
| ![Windows 浮条中已输入任务，右侧是发送和麦克风按钮](docs/ui-snapshots/windows/composer-typing.png) | ![macOS 浮条，已输入文字任务](docs/ui-snapshots/macos/composer-typing.png) |

> [!IMPORTANT]
> Windive 是独立社区项目，与 OpenAI 无隶属关系，也未获其背书。默认服务使用未公开的接口，可能变更或停用。能登录不代表有服务权限，使用时请遵守服务提供方的条款。

## 安装

在 [Releases](https://github.com/tic-top/windive/releases) 选择包含对应系统安装包的最新版本。还没有对应安装包时，可以[从源码构建](#本地构建与测试)。

**Mac 用户注意：**旧版 v0.1.0 压缩包未经 Apple 公证。如果系统拒绝打开或将应用移到废纸篓，请不要绕过安全提示。可以[在本机从源码构建](#本地构建与测试)，或选用明确标注「已通过 Developer ID 签名和 Apple 公证」的版本。

| 平台 | 运行要求 | 安装方法 | 唤出浮条 |
| --- | --- | --- | --- |
| Windows x64 | Windows 10 内部版本 19041 或更高。Windows N 版需要安装媒体功能包。 | 用普通用户运行 `Windive-win-Setup.exe`。 | `Ctrl` + `Alt` + `Space` |
| macOS | macOS 14 或更高，支持 Apple 芯片和 Intel。 | 打开 `Windive-macos-universal.dmg`，将 `OpenSkydive.app` 拖到「应用程序」。 | `Option` + `Space` |

Mac 升级会保留原有快捷键。若默认组合键与其他应用冲突，请以设置中显示的组合键为准。

**Windows 视频：** 当前源码构建的版本实测各显卡的 H.264 硬件编码器后选用。所有硬件编码器都不可用时，程序会自动使用 Windows 软件编码器，不要求独立显卡。软件编码会增加 CPU 负载。旧安装包可能不支持这一功能。

**Windows on Arm：** 骁龙电脑使用同一个 Windows 安装包。我们已在一台骁龙电脑上通过 Windows 11 [模拟运行 x64 应用](https://learn.microsoft.com/zh-cn/windows/arm/apps-on-arm-x86-emulation)，实测完成了实时会话。暂无原生 ARM64 安装包。

## 第一个任务

1. **连接服务。** 默认服务需要带登录助手的 ChatGPT 或 Codex 桌面版。点击 **Open desktop app**，用有服务权限的 ChatGPT 账号登录，再点 **Check again**。单独安装 CLI 或配置 API 密钥不能替代这一步。
2. **选择共享范围。** 建议先用测试桌面，收起私人信息。macOS 需要授予屏幕录制和辅助功能权限，只有语音模式需要麦克风。
3. **试一个小任务。** 打开空白文档，唤出浮条，输入「在这份文档里写三条出行物品清单」，按回车发送。也可以点麦克风直接说。遇到确认提示时，先核对标记位置和动作，再决定是否点 **Allow once**。

**一秒内连按两次 `Esc` 可以停止。** 也可以在 Windows 按 `Ctrl` + `Shift` + `.`，在 macOS 按 `⇧` + `⌘` + `.`。停止不能撤销已执行的操作。停止任务后语音可能仍然连接，用完请断开语音。

服务端会收到共享屏幕的实时视频、任务文字和动作回执，语音模式还会发送麦克风音频。操作直接在你的电脑上执行，不在沙盒里。若使用[其他兼容服务](docs/realtime-sd.md)，请在启动前将 `SKYDIVE_SIGNAL` 设为可信服务的完整 HTTPS 地址（仅回环地址允许 HTTP）。客户端不会把 ChatGPT 登录凭据发给自定义端点。

会话异常结束时，通知里有 **发送诊断** 按钮。只有点了才会发送一份脱敏报告，内容是计时、错误码和设备配置，不含任务文字、输入内容、屏幕画面或账号信息。[报告包含哪些内容](docs/diagnostics-report.md)

## 更新

带更新功能的安装版会在后台检查 [Windive Releases](https://github.com/tic-top/windive/releases)。右键点击菜单栏或托盘图标也可以手动检查。新版下载并验签后，完成手头的任务，再点 **Restart and Update**（重启并更新）。

**找不到更新菜单？** 旧版和 Windows 便携 ZIP 版需要先手动升级一次。选择 **Quit OpenSkydive** 退出，再按上面的安装说明运行 Windows 安装程序，或替换 Mac 应用。不要只替换旧文件夹里的 EXE。[更新签名与发布流程](docs/updates.md)

## 本地构建与测试

从仓库根目录运行。两端都需要通过 rustup 安装的 Rust 1.89+ 和 Node.js 20+，首次构建会下载依赖。

**macOS**：安装带 macOS 15 或更高版本 SDK 的 Xcode。

```sh
./build.sh
```

**Windows**：安装 VS 2022 的 C++ 工作负载、Windows SDK、C++/WinRT 和 .NET 8 SDK。打开 x64 Native Tools 命令提示符，选择一个新输出目录。

```cmd
call clients\windows\BuildNative.cmd "%CD%\dist\win-x64" --desktop
```

**两端通用**：用合成视频在本机回放，检查会话、输入确认和两次目标点击。无需登录，不读取真实桌面，也不发送真实输入。

```sh
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
```

看到 `PASS local SD replay` 即为通过。打开 `dist/OpenSkydive.app` 或 `dist\win-x64\OpenSkydive.exe` 即可启动应用。

## 项目结构与贡献

[Rust 核心](core/README.md)负责会话状态、命令顺序和用户接管。[Swift 客户端](clients/macos/)和 [C# / C++ 客户端](clients/windows/README.md)负责视频采集、编码和系统输入，与 Linux 共用 [Rust WebRTC 进程](clients/tailrtc/README.md)。想了解一次任务经过哪些代码，可从[状态机](core/APPLICATION.md)和[开发与验证指南](DEVELOPMENT.zh-CN.md)开始。

提交 PR 前请阅读[贡献指南](CONTRIBUTING.md)和[行为准则](CODE_OF_CONDUCT.md)。[安全问题请私下报告](SECURITY.md)，不要附上真实会话轨迹或桌面录像。

## 许可证

Windive 自有代码默认采用 [Apache-2.0](LICENSE)。Windows 视频助手 `NativeVideo.exe` 包含修改过的 [TailRemote 编码器](clients/windows/third_party/tailremote/README.md)，整个视频助手按 [GNU AGPL v3](clients/windows/third_party/tailremote/LICENSE) 分发。

在[发布页](https://github.com/tic-top/windive/releases)找到对应版本，下载 **Source code** 即可获得视频助手的对应源码和构建脚本。再分发视频助手时，须按 AGPL 提供对应源码。来源和修改记录见 [NOTICE](NOTICE)。

`windive-rtc` 也包含 TailRemote 代码，整个进程按 GNU AGPL v3 分发。其他第三方组件保留各自的许可条款。
