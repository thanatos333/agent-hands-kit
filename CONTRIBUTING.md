# Contributing to Agent Hands Kit

Thanks for your interest in Agent Hands Kit. Contributions of all kinds are
welcome: bug reports, documentation, tests, and code.

## Before you start

- **Questions and ideas** are best asked in
  [Discussions](https://github.com/thanatos333/agent-hands-kit/discussions)
  rather than Issues.
- **Security problems** should not be filed as public issues. See
  [SECURITY.md](SECURITY.md) for how to report them.
- For installation and setup, see [SETUP.md](SETUP.md) first.

## Reporting bugs

Use the bug report template and include:

- Which component is affected (Windows desktop-agent, macOS desktop-agent,
  MCP wrapper, PowerShell tools, a headless app wrapper, or docs).
- The version: the `serverVersion` from the agent's `status` action, and the
  kit version from `ahk-manifest.json`.
- Your OS and version.
- Steps to reproduce, what you expected, and what actually happened.

**Never paste your `token.txt` contents, API keys, or other credentials into
an issue, a discussion, or a pull request.** The agent token grants full
control of the desktop agent; treat it like a password.

## Proposing features

Use the feature request template, or open an Ideas discussion first if you
want to talk through the shape of a feature before writing it up.

## Pull requests

- Keep each pull request focused on one change.
- Describe what changed, why, and how you tested it.
- **Keep the wire protocol compatible.** The desktop agents speak HTTP JSON
  on `127.0.0.1:8791` with the `X-Token` header, and the Windows and macOS
  agents implement the same action set so the existing MCP wrapper and
  bridges work against either. If a change alters an action name, a
  parameter, or a response field, say so explicitly in the pull request and
  update both agents and the wrapper together.
- Run the existing tests for the part you touched, and add tests when you add
  behavior. If you could not run a test (for example, it needs the other OS),
  say which one and why.
- Screenshots help a lot for anything that changes GUI behavior.

## A note on safety

The desktop agent can click, type, and launch applications on the machine it
runs on. Changes that widen what the agent can do deserve extra care:
prefer designs that keep the agent bound to localhost, keep token checks in
place, and fail closed rather than open.

## License

By contributing, you agree that your contributions will be licensed under
the MIT License that covers this project.
