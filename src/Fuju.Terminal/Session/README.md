# Terminal sessions

The host owns the session. Keep it outside the lifetime of components, tabs and windows.
`Dispose()` requests shutdown from any thread. Await `DisposeAsync()` when teardown must
finish before the host proceeds. A transport must support concurrent reading and writing
and unblock I/O on cancellation or disposal. For a borrowed stream use `leaveOpen: true`.
A stream that ignores cancellation can still have an outstanding operation after shutdown.

```csharp
await using var session = TerminalSession.StartLocal(new LocalPtyOptions { FileName = "/bin/bash" });
long prompt = await session.WaitForPromptAsync(cancellationToken: token);
await session.SendTextAsync("pwd\r", token);
await session.WaitForPromptAsync(prompt, token);
string output = session.Commands[^1].Output;
```

Prompt waits use OSC 133. Redrawing the same prompt on resize does not signal another command.
Injected local shell hooks tag markers with a per-launch token so passive command output cannot forge boundaries,
though code running as the user can still inspect the shell. The token also discards markers from nested shells and
remote hosts, so a command that starts one ends only at the next local prompt. Use a cancellation token when the
program might omit markers.
The working directory and all reported strings are untrusted program output. A command
without an explicit command line uses the text echoed after the input marker. Output is
the retained rendered text up to the cursor, limited to the last 65,536 UTF-16 units.
Full-screen redraws and overwritten cells do not constitute a transcript.

Use `new TerminalSession()` for a log, `FromStream` for a single readable stream, and
`new TerminalSession(transport, options)` for an owned transport. Await each feed or send
for backpressure. Keep borrowed input unchanged until the operation completes. An input
send or clipboard snapshot accepts up to 1 MiB of UTF-8. Cancellation can leave a prefix
processed. A transport with `ReportsProcessExit` publishes status independently of EOF.
The session drains trailing data until EOF or 150 ms of inactivity after exit. Await
`Completion` before reading the final grid. Resizes can run concurrently with writes.
Focus changes update local state immediately. While the writer is busy, consecutive reports coalesce,
and each report keeps its place among the input and replies around it.

Only `StartLocal` enables queries by default. With `AllowQueries`, the engine's replies enter the
same ordered writer as user input. Replies are limited to 2 MiB per feed chunk. When
eight reply batches are waiting, further replies are skipped so the session can keep
reading from a peer that is blocked on its own output. Clipboard
permission is separate. Each snapshot authorizes one standard clipboard read. Revoke an unused
snapshot with null. Enable `AllowClipboardWrite` only with host consent and
consume `ReadClipboardWritesAsync` to perform writes. Neither path accesses a system
clipboard. Unknown OSC and APC payloads are available through `ReadUnknownSequencesAsync`.

## Attaching a view

* Call `session.Attach(invalidate)` once per mount. Dispose the attachment on unmount.
  The callback runs asynchronously and may race detachment. Send a wake-up through a
  view-owned Fuju inbox. Pull once on mount and after each wake-up. Wake-ups coalesce
  until the next pull.
* On the UI thread call `attachment.Capture()`. A false result leaves the old frame
  and its pixel metrics in place during synchronized output. The session wakes views on release or after
  150 ms. The attachment owns its managed `Frame` until the next successful capture.
  Read dirty rows, cursor and placements directly. Schedule additional pulls for
  `NextAnimationMs` using `Environment.TickCount64`. Use `CopyPixels` with the placement
  generation and discard stale results.
* Pass an explicit bottom-relative row offset to scroll. Zero follows live output.
  Omit the argument to retain the anchor. Use absolute rows (`Frame.Top + y`) for
  `Hyperlink` and both inclusive `Selection` endpoints. Read back `Selection` after
  changes. Selection, drag, search and scroll positions use tracked grid references.
  Eviction can clear them. `SelectedText()` joins soft wraps by default.
* Submit measured grid and pixel cell dimensions via `SetSizeAsync`. Primary follows
  the first measured attachment in mount order. Smallest takes independent minima and
  uses the first view's pixel dimensions. Manual leaves sizing to `session.ResizeAsync`.
  Detaching the last measured view freezes the grid.
* Use `SetFocusAsync` per attachment. Session focus is the union of attached views.
  Check `CanWrite` and forward keys to `session.KeyAsync` with layout text and consumed
  modifiers. Use `MouseAsync` with pixel coordinates relative to the grid in the
  captured grid's pixel metrics. Use `attachment.CellWidth` and `attachment.CellHeight`
  for this conversion and for Kitty placement, even if a secondary view uses different
  font metrics. Read `Mode` and `Frame.MouseTracking` to route gestures.
  Use `SendTextAsync` for committed text and `PasteAsync` after any host confirmation.

## Replay

`SnapshotAsync(includeHistory: true)` returns version 1. Check the version, create
an empty session with the recorded rows and columns and sufficient history, and feed
`snapshot.Vt`. The replay represents visible characters, indexed and RGB SGR styles, wraps
and cursor placement. It excludes images, links, modes, custom palettes, clipboard snapshots
and protocol callbacks. Like plain text, the captured grid may contain sensitive output.
