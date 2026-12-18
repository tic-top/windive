# Security policy

安全问题请勿公开提单。请在仓库 **Security** 页面选择 **Report a vulnerability** 私下报告。若入口不可用，请仅向维护者索取私密联系方式，不要公开问题细节或任何真实会话记录。

## Report privately

In this repository, open **Security → Report a vulnerability** if available. See [GitHub's private reporting guide](https://docs.github.com/en/code-security/how-tos/report-and-fix-vulnerabilities/report-privately). If the option is unavailable, ask a maintainer for a private contact channel **without disclosing the issue**. Do not submit a public bug report or pull request containing security details.

Include the affected version or commit, platform, installation method, expected behavior, observed behavior and impact. Provide a minimal reproduction with synthetic data where possible. Indicate whether the issue affects a packaged build or a local build.

Never attach credentials, cookies, authorization headers, signing keys, account identifiers or real session traces. `SKYDIVE_TRACE` can record task content and, on macOS, screen video. If a credential was exposed, revoke it with its provider before reporting.

The **发送诊断** (Send diagnostics) button after an abnormal session end sends a report only when clicked. The shared core keeps an allowlist of fields and strips task text, typed input, window titles, user names in paths, device names and IDs, account identifiers and tokens before the report leaves the app. See [docs/diagnostics-report.md](docs/diagnostics-report.md). Report any way to get other data into it privately.

## Scope

Please report issues in either desktop client, the shared Rust core, the local replay service, the experimental gateway, or the build and update tooling. Examples include:

- Sending ChatGPT sign-in data to a custom `SKYDIVE_SIGNAL` endpoint.
- Sharing an excluded display or continuing input after the user stops a task.
- Installing an update without the required verification.

For problems in the original Skydive app, ChatGPT, Codex, an external service or another dependency, contact its owner directly. If the issue also affects Windive, explain the impact here privately.
