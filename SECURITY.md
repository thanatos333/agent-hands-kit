# Security and safety design

The tools in this kit hold strong powers: screen operation, keyboard input and file operations. Understand the following before use.

## What is protected

- The Desktop Agent listens on `127.0.0.1` only and is never opened to an outside network. Every request needs the token header, and the token file has an ACL that only its owner can read.
- Operations are serialized by a single lock, and every action is recorded in a daily log.
- In the author's setup this is combined with a permission overlay for autonomous runs (a deny list) that mechanically forbids destructive commands (disk initialization, deleting system areas, power operations, etc.).

## Your responsibilities

- **Use sending tools only on explicit instruction.** Sending a message or posting cannot be undone. Check the recipient and the foreground window once before sending, and check the screen after sending.
- **Never put the token in anything you publish.** The real token has been removed from this public copy as well. Generate your own and keep it only in your environment.
- **Do not operate on the lock screen or a secure desktop.** Do not let the AI enter credentials on your behalf.
- **Do not put secrets in the mailbox.** Instructions and results passed through a shared folder must not contain credentials or personal information.
- GUI operation can misclick. The kit is designed around "check at the key points, favour speed", so use it where a human can see the screen before important operations.

## Do not use it for what it is not meant for

- Do not use it to operate someone else's PC. The kit is for letting **your** AI operate **your** PC.
- Do not use it for automation that violates a service's terms of use (spam, etc.).
