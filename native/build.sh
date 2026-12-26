#!/bin/sh
# Build a single FujuNativeArchive from the pinned libghostty-vt and the C bridge.
set -eu
cd "$(dirname "$0")"
target=${1:?Pass a Fuju target triple}
root=$PWD
cache=$root/.cache
out=$root/out/$target
rev=58deb5fb92503433c9da25047f9e7932b0ef1a2c
digest=586c5b87bff4e93322cb84e98f4144cd8c2832ced068234d7e032a53b3499cad
[ "$(zig version)" = 0.17.1 ] || { echo 'Expected Zig 0.17.1' >&2; exit 1; }

arch=${target%%-*}
cpu=baseline
lib=libfuju_terminal.a
ziglib=libghostty-vt.a
args=
case "$target" in
    --generate) ;;
    x86_64-unknown-linux-gnu|aarch64-unknown-linux-gnu)
        triple=$arch-linux-gnu
        [ "$arch" != x86_64 ] || cpu=x86_64_v3
        args="-lm" ;;
    aarch64-apple-darwin) triple=aarch64-macos.27.0; sdk=macosx; apple=arm64-apple-macos27.0 ;;
    aarch64-apple-ios) triple=aarch64-ios.27.0; sdk=iphoneos; apple=arm64-apple-ios27.0 ;;
    aarch64-apple-ios-sim) triple=aarch64-ios.27.0-simulator; sdk=iphonesimulator; apple=arm64-apple-ios27.0-simulator ;;
    aarch64-linux-android|x86_64-linux-android)
        export ANDROID_NDK_HOME="${NDK:-${ANDROID_NDK_HOME:?Set NDK or ANDROID_NDK_HOME}}"
        bin=$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/$(uname -s | tr '[:upper:]' '[:lower:]')-x86_64/bin
        cc=$bin/${target}30-clang
        triple=$target.30
        args="-lm -ldl" ;;
    x86_64-pc-windows-msvc)
        triple=x86_64-windows-msvc
        cpu=x86_64_v3
        ziglib=ghostty-vt-static.lib
        lib=fuju_terminal.lib
        args="ntdll.lib kernel32.lib" ;;
    wasm32-unknown-emscripten)
        triple=wasm32-freestanding
        lib=fuju_terminal.a ;;
    *) echo "Unknown target $target" >&2; exit 1 ;;
esac

sha() {
    if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1
}
mkdir -p "$cache"
src=$cache/$rev-$(sha ghostty.patch)
if [ ! -d "$src" ]; then
    archive=$cache/ghostty.tar.gz
    if [ ! -f "$archive" ] || [ "$(sha "$archive")" != "$digest" ]; then
        curl -fLsS --retry 3 "https://codeload.github.com/ghostty-org/ghostty/tar.gz/$rev" -o "$archive.tmp"
        [ "$(sha "$archive.tmp")" = "$digest" ] || { echo "Ghostty checksum mismatch" >&2; exit 1; }
        mv "$archive.tmp" "$archive"
    fi
    stage=$(mktemp -d "$cache/unpack.XXXXXX")
    tar xf "$archive" --strip-components=1 -C "$stage"
    patch -d "$stage" -p1 <ghostty.patch
    echo 1.1.0 >"$stage/LIB_VERSION"
    mv "$stage" "$src"
fi
bindings=../src/Fuju.Terminal/Engine/EngineNative.g.cs
generated=$(mktemp "$cache/bindings.XXXXXX")
trap 'rm -f "$generated"' EXIT
python3 bindings.py "$src/include" >"$generated"
if [ "$target" = --generate ]; then
    cat "$generated" >"$bindings"
    exit 0
fi
if ! cmp -s "$generated" "$bindings"; then
    echo "Engine bindings are stale. Run sh native/build.sh --generate" >&2
    exit 1
fi

mkdir -p "$out"
build=$cache/$target
(cd "$src" && zig build fuju -Demit-lib-vt -Doptimize=ReleaseFast -Dstrip -Dsimd=false \
    -Dtarget="$triple" -Dcpu="$cpu" --prefix "$build")

