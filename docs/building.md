# Building Fuju.Terminal

Run the commands from the repository root. Install the .NET 11 SDK and the native tools in
[Building fuju_terminal](../native/README.md). Run the native build in a full checkout. It uses
Python 3.9 or later (standard library only) to verify `src/Fuju.Terminal/Engine/EngineNative.g.cs`.
The first build downloads the pinned Ghostty sources and Zig dependencies. Restore gets Fuju from nuget.org at the
`Fuju.Sdk` version in [global.json](../global.json).

## Build and test on a desktop

Build the archive for the machine that runs the tests. On Linux x64, use

```sh
sh native/build.sh x86_64-unknown-linux-gnu
dotnet build Fuju.Terminal.slnx -c Release
dotnet test --project tests/Fuju.Terminal.Tests -c Release --no-build
```

For Linux arm64, substitute `aarch64-unknown-linux-gnu`. The x64 builds require x86-64-v3.
On Windows x64, build `x86_64-pc-windows-msvc` on Linux with Clang and copy that target directory
under `native/out/` on Windows. Install the Visual Studio C++ build tools and Windows SDK for linking.

Build the Apple silicon archive, including the PTY, on Linux with Zig or on macOS with Xcode.
The Linux build uses Zig's Darwin headers and needs no Apple SDK.

```sh
sh native/build.sh aarch64-apple-darwin
```

If you cross-compile, copy `native/out/aarch64-apple-darwin/` to the same location on the Mac.
To link and run a Fuju application on the Mac, use macOS 27 and Xcode 27 with the Metal toolchain
(`xcodebuild -downloadComponent MetalToolchain`).

The library builds independently of the archives. For tests and samples, [Directory.Build.targets](../Directory.Build.targets)
imports the same [Fuju.Terminal.targets](../src/Fuju.Terminal/build/Fuju.Terminal.targets) that NuGet
imports through `buildTransitive`. Fuju resolves the `fuju_terminal` archive for the application or
test host and handles JIT linking, Native AOT and platform packaging. A package consumer only needs
a reference to `Fuju.Terminal`.

## Build the other archives

The [native target table](../native/README.md) maps runtime identifiers to build arguments. From
Linux x64 with Clang, build the iOS device and simulator archives with

```sh
sh native/build.sh aarch64-apple-ios
sh native/build.sh aarch64-apple-ios-sim
```

For Android, set `NDK` to the installed NDK directory. CI installs revision 27.1.12297006.
The build uses API 30 and produces a shared library with 16 KiB load alignment for each ABI.
The arm64 archive also serves `linux-bionic-arm64`.

```sh
export NDK="$ANDROID_HOME/ndk/27.1.12297006"
sh native/build.sh aarch64-linux-android
sh native/build.sh x86_64-linux-android
```

For the browser, use the .NET workload's Emscripten compiler on Linux x64.

```sh
dotnet workload install wasm-tools
bash build/wasm.sh
```

## Mobile and browser applications

Android, iOS and the web support only stream sessions (`TerminalSession.FromStream`) and
feed-only sessions (`FeedAsync`). Local PTYs are unavailable.

With Fuju `0.1.0-preview.32`, pass one runtime identifier explicitly per APK. From the Android
application directory, build each ABI separately.

```sh
dotnet build -c Debug -r android-arm64
dotnet build -c Debug -r android-x64
```

Pass the same `-r` option when publishing. A combined `RuntimeIdentifiers` build without `-r`
omits both `libfuju_native.so` and `libfuju_terminal.so` from the APK.

After building the browser archive, run the same linkage check as CI from the repository root.

```sh
dotnet build samples/TerminalSample -c Debug -r browser-wasm
```

The untrimmed build resolves the terminal's native imports by linking `fuju_terminal.a` into
`dotnet.native.wasm`. To run the sample, use `dotnet publish samples/TerminalSample -c Debug -r browser-wasm`
and serve `artifacts/publish/TerminalSample/debug/wwwroot/` over HTTP on localhost. Fuju.Web starts
the app through the .NET `dotnet.js` loader. Await session operations to keep the browser event loop free.

## Pack and release

`dotnet pack src/Fuju.Terminal -c Release` writes one dev package and its symbols under
`artifacts/package/release/`. It includes the available native files. To assemble a complete package,
collect the target directories under `native/out/`, preserving each `linker-args.txt`, and run

```sh
dotnet pack src/Fuju.Terminal -c Release -p:RequireAllTerminalTargets=true
```

[Build and test](../.github/workflows/build.yml) runs on pull requests and pushes to `main`.
It builds every archive in the [project](../src/Fuju.Terminal/Fuju.Terminal.csproj) on Linux x64, checks
the packed files and Android alignment, and builds the solution and runs tests on Linux x64,
Linux arm64 and Windows x64. Each desktop job also publishes the sample with Native AOT.
A skipped test fails the job.

Run [Release](../.github/workflows/release.yml) manually in Actions. It uses the
[same package workflow](../.github/workflows/package.yml) and keeps the `packages` artifact.
The version starts with `FujuTerminalVersionPrefix` in [Directory.Build.props](../Directory.Build.props).
Leave both version inputs empty for a dev build, set **suffix** to a value such as `preview.1`
for a prerelease, or select **release** for a stable version. Use a prerelease while Fuju is a
prerelease dependency.

Publishing is off by default. Configure a nuget.org trusted publishing policy for
`eimsound/Fuju.Terminal` and `release.yml`, and set the repository variable `NUGET_USER` to the
nuget.org profile name. Selecting **publish** requires a non-dev version and a successful
`build.yml` push run for the selected `main` commit. Only the publish job can exchange a GitHub
OIDC token for a short-lived key. It pushes the checked package and symbols without rebuilding.
