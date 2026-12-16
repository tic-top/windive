# Security Policy

## Reporting a vulnerability

Please report security problems privately through
[GitHub Security Advisories](https://github.com/tic-top/windive/security/advisories/new)
("Report a vulnerability" under the repository's **Security** tab). Do not open a public issue for them.

Include what you found, the affected platform and version or commit, steps to reproduce, and the impact
you expect. We will acknowledge the report, keep you updated, and credit you in the advisory if you wish.

**Never post tokens or credentials**, in an advisory, an issue, a PR or a log: no ChatGPT/Codex access or
refresh tokens, cookies, `Authorization` headers, account ids, or session traces from a real account. If
you think a secret leaked, revoke it with the provider first (sign out of Codex / ChatGPT), then report.

## Scope

In scope: this repository's code, for example

- credential handling: the client must take the ChatGPT session only from the local Codex sign-in
  helper and must never send it to any other endpoint, such as a `SKYDIVE_SIGNAL` service;
- input execution: commands acting outside what the session allows, bypassing the confirmation step,
  or ignoring user takeover / stop;
- capture: streaming windows or displays that settings say are excluded;
- the local replay gateway and experimental `gateway/` accepting non-loopback connections, and
  parsing of untrusted data from the realtime service, traces or fixtures;
- build and release scripts.

Out of scope: OpenAI's services, the Codex or ChatGPT apps, and the original Skydive app (report those
to their owners); what a model chooses to do with your screen; issues that need an already compromised
machine or administrator rights; third-party dependencies without a demonstrated effect on this project
(report them upstream).

## Supported versions

Only the latest release and `main` receive security fixes.
