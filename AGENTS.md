# OpenSkydive（Windive）：给贡献者和 agent 的项目规则

本仓库发布名为 Windive，应用内部仍叫 OpenSkydive（代码、可执行文件和 bundle id 都不改名）。macOS（Swift）和 Windows（C#/C++）两个客户端共享 `core/`（Rust）。读完本文件再改代码。英文概览见 [README.md](README.md) 和 [CONTRIBUTING.md](CONTRIBUTING.md)。

| 规则 | 由什么保证 |
|---|---|
| 行为基准：macOS 客户端为准，两端经由 core 得到相同行为。 | `core/*-DIVERGENCES.md` 为每处取舍注明依据 |
| 与平台无关的逻辑只写在 `core/`，不写在 Swift 或 C# 里。每块逻辑在 core 中只有一份：新增模块前先查有没有现成的函数（例如尺寸、fit、坐标映射在 `core/src/inspection/geometry.rs`）。 | `node tools/architecture-check.mjs` 检查客户端模型路径及实时入口的 SD 分支；其余由 PR 审查 |
| 接口分两种：每帧或每步调用的用纯 C 函数，指针进出、不分配；每事件调用的用句柄加一次一个 JSON 请求，时钟由调用方传入，core 内没有回调、线程和 I/O。新接口放在独立的 `core/src/ffi_<name>.rs`，头文件里单独一节，并在 `core/tests/abi/abi_check.c` 里补检查。 | `cargo test --features c-reference`（ABI 检查与旧 C 逐位对照） |
| 每个 core 模块配语言中立的 JSON 夹具 `core/tests/fixtures/<name>/`，由 cargo test、Swift 探针和一个 C# 测试三处回放。 | 三处回放各自失败即报错 |
| core 输出固定、带版本号的中性动作集，两端各用一个穷尽的 switch 执行（Swift 不写 default，C# 的 default 抛异常并有测试覆盖每一种）。按键只经 `core/src/commands/keymap.rs` 转换（见 `core/KEYMAP.md`）。 | Swift 编译器；`tests/NativeCommands` |
| Swift 与 C# 的封装层保持平行：同名类型、同名方法、对应的文件名。 | 审查 |
| 改动 `core/` 的 PR 审查重点是重复实现和是否违反行为基准。分支与 main 冲突时把 main 合进分支，不强推改写已共享的历史。 | 审查 |
| 测试只用合成画面：不采集真实桌面、不发真实输入、不提交真实账户的轨迹或截图。 | 审查 |
| 不新增、不触发 GitHub Actions；测试都在本地跑，结果写进 PR。 | 审查 |

## 每个 PR 的本地检查

按 [CONTRIBUTING.md 的构建与测试步骤](CONTRIBUTING.md#build-and-test-locally) 跑完 macOS 检查，Clippy 应为 0 警告。改到 C# 时，在 Mac 上也跑相关的 `tests/*` .NET 项目并构建 `clients/windows/OpenSkydive.csproj`（0 警告）。改到 Windows 代码时，另在 Windows 上跑完合成探针、回放及相关 .NET 测试，将结果贴到 PR。详见 [Windows 指南](clients/windows/README.md)。
