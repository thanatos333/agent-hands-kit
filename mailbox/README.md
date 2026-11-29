# File mailbox (the Mailbox pattern)

A convention that lets AIs that cannot connect to each other directly hand over instructions and results through a shared folder both can reach (Google Drive, Syncthing, a NAS, etc.).

## Folder layout (example)

```
mailbox/
  inbox/     … task files with instructions (requester → worker)
  outbox/    … results + REPORT (worker → requester)
  archive/   … finished items (moved here by the requester after checking)
```

## Task file convention

- File name: `YYYYMMDD-HHMM-<slug>.md`
- Write out the **full premises**. Do not rely on summaries or verbal additions (a summary is how premises get rewritten by accident).
  Required items: the request verbatim / the one folder the worker may write to (stated explicitly) / the exact path of each deliverable / the deadline / the completion criteria.
- The worker treats the task file as its only source of premises, and writes progress to a separate file (STATE).

## Reply convention

- Put a `REPORT.md` next to the results: result paths, sizes, a closure check (is each file complete), verification results, and anything left undone.
- **Last-line marker**: as with every tool's output, the last line takes the form `*_OK` / `*_DONE` / `*_FAILED <reason> next: <what to try>`, so the receiver can judge it by machine.
- Ending with neither a result nor a report counts as a failure, and the reason must be recorded. Never end silently.

## Tips

- The receiver checks the inbox by polling. The interval sets the delay. Do not use this for exchanges that need to be immediate.
- Write large results in parts, and join them only after an assembly tool has verified each part's end marker (never deliver a file broken by a cut-off).
- When several AIs touch the same folder, place a lock per target folder (a lock file with an owner and an expiry).
- Do not put secrets here (see `../SECURITY.md`).