compile() {
    file=$1
    shift
    set -- -I"$src/include" -O3 -g0 -std=c11 -c "$file.c" -o "$build/$file.o" "$@"
    case "$target" in
        *-apple-*) if command -v xcrun >/dev/null; then
                xcrun --sdk "$sdk" clang -target "$apple" "$@"
            elif [ "$sdk" = macosx ]; then
                zig cc -target "$triple" "$@"
            else
                clang -ffreestanding -I"$src/pkg/wuffs/include" -target "$apple" "$@"
            fi ;;
        *-android) "$cc" -fPIC "$@" ;;
        *-emscripten) emcc -msimd128 "$@" ;;
        *-msvc) clang -ffreestanding -I"$src/pkg/wuffs/include" -target "$triple" -march=x86-64-v3 -fms-runtime-lib=static "$@" ;;
        *) zig cc -target "$triple" -mcpu="$cpu" -fPIC "$@" ;;
    esac
}
compile terminal
set -- "$build/terminal.o"
case "$target" in
    *-linux-gnu|*-apple-darwin)
        compile pty
        set -- "$@" "$build/pty.o" ;;
esac
# Zig stores absolute paths as archive member names. Repack with basenames.
objects=$(mktemp -d "$build/objects.XXXXXX")
(
    cd "$objects"
    zig ar x "$build/lib/$ziglib"
    chmod u+rw ./*
    # Hidden visibility does not isolate two static copies of the PNG
    # decoder. Rename both definitions and references before archiving.
    if [ "$target" = wasm32-unknown-emscripten ]; then
        python3 "$root/wasm_symbols.py" wuffs-*.o ghostty-*.o
    else
        nm=llvm-nm
        copy=llvm-objcopy
        if ! command -v "$nm" >/dev/null; then
            nm=llvm-nm-19
            copy=llvm-objcopy-19
        fi
        "$nm" --defined-only --extern-only wuffs-*.o* >definitions
        awk '$3 ~ /wuffs/ {print $3, "fuju_terminal_" $3}' definitions >names
        test -s names
        runtime=
        # MSVC rejects a weak compiler-rt helper whose default differs from another
        # library's, such as Rust's compiler_builtins in Fuju's native library.
        # Keep Zig's runtime private to the Zig objects.
        if [ "$target" = x86_64-pc-windows-msvc ]; then
            runtime=compiler_rt.obj
            "$nm" --defined-only --extern-only "$runtime" | awk '{print $3, "fuju_terminal_" $3}' >>names
        fi
        for object in wuffs-*.o* ghostty-*.o* $runtime; do
            "$copy" --redefine-syms=names "$object"
        done
    fi
    case "$target" in
        *-msvc) zig ar --format=coff rcsD "$lib" ./*.obj "$@" ;;
        *-apple-*) zig ar --format=darwin rcsD "$lib" ./*.o "$@" ;;
        *) zig ar rcsD "$lib" ./*.o "$@" ;;
    esac
    mv "$lib" "$out/$lib"
)
rm -rf "$objects"
: >"$out/linker-args.txt"
for arg in $args; do echo "$arg" >>"$out/linker-args.txt"; done
case "$target" in
    *-android)
        echo '{ global: fuju_*; local: *; };' >"$build/exports.map"
        # Arguments are the fixed linker tokens declared in the target table.
        # shellcheck disable=SC2086
        "$cc" -shared -Wl,--no-undefined,--gc-sections,-z,max-page-size=16384,-soname,libfuju_terminal.so \
            -Wl,--version-script="$build/exports.map" -Wl,--whole-archive "$out/$lib" -Wl,--no-whole-archive \
            $args -o "$out/libfuju_terminal.so"
        "$bin/llvm-strip" --strip-unneeded "$out/libfuju_terminal.so"
        # Only arm64 also targets the static linux-bionic runtime.
        if [ "$arch" = x86_64 ]; then rm "$out/$lib"; fi ;;
esac
