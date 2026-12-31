# Fuju.Terminal

A terminal control for [Fuju](https://github.com/eimsound/Fuju). A `TerminalSession` owns the terminal grid,
scrollback and optional connection to a program. A `TerminalNode` displays it. You can feed output without a
process, run a local shell, or connect a stream or transport your application supplies.

## Use the package

In a .NET 11 application using the `Fuju.Sdk` version in [global.json](global.json), add `Fuju.Terminal`
from nuget.org:

```sh
dotnet package add Fuju.Terminal --prerelease
```

To test a local package instead, [build from source](#build) for your target, run
`dotnet pack src/Fuju.Terminal -c Release`, and restore from `artifacts/package/release/`.

Android, iOS and the web support stream and feed-only sessions. Local shells require a desktop.
On the web, the .NET `browser-wasm` loader starts the app with the terminal engine linked into the
runtime. See [mobile and browser builds](docs/building.md#mobile-and-browser-applications).

Import the factories in your window or component.

```csharp
using Fuju;
using Fuju.Terminal;
using static Fuju.UI;
using static Fuju.Terminal.TerminalUI;
```

### Display logs

Create the session once in the host. Return a fresh view from the window's content factory and pass incoming
UTF-8 bytes to the session. For example, these members of an `App` display a read-only log.

```csharp
private readonly TerminalSession _log = new(new TerminalSessionOptions { HistoryLines = 2000 });

protected override Window MainWindow() =>
    Window("Build log", () => Terminal(_log).ReadOnly().AccessibleName("Build log"));

protected override void OnStarted() => Ending += _log.Dispose;

public Task AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) =>
    _log.FeedAsync(bytes, token);
```

`FeedAsync` accepts strings too. Try `await _log.FeedAsync("\e[32mPassed\e[0m\r\n");`. Use CRLF to start
the next line at column zero. The terminal interprets escape sequences even in read-only views. Strip control
sequences first if the display must show literal log text.

Await each feed before reusing its buffer. Await sends for backpressure too. Cancellation can leave a prefix
processed. The default history budgets are 10,000 rows and 64 MiB. The engine evicts whole pages, so the
retained row count can exceed the row budget.

### Display output row by row

A session keeps one screen. To show output as separate lines that your application keeps, filters or drops,
lay out each line with `TerminalRow.FromOutput` and show it with `Rows`. A row view draws cells as a terminal
view does: the same font and cell size, wide characters across two columns, colours, styles, and box-drawing and
block characters. `FromOutput` gives a line its own terminal screen, so widths, tab stops, colours and styles follow
the terminal's rules. Other control sequences act on that screen only. A line feed also returns to the first column.

Put the row views in a `List` inside `.SelectionArea()` to scroll the lines and to select and copy across them.
Give each line one view: the view lays out the line again when the number of columns that fit its width changes,
and copies the line's rows without line breaks where the text ran onto the next row.

```csharp
public sealed record OutputLine(long Id, string Text);

public sealed class OutputLines(StateList<OutputLine> lines, string query, (long Line, int Match) current) : Component
{
    protected override Node Build() =>
        List(() => lines, line => line.Id,
                line => Rows(columns => Mark(TerminalRow.FromOutput(line.Text, columns), query,
                    line.Id == current.Line ? current.Match : -1)))
            .Grow()
            .SelectionArea()
            .AccessibleName("Output");

    // Search matches are found in the copied text of the rows shown. One call draws them all inverted;
    // a second call draws the current match in yellow.
    private static TerminalRow[] Mark(TerminalRow[] rows, string query, int current)
    {
        if (query.Length == 0)
            return rows;
        string text = TerminalRow.Join(rows);
        var matches = new List<(int Start, int Length)>();
        for (int at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0;
            at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
            matches.Add((at, query.Length));
        rows = TerminalRow.WithAttributes(rows, CollectionsMarshal.AsSpan(matches),
            static a => a with { Style = a.Style ^ TerminalTextStyle.Inverse });
        if (current >= 0 && current < matches.Count)
            rows = TerminalRow.WithAttributes(rows, matches[current].Start, matches[current].Length,
                static a => a with
                {
                    Foreground = TerminalColor.Palette(0),
                    Background = TerminalColor.Palette(3),
                    Style = a.Style & ~TerminalTextStyle.Inverse
                });
        return rows;
    }
}
```

`TerminalRow.WithAttributes` changes the cells that ranges of `TerminalRow.Join(rows)` come from, so find
matches in the text of the rows you show. Pass all of a line's matches to one call: it reads the text once, while
one call per match reads it again for each. To filter lines, keep each line's text from one fixed width, such as
`TerminalRow.Join(TerminalRow.FromOutput(text, 256))`, computed once per line. Very wide layouts cost much more:
each row holds every column.

The view's copy matches a terminal's: blanks at the end of a line and blank lines at the end are dropped, and
a wide character is copied once. `TerminalRow.Join(rows)` gives the same text. A row view has no scrolling, cursor or
selection of its own, and draws blinking text steadily. `FromOutput` is safe to call from any thread and reuses one
engine screen per thread. Build rows of your own with `TerminalRowBuilder` and `TerminalAttributes`;
`TerminalColor.Palette(n)` follows the theme's ANSI colours for entries 0 to 15.

### Run a local shell

All sessions require the native terminal engine. Local process support also requires a Unix pseudoterminal
(PTY) on Linux or macOS, or a Windows pseudoconsole. Check `LocalPty.IsSupported` before offering a shell.
A launch can still fail, for example if the executable is missing. The
[sample](samples/TerminalSample) keeps its log available when the PTY is unavailable or the shell
fails to start.

```csharp
static TerminalSession? OpenShell(string directory) =>
    LocalPty.IsSupported
        ? TerminalSession.StartLocal(new LocalPtyOptions { WorkingDirectory = directory })
        : null;
```

Return `Terminal(shell)` from the window when the session is available. The view forwards input and reports
its measured size. Use `Text(() => $"{shell.Columns} × {shell.Rows}")` to show the grid size alongside it.
The default shell comes from `SHELL` or `/bin/sh` on Unix and `ComSpec` or `cmd.exe` on Windows. To launch
another program set `FileName` and pass each argument separately in `Arguments`. The child inherits the host
environment. Set an entry in `LocalPtyOptions.Environment` to null to remove it.

Use Shift+Page Up and Shift+Page Down to scroll. Hold Shift while selecting text when the program tracks
the mouse. Copy and paste use Ctrl+Shift+C and Ctrl+Shift+V, or Command+C and Command+V on macOS.
`ReadOnly()` keeps selection, scrolling and copying available while blocking input from that view.

### Choose a colour scheme

By default the terminal follows the window theme. Apply a palette to one view or a whole subtree.
Two views can share a session and use different colours. The first view to paint supplies the
session's palette and light or dark setting for program queries. Another painted view takes over
when it detaches. Explicit OSC colour changes apply across views until the program resets them.

```csharp
Terminal(session).Theme(TerminalPalette.Dracula.Apply);
```

To follow the window's light and dark modes, choose a palette from the inherited theme.
Both examples keep the window colours in high contrast.

```csharp
Terminal(session).Theme(t => (t.IsDark
    ? TerminalPalette.CatppuccinMocha
    : TerminalPalette.CatppuccinLatte).Apply(t));
```

For a picker, enumerate `TerminalPalette.All` and display each palette's `Name`.

| Family | Properties on `TerminalPalette` |
| --- | --- |
| Catppuccin | `CatppuccinFrappe`, `CatppuccinLatte`, `CatppuccinMacchiato`, `CatppuccinMocha` |
| Dracula | `Dracula` |
| Gruvbox | `GruvboxDark`, `GruvboxLight` |
| Nord | `Nord` |
| Rosé Pine | `RosePine`, `RosePineDawn`, `RosePineMoon` |
| Solarized | `SolarizedDark`, `SolarizedLight` |
| Tokyo Night | `TokyoNight`, `TokyoNightDay`, `TokyoNightMoon`, `TokyoNightStorm` |

Palettes set the `TerminalTheme` foreground, background, cursor, selection, search and 16 ANSI
colour tokens. Search follows ANSI yellow. Program-specified true colour stays intact. To tune
individual tokens, use `theme.With` on the result of `Apply` outside high contrast.

The package includes [NOTICE](NOTICE) with the palette sources, revisions and MIT notices, and
[LICENSE](LICENSE) with the Apache 2.0 terms. Keep both files with redistributions.

### Connect a stream or remote program

For an existing connection, pass a readable stream. A writable duplex stream also receives input unless
you specify `readOnly: true`. This example borrows a stream and reads the final screen after EOF.

```csharp
static async Task<string> ReadLogAsync(Stream source, CancellationToken token)
{
    await using var session = TerminalSession.FromStream(source, readOnly: true, leaveOpen: true);
    await session.Completion.WaitAsync(token);
    return await session.ReadAsync(includeHistory: true, cancellationToken: token);
}
```

A stream has no resize channel and reports status zero at EOF. For remote resize or exit status, implement
`ITerminalTransport` and pass it to `new TerminalSession(transport)`. Your application establishes and
authenticates the connection. Read output to EOF even after the peer exits, write each buffer in full, forward
`ResizeAsync` and expose the peer's status through `ExitCode`. Duplex connections must support concurrent
reads, writes and resize. Set `CanWrite` to false for a read-only peer. Set `ReportsProcessExit` to true
if process exit can arrive before EOF. Cancellation or disposal should unblock I/O. A borrowed stream that ignores cancellation
can still have a pending operation after shutdown.

### Automate a session

A session works without a window. Use `SendTextAsync` for literal input, `SendKeyAsync` for a physical key
and `PasteAsync` for the program's paste mode. Check `CanWrite` before offering input. A text send or paste
accepts up to 1 MiB of UTF-8. To wait for a command, use a shell that emits OSC 133 prompt and command
markers. This example assumes Bash is installed at `/bin/bash` and local PTYs are available.

```csharp
static async Task<TerminalCommand?> PrintDirectoryAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = timeout.Token;
    await using var shell = TerminalSession.StartLocal(new LocalPtyOptions { FileName = "/bin/bash" });
    long prompt = await shell.WaitForPromptAsync(cancellationToken: token);
    await shell.SendTextAsync("pwd\r", token);
    await shell.WaitForPromptAsync(prompt, token);
    return shell.Commands.LastOrDefault();
}
```

`TerminalCommand.Source` identifies OSC 133, a protocol any program can emit. Injected shell hooks do
not authenticate the sender. Use prompt waits for coordination only. Never treat a prompt or exit
marker as authorization to run a command or disclose data.

The prompt count prevents the second wait from accepting the first prompt. Automatic shell integration
tries startup hooks for known interactive shells. Set `ShellIntegration` to `ShellIntegrationMode.Off` to
leave startup alone. Injected hooks tag their markers with a per-launch token and the session ignores markers
without it, including those from nested shells and remote hosts. Even when hooks are installed, the shell can
override them. Keep a timeout and check
`IntegrationConfidence` for observed markers. Command output covers retained rendered text up to the cursor,
limited to the last 65,536 UTF-16 units. Check `Truncated` and allow for a missing exit code.

`ReadAsync` reads the rendered grid. `SearchAsync` returns UTF-16 offsets in unwrapped text. Overwrites and
full-screen redraws can erase earlier output. For replay, check that `SnapshotAsync` returned version 1,
create an empty session with the recorded dimensions and enough history, then feed its `Vt` string.
Replay preserves text, SGR styles, wraps and cursor placement. It omits images, links, modes and custom
palettes. Treat snapshots and command history as sensitive data.

### Share a session between views

```csharp
static Node Split(TerminalSession session) =>
    Row(
        Terminal(session).AccessibleName("Console").Grow(),
        Terminal(session).ReadOnly().AccessibleName("History").Grow()
    ).Gap(8);
```

Each view has its own selection, search and scroll position. On the UI thread, call
`await view.SearchAsync(text, cancellationToken: token)` to reveal a match without blocking UI work
during long scans. Repeat to advance or pass an empty string to clear the highlight. The search
returns `false` if another search starts or the view detaches. Use `ScrollToBottom()` to follow output.

All views share one grid. Set `TerminalSessionOptions.ResizePolicy` when creating the session.

| Policy | How the session chooses the grid |
| --- | --- |
| `Primary` (default) | The first measured view in mount order sets the size. |
| `Smallest` | The smallest measured width and height win independently. |
| `Manual` | The host calls `session.ResizeAsync`. |

Mounting a view attaches it. Unmounting releases that attachment. With no measured views, the grid keeps
its size and the session continues running. Keep sessions in the host for as long as their output or
processes are needed. The application decides which sessions to show in tabs, panes or windows.

### Errors, shutdown and permissions

- Register `Terminal(session).OnError(handler)` to handle failures in input, clipboard, focus and resize
  operations started by the view. Without a handler these exceptions propagate on the UI thread.
  Await operations you start yourself and handle their exceptions at the call site.
- For a connected session, await `Completion` to drain remaining output and observe read failures. Inspect
  `ExitCode` and the final grid before disposal. A local process can report exit before the last bytes
  arrive. After exit, 150 ms without output ends the drain even if a descendant kept the PTY open.
  A feed-only session has no reader to wait for.
- `Dispose()` requests shutdown. Await `DisposeAsync()` when teardown must finish before proceeding. The
  session owns its transport and closes its stream unless you set `leaveOpen: true`. Disposing a local PTY
  terminates a running child. On Unix the shell has 250 ms to handle SIGHUP before forced termination.
- `StartLocal` answers terminal queries by default so interactive shells can request the cursor position.
  Other connections default to no replies. Set `AllowQueries` explicitly to change this. Treat
  titles, working directories, notifications and links as untrusted program output. The view passes links
  to `OnHyperlinkRequested` for the host to validate and confirm.
- User copy and paste are separate from program clipboard requests. Program reads require an explicit
  `SetClipboardReadSnapshot` value for each read. Revoke an unused value with null. To handle program writes, opt into
  `AllowClipboardWrite` and consume `ReadClipboardWritesAsync`. The host decides whether to apply them.
  A host that confirms a paste first handles it with `.OnPaste(...)` on the terminal, sets `Handled` and calls
  `Continue()` once the user agrees.

## Build

Install the .NET 11 SDK and the [native build tools](native/README.md). The tests and sample need
the native engine. Run `sh native/build.sh <triple>` for the host before building the solution.
For example, on Linux x64 run these commands from the repository root.

```sh
sh native/build.sh x86_64-unknown-linux-gnu
dotnet restore Fuju.Terminal.slnx
dotnet build Fuju.Terminal.slnx -c Release --no-restore
```

The solution builds the library, its MSTest project and the sample under `artifacts/`. All use Fuju packages from nuget.org
at the version of `Fuju.Sdk` in `global.json`. No separate Fuju checkout is required.
See [Building Fuju.Terminal](docs/building.md) for other targets, tests and packaging, and
[Axiomatic design](docs/axiomatic-design.md) for the boundaries between components.

## Run the sample

```sh
dotnet run --project samples/TerminalSample -c Release --no-build
```

The sample starts your local shell when available. Resize the window and choose **Log grid size** to feed
coloured UTF-8 output into the read-only view. Enter `exit` in the shell to see its final status and output.

## Licence

[Apache License 2.0](LICENSE). See [NOTICE](NOTICE).
