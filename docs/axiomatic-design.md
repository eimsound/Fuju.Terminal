# Axiomatic design

Choose the functional requirement (FR) a change serves. Start in the corresponding design parameter (DP),
then check the rows that use its contract. A terminal can run with no window and display output with no PTY.

## Requirements and owners

| ID | L1 requirement | L2 behaviour | Design parameter |
| --- | --- | --- | --- |
| E | Emulate a terminal | Interpret VT bytes, retain cells and images, encode input in the current modes | Native VT engine and its managed frame and encoder contracts |
| T | Connect a program | Carry bytes in both directions, resize a PTY and report exit | `ITerminalTransport` and its implementations |
| S | Keep a terminal alive across views | Serialize engine access, order writes and replies, arbitrate focus and size, expose state and automation | `TerminalSession` and its per-view attachments |
| V | Interact with one viewport | Paint captured rows, expose accessible text, navigate history and route local gestures and committed text | `TerminalNode` |
| H | Integrate the terminal into an application | Choose the connection, own session lifetime, mount views and authorize external actions | Host application |
| D | Deliver the library | Pair managed code with matching native assets for each target and include licences and notices | `Fuju.Terminal` package and build targets |

## Dependency matrix

Rows are requirements and columns are design parameters. **X** owns the requirement. **x** supplies
a contract it uses directly. A blank cell needs no direct dependency.

| FR / DP | E | T | S | V | H | D |
| --- | --- | --- | --- | --- | --- | --- |
| E | X | | | | | |
| T | | X | | | | |
| S | x | x | X | | | |
| V | x | | x | X | | |
| H | | x | x | x | X | |
| D | | | | | | X |

The view uses engine **data types** through the session. Only the session calls the engine.
Delivery operates on build outputs. Packaging has no dependency on view behaviour or a particular host.
Sharing a native archive does not couple VT parsing to process I/O.

## Boundaries for changes

- **Protocol and transport.** Keep VT decoding, input encoding and the native ABI in the engine.
  A transport carries opaque bytes. It can read while a write is pending and unblocks on shutdown.
  Copy borrowed engine data before asynchronous use.
- **Session.** Route feed, input, replies and resize through the session. A feed-only session needs
  no transport. Wake a view through its callback and let it capture its own frame. Never retain a node
  or access a window from a pump. A failed capture during synchronized output preserves the last frame.
- **View.** Mount one attachment per viewport. Keep scroll position, selection, search, IME and clipboard
  gestures local. Report actual focus even in read-only mode. Detach without closing the session.
  Use `SearchAsync` for interactive queries and cancel obsolete work. Read placement layers and pixel
  metrics from the captured data. Never inspect the PTY or reconstruct protocol bytes in a handler.
- **Host.** Dispose the session when the terminal ends. Observe completion and handle view errors.
  Treat program output as untrusted. The host decides whether to open a link or grant program clipboard
  access. A local copy gesture grants no program permission.

## Constraints

Target .NET 11 and public Fuju APIs from published packages at the version in `global.json`.
Keep code trim-safe and Native AOT compatible. Preserve bounded history, image storage and queued I/O.
Keep steady hover and cursor frames allocation-free. Ship only the library package under Apache-2.0
with the required third-party notices.
