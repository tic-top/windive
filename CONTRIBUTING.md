# Contributing to Windive

Thanks for helping. Windive is the public name of this repository; the app inside is still called
OpenSkydive, so code, binaries and bundle ids keep that name. Please do not rename them in a PR.

## Filing issues

Use the issue forms on GitHub:

- **Bug report**: your OS and version (Windows build or macOS version, CPU and GPU), the Windive /
  OpenSkydive version or commit, steps to reproduce, what you expected and what happened, and logs.
- **Feature request**: the problem you want solved, and how the original Skydive behaves if you know.

Before attaching logs or traces, remove secrets and personal data: access tokens, cookies, account ids,
`Authorization` headers, screenshots of your real desktop, and anything you typed into a task. Latency
logs (`%LOCALAPPDATA%\OpenSkydive\Latency\*.jsonl`) hold only numbers; `SKYDIVE_TRACE` output may hold
your task text and, on macOS, the video you streamed. Security problems go through
[SECURITY.md](SECURITY.md), not public issues.

## Building and testing

There is no CI: every check runs on your machine, and you paste the results into the PR.

### macOS

Requirements: macOS 14+, Xcode with the macOS 15 SDK, Rust (`brew install rustup`, MSRV 1.89), Node.js.
For C# changes also the .NET 8 SDK.

```bash
(cd core && cargo test --features c-reference && cargo clippy --all-targets)   # 0 warnings
./build.sh                       # core/build-apple.sh, doc checks, swift build -> dist/OpenSkydive.app
node scripts/architecture-check.mjs
npm ci --prefix replay --ignore-scripts
node scripts/sd-probe.mjs                # full session against the local replay gateway, synthetic frames
dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --mac-probe
```

If you changed C#, also build `Windows/OpenSkydive.csproj` with 0 warnings and run
the relevant `dotnet run --project Tests/<name>` projects (they run on macOS too).

### Windows

Requirements: Windows 10 2004+ x64, Visual Studio 2022 (C++ workload, Windows SDK, C++/WinRT),
.NET 8 SDK, Rust (`winget install Rustlang.Rustup`), Node.js, and FFmpeg for the loopback decode test.
Real-time video needs an NVIDIA or AMD hardware H.264 encoder; Intel is untested and there is no
software fallback.

```cmd
:: "x64 Native Tools Command Prompt for VS 2022", in the Windows folder
call BuildNative.cmd bin\native-x64
bin\native-x64\OpenSkydive.exe --windows-probe
bin\native-x64\OpenSkydive.exe --input-probe
bin\native-x64\OpenSkydive.exe --rtc-loopback --stats --steady
set SKYDIVE_FFMPEG=C:\path\to\ffmpeg.exe
bin\native-x64\OpenSkydive.exe --rtc-loopback
:: from the repository root
npm ci --prefix replay --ignore-scripts
node scripts/sd-probe.mjs Windows/bin/native-x64/OpenSkydive.exe
dotnet run --project Tests/NativeCommands
dotnet run --project Tests/WindowsSession
```

Use synthetic frames only: these probes do not capture your real desktop or send real input. More
probes and the manual hand-check are in [Windows/README.md](Windows/README.md).

### Release packages

Bug reports often come from the prebuilt packages, so know what they are:

- `Windive-windows-x64.zip`: self-contained x64 build; unzip and run `OpenSkydive.exe`. It is not
  code-signed, so SmartScreen may show an "unknown publisher" warning. Real-time video needs an NVIDIA
  or AMD H.264 hardware encoder (Intel untested, no software fallback; see
  [Windows/NativeVideo.md](Windows/NativeVideo.md)).
- `Windive-macos-universal.zip`: universal app (arm64 and x86_64), ad-hoc signed only and not notarized.
  Open it the first time with right-click, **Open**, or run
  `xattr -dr com.apple.quarantine OpenSkydive.app`.

## Engineering rules in short

The full table, with what enforces each rule, is in [AGENTS.md](AGENTS.md) (Chinese).

- **Behaviour baseline**: the macOS client is the reference. Each deliberate difference between platforms is recorded in `core/*-DIVERGENCES.md`.
- **Core first**: platform-neutral logic lives once, in `core/` (Rust). Look for an existing function
  before adding a module.
- **Two ABI kinds**: per-frame or per-step calls are plain C functions (pointers in and out, no
  allocation); per-event calls use a handle plus one JSON request at a time, with the clock passed in.
  No callbacks, threads or I/O in core. New interfaces go in `core/src/ffi_<name>.rs`, get their own
  header section, and a check in `core/tests/abi/abi_check.c`.
- **Fixtures replayed three times**: each core module has language-neutral JSON fixtures in
  `core/tests/fixtures/<name>/`, replayed by `cargo test`, a Swift probe and a C# test.
- **Exhaustive switches**: core emits a fixed, versioned action set; Swift switches have no `default`,
  C# `default` throws and a test covers every case. Keys go only through `core/src/commands/keymap.rs`.
- **Swift / C# matching**: wrapper types, methods and files have matching names on both sides.
- **No GitHub Actions**: do not add or trigger workflows.

## Pull requests

- Keep PRs small and about one thing. Open an issue first for large changes.
- Run the checks above for the platforms you touched and paste the results (pass/fail lines) into the
  PR. Windows changes need the Windows checks run on a Windows machine.
- Fill in the [PR template](.github/pull_request_template.md).
- When a branch conflicts with `main`, merge `main` into it rather than force-pushing shared history.
- Do not commit traces, screenshots or logs from a real desktop or account. Test data must be synthetic.

## License

By contributing you agree that your contribution is licensed under the
[Apache License 2.0](LICENSE), the license of this project. No CLA or DCO sign-off is needed.
