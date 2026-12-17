## What and why

Describe the change and link the issue, if any. 可用中文说明改动、关联问题和本地验证结果。

## Platforms touched

- [ ] core (Rust)
- [ ] macOS (Swift)
- [ ] Windows (C# / C++)
- [ ] docs / scripts only

## Checks run locally

Follow CONTRIBUTING.md. Paste concise pass/fail lines below and explain skipped checks.

macOS:

- [ ] `cd core && cargo test --features c-reference && cargo clippy --all-targets` (0 warnings)
- [ ] `./build.sh`
- [ ] `node tools/architecture-check.mjs` and `node --test tests/*.test.mjs`
- [ ] `npm ci --prefix tests/replay --ignore-scripts && node tools/sd-probe.mjs`
- [ ] `dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --mac-probe`
- [ ] C# changed: `clients/windows/OpenSkydive.csproj` builds with 0 warnings, relevant `tests/*` pass

Windows hardware and native OS changes only (synthetic frames only):

- [ ] `BuildNative.cmd`, `--windows-probe`, `--input-probe`, `--rtc-loopback`
- [ ] `node tools/sd-probe.mjs` and relevant .NET tests

```text
paste results here
```

## Rules

- [ ] Platform-neutral logic is in `core/`, once; no duplicate in Swift or C#
- [ ] New core module has JSON fixtures replayed by cargo test, the Swift probe and a C# test
- [ ] Swift and C# wrappers stay parallel (names of types, methods, files)
- [ ] Any deliberate difference from the original Skydive is recorded in `core/*-DIVERGENCES.md`
- [ ] No real-desktop screenshots, traces, tokens or account data added; no GitHub Actions workflow added
