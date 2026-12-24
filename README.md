# Windive

**English** · [简体中文](README.zh-CN.md)　|　[Website](https://tic-top.github.io/windive/) · [Downloads](https://github.com/tic-top/windive/releases) · [Contributing](CONTRIBUTING.md) · [Apache-2.0 and AGPL-3.0](#license)

Give your Windows PC or Mac a task by voice or text. Windive streams the display you share to a realtime computer-use service and carries out the mouse and keyboard actions it receives. You can interrupt a task, review an action before allowing it, or stop the session from your keyboard.

**Windive** is the project name. Look for **OpenSkydive** in your applications, permissions and system tray.

| Windows | macOS |
| :---: | :---: |
| ![Windows floating bar with a typed task, Send and microphone buttons](docs/ui-snapshots/windows/composer-typing.png) | ![macOS task bar with a typed request](docs/ui-snapshots/macos/composer-typing.png) |

> [!IMPORTANT]
> Windive is an independent community project, not affiliated with or endorsed by OpenAI. The default service uses a non-public interface that may change or stop working. Signing in does not guarantee access. Follow your service provider’s terms.

## Install

Choose the newest [release](https://github.com/tic-top/windive/releases) that includes your platform. If a package is not listed, [build from source](#build-and-test-locally).

**Mac:** The legacy v0.1.0 ZIP was not notarized. If macOS rejects a download or moves it to the Trash, do not override the warning. [Build locally](#build-and-test-locally) or use a release explicitly marked **Developer ID signed and notarized**.

| Platform | Requirements | Install | Show the task bar |
| --- | --- | --- | --- |
| Windows x64 | Windows 10 build 19041 or later. Windows N editions need the Media Feature Pack. | Run `Windive-win-Setup.exe` as your normal user. | `Ctrl` + `Alt` + `Space` |
| macOS | macOS 14 or later, Apple silicon or Intel. | Open `Windive-macos-universal.dmg` and drag `OpenSkydive.app` into Applications. | `Option` + `Space` |

Upgrades keep your existing Mac shortcut. If the default conflicts with another app, check Settings for the active shortcut.

**Windows video:** Current source builds measure the hardware H.264 encoders on each GPU and use the Windows software encoder only when none of them works. A dedicated GPU is not required. Software encoding uses more CPU. Older installers may lack this fallback.

**Windows on Arm:** Use the same Windows installer. We tested a live session on a Snapdragon PC using [Windows 11 x64 emulation](https://learn.microsoft.com/en-us/windows/arm/apps-on-arm-x86-emulation). There is no native Arm64 installer.

## Your first task

1. **Connect.** For the default service, use a ChatGPT or Codex desktop app with its bundled sign-in helper. Choose **Open desktop app**, sign in with an eligible ChatGPT account, then **Check again**. An API key or standalone CLI is not a substitute.
2. **Choose what to share.** Start with a test desktop and hide personal information. On macOS, grant Screen Recording and Accessibility. Microphone access is only needed for voice.
3. **Try a small task.** Open a blank document, bring up the task bar and type “Write a three-item packing list in this document.” Press Enter or Return, or use the microphone. If asked to confirm an action, check its location and intent before choosing **Allow once**.

**Press `Esc` twice within one second to stop.** You can also press `Ctrl` + `Shift` + `.` on Windows or `⇧` + `⌘` + `.` on macOS. Stopping does not undo completed actions. Disconnect voice when finished; stopping a task can leave voice connected.

The service receives live screen video, task text, action results and, in voice mode, microphone audio. Actions run on your actual computer, not in a sandbox. To use a trusted [alternative service](docs/realtime-sd.md), set `SKYDIVE_SIGNAL` before launch to its full HTTPS URL (HTTP only on loopback). Custom endpoints do not receive your ChatGPT credentials.

If a session ends abnormally, the notice offers **发送诊断** (Send diagnostics). Only that click sends a redacted report with timings, error codes and device configuration, never task text, input, screen content or account data. [What a report contains](docs/diagnostics-report.md)

## Updates

Installed builds with the updater check [Windive Releases](https://github.com/tic-top/windive/releases) in the background. Right-click the menu bar or tray icon to check manually. When the signed update is ready, finish your task and choose **Restart and Update**.

**No update menu?** Older releases and portable Windows ZIPs need a one-time manual upgrade. Quit OpenSkydive, then run the Windows installer or replace the Mac app using the steps above. Do not copy a new executable into an old Windows folder. [How updates are signed](docs/updates.md)

## Build and test locally

From the repository root, use Rust 1.89+ via rustup and Node.js 20+. The first build downloads dependencies.

**macOS** — Install Xcode with the macOS 15 SDK or newer.

```sh
./build.sh
```

**Windows** — Use the VS 2022 x64 Native Tools prompt with C++, Windows SDK, C++/WinRT and .NET 8 SDK. Pick a new output folder.

```cmd
call clients\windows\BuildNative.cmd "%CD%\dist\win-x64" --desktop
```

**Both platforms** — Run a local replay with synthetic video. It checks the session, input acknowledgement and two click targets without signing in, reading your desktop or sending real input.

```sh
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
```

Look for `PASS local SD replay`. To start the app, open `dist/OpenSkydive.app` or `dist\win-x64\OpenSkydive.exe`.

## Inside Windive

The [Rust core](core/README.md) owns session state, command ordering and user takeover. The [Swift](clients/macos/) and [C# / C++](clients/windows/README.md) clients capture and encode video and execute native input. They share the [Rust WebRTC helper](clients/tailrtc/README.md) with Linux. For a request’s path through the code, start with the [state machine](core/APPLICATION.md) and [development guide (中文)](DEVELOPMENT.zh-CN.md).

Read the [contribution guide](CONTRIBUTING.md) and [code of conduct](CODE_OF_CONDUCT.md) before opening a PR. [Report security issues privately](SECURITY.md). Never attach real session traces or desktop recordings.

## License

Windive's own code defaults to [Apache-2.0](LICENSE). The Windows video helper `NativeVideo.exe` incorporates a modified [TailRemote encoder](clients/windows/third_party/tailremote/README.md). We distribute the entire helper under [GNU AGPL v3](clients/windows/third_party/tailremote/LICENSE).

For the helper's corresponding source and build scripts, download **Source code** for the matching [release](https://github.com/tic-top/windive/releases). Redistributors must provide corresponding source under the AGPL. See [NOTICE](NOTICE) for attribution and changes.

The `windive-rtc` helper also incorporates TailRemote code and is distributed under GNU AGPL v3. Other third-party components retain their own terms.
