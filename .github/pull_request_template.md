## What and why

<!-- One change per PR. Link the issue if there is one. -->

## Platforms touched

- [ ] core (Rust)
- [ ] macOS (Swift)
- [ ] Windows (C# / C++)
- [ ] docs / scripts only

## Checks run locally

There is no CI. Paste the pass/fail lines of what you ran (see [CONTRIBUTING.md](../CONTRIBUTING.md)).

macOS:

- [ ] `cd core && cargo test --features c-reference && cargo clippy --all-targets` (0 warnings)
- [ ] `./build.sh`
- [ ] `node scripts/architecture-check.mjs`
- [ ] `npm ci --prefix replay --ignore-scripts && node scripts/sd-probe.mjs`
- [ ] `dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --mac-probe`
- [ ] C# changed: `Windows/OpenSkydive.csproj` builds with 0 warnings, relevant `Tests/*` pass

Windows (on a Windows machine, synthetic frames only):

- [ ] `BuildNative.cmd`, `--windows-probe`, `--input-probe`, `--rtc-loopback`
- [ ] `node scripts/sd-probe.mjs Windows/bin/native-x64/OpenSkydive.exe`

```text
paste results here
```

## Rules

- [ ] Platform-neutral logic is in `core/`, once; no duplicate in Swift or C#
- [ ] New core module has JSON fixtures replayed by cargo test, the Swift probe and a C# test
- [ ] Swift and C# wrappers stay parallel (names of types, methods, files)
- [ ] Any deliberate difference from the original Skydive is recorded in `core/*-DIVERGENCES.md`
- [ ] No real-desktop screenshots, traces, tokens or account data added; no GitHub Actions workflow added
