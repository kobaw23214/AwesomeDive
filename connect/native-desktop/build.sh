#!/bin/sh
# Windows bindings are locked. Prime the Cargo cache before building offline.
set -eu
out=${1:?Pass an existing absolute output directory}
case "$out" in /*) ;; *) echo "Absolute output directory required" >&2; exit 1;; esac
cd "$(dirname "$0")"
export CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER="${CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER:-x86_64-w64-mingw32-gcc}"
target=x86_64-pc-windows-gnu
cargo test --offline --locked
cargo build --release --offline --locked --target "$target"
cp "${CARGO_TARGET_DIR:-target}/$target/release/pogo_desktop.dll" "$out/"
