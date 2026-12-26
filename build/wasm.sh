#!/usr/bin/env bash
# Use the compiler and frozen sysroot from the .NET 11 wasm-tools workload on Linux x64.
set -euo pipefail
packs=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}/packs
latest() { printf '%s\n' "$@" | sort -V | tail -1; }
sdk=$(latest "$packs"/Microsoft.NET.Runtime.Emscripten.*.Sdk.linux-x64/11.*/tools)
if [[ ! -x "$sdk/emscripten/emcc" ]]; then
    echo 'Install the .NET 11 wasm-tools workload first.' >&2
    exit 1
fi
prefix=${sdk%.Sdk.linux-x64/*}
version=$(basename "$(dirname "$sdk")")
export DOTNET_EMSCRIPTEN_LLVM_ROOT="$sdk/bin"
export DOTNET_EMSCRIPTEN_BINARYEN_ROOT="$sdk"
export DOTNET_EMSCRIPTEN_NODE_JS="$prefix.Node.linux-x64/$version/tools/bin/node"
export EM_CACHE="$prefix.Cache.linux-x64/$version/tools/emscripten/cache/"
export EM_FROZEN_CACHE=1
export PATH="$sdk/emscripten:$PATH"
exec sh native/build.sh wasm32-unknown-emscripten
