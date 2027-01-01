#!/bin/bash
# Builds the helper for Windows x64 on a Mac or on Linux. Usage: build-windows.sh <bin folder of llvm-mingw 20261215, UCRT>
# llvm-mingw: https://github.com/mstorsjo/llvm-mingw/releases/tag/20261215
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
cargo --version | grep -q "^cargo 1.101.0 " || { echo "expected Rust 1.101.0" >&2; exit 1; }
rustup target add x86_64-pc-windows-gnullvm
cd "$HERE/source"
# The remapped paths keep the builder's folders out of the program.
CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_LINKER="$1/x86_64-w64-mingw32-clang" \
RUSTFLAGS="-C target-feature=+crt-static --remap-path-prefix=$HERE/source=tinyasr-helper --remap-path-prefix=$HOME=home" \
    cargo build --release --locked --target x86_64-pc-windows-gnullvm --target-dir "${CARGO_TARGET_DIR:-$HERE/source/target}"
