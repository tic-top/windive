# Contributing to Windive

欢迎用中文或英文反馈问题、改进文档或提交代码。请先读[中文说明](README.zh-CN.md)和[开发与验证指南](DEVELOPMENT.zh-CN.md)。测试只用合成数据，不要上传真实桌面或账户记录。安全问题请按[安全政策](SECURITY.md)私下报告。

Windive is the project name. The application, executable and bundle identifiers keep the name **OpenSkydive**. Please use the existing names when changing code or writing instructions.

## Start with a small change

- **Report a bug** using the issue form. Include your OS, application version or commit, installation method, and steps that reproduce the problem with synthetic data. For video issues, include the GPU model.
- **Suggest a feature** by describing the task you want to complete. For a large change, discuss the use case in an issue before starting implementation.
- **Improve the docs** by updating [English](README.md) and [简体中文](README.zh-CN.md) together. Check links and commands from a clean checkout.

Follow the [Code of Conduct](CODE_OF_CONDUCT.md). Do not include real screen recordings, task text, credentials, account IDs or raw session traces in a report. Use [private reporting](SECURITY.md) for security concerns.

## Build and test locally

Run commands from the repository root. The replay probe starts a local service, sends synthetic video and checks command receipts. It needs neither a ChatGPT account nor a model API key. A passing replay does not establish access to a live service.

### macOS

Use macOS 14 or later, Xcode with the macOS 15 SDK or newer, Rust 1.89 or later via rustup, and Node.js 20 or later. On macOS, use the .NET 8 SDK to check Windows C# changes with `dotnet build clients/windows/OpenSkydive.csproj -r win-x64` and the affected test projects, for example `dotnet run --project tests/NativeCommands`. The synthetic `tests/NativeSession` loopback needs `SKYDIVE_FFMPEG` set to the absolute path of FFmpeg with libx264.

```sh
(cd core && cargo test --features c-reference && cargo clippy --all-targets)
./build.sh
node tools/architecture-check.mjs
node --test tests/*.test.mjs
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --mac-probe
```

### Windows

Use the **x64 Native Tools Command Prompt for VS 2022** with C++, the Windows SDK, C++/WinRT, .NET 8 SDK, Rust, Node.js 20 or later and FFmpeg on `PATH`. Choose a fresh output directory for each build. The video helper (`NativeVideo.exe`) measures the hardware H.264 encoders itself and uses the Windows software encoder only when none of them works.

```cmd
call clients\windows\BuildNative.cmd "%CD%\dist\win-x64"
dist\win-x64\OpenSkydive.exe --windows-probe
dist\win-x64\OpenSkydive.exe --input-probe
dotnet run --project tests/NativeSession -- --rtc-loopback dist\win-x64 --stats --steady
dotnet run --project tests/NativeSession -- --rtc-loopback dist\win-x64
npm ci --prefix tests/replay --ignore-scripts
node tools/sd-probe.mjs
```

Only native window, system API, capture, encoding or hardware changes require Windows machine checks before merge. See the [Windows guide](clients/windows/README.md) for more probes. Never test against another person's desktop or use real system input for validation.

## Design and review

- Follow the documented behavior of the original macOS app, then the Swift client where evidence is missing. Record intentional differences in the relevant `core/*-DIVERGENCES.md` file.
- Put platform-independent logic in the [Rust core](core/README.md) once. Keep capture, encoding, transport and input in the native clients. Keep the Swift and C# adapters parallel; UI code uses `SessionController`.
- For per-frame work, use allocation-free C calls. For events, use handles and one JSON request at a time. The caller supplies time; the core performs no I/O. Cover new interfaces in [the ABI check](core/tests/abi/abi_check.c).
- Add [shared JSON fixtures](core/tests/fixtures/) for new core modules and replay them in Rust, Swift and C#. Handle every action explicitly and use the [shared keymap](core/KEYMAP.md).

Open a focused PR against `main` using the [PR template](.github/pull_request_template.md). Describe the user-visible change and paste concise pass/fail results. List any missing checks and why. Tests run locally; do not add or trigger GitHub Actions. Merge `main` into a shared branch to resolve conflicts instead of force-pushing.

Contributions to Windive default to the [Apache License 2.0](LICENSE). Contributions to the [TailRemote encoder](clients/windows/third_party/tailremote/) follow [GNU AGPL v3](clients/windows/third_party/tailremote/LICENSE). We distribute the complete Windows video helper under that license. Record changes to the encoder and their dates in [NOTICE](NOTICE). Other third-party components retain their own licenses.
