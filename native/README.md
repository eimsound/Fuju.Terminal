# Building fuju_terminal

Run from the repository root with Zig 0.17.1, Python 3.9 or newer, a POSIX
shell, curl, tar, patch and sha256sum or shasum. For non-browser targets also put
LLVM 19's `llvm-nm` and `llvm-objcopy` on PATH (the -19 names also work). The first build downloads the
source and the Zig packages.
For example, on Linux x64 run

```sh
sh native/build.sh x86_64-unknown-linux-gnu
```

Each invocation writes one directory under `native/out/<target>/`. Register its
archive and `linker-args.txt` (one argument per line) with FujuNativeArchive under
the module name `fuju_terminal`. Ship `THIRD-PARTY-NOTICES.txt` with it.

| Fuju RID | Target | Build requirements |
| --- | --- | --- |
| linux-x64 | x86_64-unknown-linux-gnu | Zig, x86-64-v3 output |
| linux-arm64 | aarch64-unknown-linux-gnu | Zig |
| osx-arm64 | aarch64-apple-darwin | Zig on Linux or Xcode on macOS |
| ios-arm64 | aarch64-apple-ios | Clang |
| iossimulator-arm64 | aarch64-apple-ios-sim | Clang |
| win-x64 | x86_64-pc-windows-msvc | Clang with the MSVC target, x86-64-v3 output |
| android-arm64, linux-bionic-arm64 | aarch64-linux-android | Android NDK with API 30 on Linux or macOS |
| android-x64 | x86_64-linux-android | Android NDK with API 30 on Linux or macOS |
| browser-wasm | wasm32-unknown-emscripten | emcc from the .NET Emscripten toolchain |

The archive is `libfuju_terminal.a`, `fuju_terminal.lib` on Windows or
`fuju_terminal.a` on the web. Linux and macOS include `native/pty.c`. On Linux,
Zig's Darwin headers suffice to compile the macOS archive. On macOS, the build
uses the SDK headers through `xcrun`. The Unix bridge opens the PTY with close-on-exec,
creates the child session and reports terminal setup and execution errors through a pipe.
To link and run a Fuju app on a Mac, use [macOS 27 and Xcode 27](../docs/building.md#build-and-test-on-a-desktop).

Set `NDK` or `ANDROID_NDK_HOME` to the versioned NDK directory. Android builds
also link `libfuju_terminal.so` with 16 KiB load alignment for APKs. The
linux-bionic Native AOT link uses the Android arm64 archive. The x64 package needs
only the shared object and its argument file.

## Source and build choices

[libghostty-vt 1.1.0](https://github.com/ghostty-org/ghostty/tree/58deb5fb92503433c9da25047f9e7932b0ef1a2c)
comes from the commit tagged `vt-1.1.0`. The script checks the source archive's
SHA-256 and supplies the release version through Ghostty's `LIB_VERSION` file.
Zig verifies the dependency hashes in the pinned source. The source cache key
includes the patch hash. To update the engine, change the commit, digest and
version together, review the patch and notices, and regenerate the bindings.

Each native build checks the committed `EngineNative.g.cs`. After editing the
bridge ABI or updating Ghostty, run `sh native/build.sh --generate` and commit
the result. `bindings.py` uses Zig's Clang and the Python standard library to
read the exported functions, callback, records and constants from `terminal.c`
and the pinned headers. `pty_api.h` defines the PTY imports, dimensions and transfer
results as well as stubs for Android, linux-bionic, iOS and WebAssembly. Normal .NET
builds use the checked-in bindings directly.

The patch selects the static library without configuring app and test targets.
The patch exposes explicit colour override flags and moves external grid references
with inserted and deleted lines. The bridge stops at OSC boundaries reported by
Ghostty so session markers refer to the correct cursor. Position queries do not
consume render state. The build disables optional C++ SIMD dependencies. Wuffs uses its portable
implementation and Ghostty's minimal C headers, with the Windows byte-swap
declarations. The host supplies calloc and free. Ghostty's hidden fallback
definitions would intercept allocation by the bridge. Windows system libraries
are passed at final link time. The build prefixes Wuffs
symbols in the decoder and its callers to isolate other static copies. On Apple
platforms and Windows it also prefixes Zig's compiler runtime symbols.

Kitty images use the bundled Wuffs decoder. Only direct data is enabled.
On the web the caller supplies animation time, so the build enables Kitty on
freestanding Wasm and excludes file and shared-memory paths. Both the default
allocator and page pool use the Emscripten heap. A standalone Wasm allocator
growing the same linear memory would compete with the .NET runtime.

## Engine contract

Serialize calls to one `TerminalEngine`. Feed UTF-8 or arbitrary PTY chunks to
`Write`. The synchronous callback receives borrowed bytes and cannot reenter the
engine. Queue writeback in order. Clipboard access defaults to denial. A successful
read returns UTF-8 bytes in `EngineReply`. Clipboard events handle a single
representation. The two integer fields and byte spans have the following meanings.

| EngineEvent | A, B | Data, extra |
| --- | --- | --- |
| Writeback, Title, WorkingDirectory | | PTY bytes, title or OSC 7 value |
| RenderHold | held | |
| PromptStart, InputStart | prompt kind for PromptStart | empty, OSC 133 `aid` |
| OutputStart | | decoded command, OSC 133 `aid` |
| CommandEnd | exit code, code present | error text, OSC 133 `aid` |
| UnknownOsc, UnknownApc | truncated, OSC ended with BEL | content up to 2048 bytes |
| ClipboardWrite | location, item count (zero clears) | decoded data, MIME |
| ClipboardRead | location | requested MIME |
| Notification | | title, body |
| Progress | state, progress | |
| Resize | columns, rows | |
| ProgramStatus | state, kind | title, message |

Give each viewer its own `EngineFrame`. Call `Capture(frame, offsetFromBottom,
nowMs)` with monotonic milliseconds. Zero follows live output. Switching viewers
or offsets refreshes every row, otherwise only dirty rows are copied. A hold
returns false and leaves the prior frame intact. The host can use `force` on a
timeout. Consume or copy the frame before reusing it. Use `frame.Top + y` for
hyperlinks and selection coordinates. These refer to the current screen including
history. Selection endpoints are inclusive.

Cell colors are ARGB or zero for inherited color. `ForegroundIndex`,
`BackgroundIndex` and `UnderlineIndex` are 0 through 255 for palette entries
and -1 for truecolor or inherited values. Use the grapheme when present,
otherwise the scalar. Skip wide spacers and U+10EEEE glyphs. Ghostty resolves
virtual cells into image placements. Draw images in layer and Z order, clipping
to the viewport. Cache pixels by image ID and generation. An empty destination
to `CopyPixels` gives the required byte count. Zero bytes means the placement
is stale or pending. Schedule the next capture at `NextAnimationMs` when present.

Mouse positions are pixels relative to the grid. Encoder results are borrowed
until the next encoding or text query. Copy them before asynchronous writes.
