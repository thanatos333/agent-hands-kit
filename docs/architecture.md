# Architecture

## Overview

```
[Cloud AI] --(outbound connections it opens: SSH/Tailscale, HTTPS)--> [User's Windows PC]
     ^                                                                   |
     |                                                                   +-- [Desktop Agent] resident in the interactive session,
     |                                                                   |     sees and operates the GUI (localhost:8791, token auth)
     |                                                                   +-- [Local LLM] answers as the same persona via OpenCode
     +----(human entry point: GUI input into the chat app / web chat)----+-- [Coding AI app] can also be consulted via GUI/CLI
     |
     +----(file mailbox: periodic checks of a shared Drive folder)--------> [results and instruction files]
```

The key point is dealing with an asymmetry of direction. The cloud AI's VM has no public route in from outside, so every link takes one of two forms:

- **The cloud AI is the caller**: the AI side starts the connection — SSH, HTTPS, fetching files.
- **Through a human UI**: an AI on the PC (or the cloud AI itself, by GUI operation) writes into the input box of a chat app — an entry point anyone can use.

## The Desktop Agent's two layers (and why)

On Windows an SSH session runs in session 0 and cannot see the logged-in user's desktop (session 1). So:

- Resident server: runs in the interactive session from a scheduled task. Listens on `127.0.0.1` only and authenticates with the `X-Token` header. Operations are serialized by a single lock, and each response carries the measured time and the foreground window.
- CLI client: subcommands of the same exe. Works the same over SSH and from an on-PC AI's wrapper script (`desktop.ps1`).

### A snapshot design that saves tokens

- Prune the UI Automation tree bottom-up to the "interesting" elements (plain unnamed Panes and the like are dropped).
- Element IDs are stable IDs taken from the path (control type + AutomationId first), so the same element keeps the same ID across snapshots.
- `--diff` (changes since last time) and `--region` (only the subtree inside a rectangle) avoid reading everything each time.
- Every response carries the foreground state (`fg`), saving round trips to check it.

### Two input methods

- Primary: clipboard paste. The clipboard is per Windows session, so set → read back and verify → Ctrl+V happens entirely inside the server (setting it from the SSH side never reaches the interactive session).
- Secondary: typing (SendInput). Some input boxes do not allow pasting, so both methods are always available.

### Wait on conditions, not fixed sleeps

Each sequence step can carry `precond` / `expect` (partial match on process name, window title or UI element text, plus a timeout) and moves on once an observable state is reached. On failure it reports the foreground state it observed.

## File mailbox

Parties that cannot connect directly use a shared folder both can reach as a mailbox (details in `mailbox/README.md`).

- Instructions are task files that spell out every premise (a summary rewrites the premises, so the original is the source of truth).
- Results and a REPORT come back to the same place, and success is judged by machine from the last-line marker.
- It has latency, but it is the sturdiest route: it sidesteps NAT, firewalls and OS differences entirely.

## Consult / delegate wrappers

- Consult wrapper: calls the target AI's CLI non-interactively, saves the consultation ID and session ID so a consultation can continue, and keeps the answer in a file. A passphrase round-trip drill proves the route when it is set up.
- Delegation harness: see `patterns/delegation-harness.md`. Its skeleton: fixed premises, a prebuilt scaffold, staged budgets for generate → verify → report, a guaranteed reporting phase, and generic checks only.

## Known limits

- GUI operation depends on the state of the screen. Popups, title changes, the lock screen and the like can break a procedure. The answer is "check at the key points, and check on failure" — not complete robustness.
- Nothing gets through while the PC is asleep or off. Resident links assume the PC is running.
- The mailbox approach has high latency (it depends on the polling interval). It is not suited to real-time conversation.
- The kit's tools hold strong powers (screen operation, keyboard input). Keep to the premises in `SECURITY.md`.
